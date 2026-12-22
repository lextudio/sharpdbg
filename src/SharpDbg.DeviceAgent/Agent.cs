using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ICorDebugSharp;

/// <summary>
/// The debug agent inside an app on a device or emulator. The runtime loads it as a profiler, so it runs before any managed code of the app;
/// it then serves one DAP session on a loopback port, which the host reaches through the platform's own tunnel (adb or usbmuxd).
/// Each platform's agent project compiles this folder and adds a Platform class: its settings, its log and where its libraries are.
/// </summary>
internal static unsafe class Agent
{
	private const int LoadNow = 2;

	[StructLayout(LayoutKind.Sequential)]
	private struct DlInfo { public nint Name, Base, SymbolName, SymbolAddress; }
	[DllImport(Platform.DynamicLoader)] private static extern nint dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
	[DllImport(Platform.DynamicLoader)] private static extern nint dlsym(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
	[DllImport(Platform.DynamicLoader)] private static extern int dladdr(nint address, out DlInfo info);

	internal static bool Start()
	{
		try
		{
			var (portText, token, modules) = Platform.ReadSettings();
			if (!int.TryParse(portText, out int port) || port is < 1 or > 65535 || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(modules))
				throw new InvalidOperationException("Missing debugger port, session token or module directory.");
			new Thread(() => Serve(port, token, modules)) { IsBackground = true, Name = "SharpDbg DAP" }.Start();
			return true;
		}
		catch (Exception ex)
		{
			Platform.Log(6, ex.Message);
			return false;
		}
	}

	private static void Serve(int port, string token, string modules)
	{
		TcpListener? listener = null;
		try
		{
			// The platform's tunnel connects from the device itself; nothing on its network can reach the port
			listener = new TcpListener(IPAddress.Loopback, port);
			listener.Start();
			Platform.Log(4, "listening on " + port);
			using var client = listener.AcceptTcpClient();
			using var stream = client.GetStream();
			new DeviceDapServer(stream, token, modules, CreateDebugInterface, () => Profiler.StartupGate.Set()).RunAsync().GetAwaiter().GetResult();
		}
		catch (Exception ex)
		{
			Platform.Log(6, ex.ToString());
		}
		finally
		{
			Profiler.StartupGate.Set();
			listener?.Stop();
		}
	}

	private static nint Load(string library, int flags)
	{
		foreach (var path in Platform.LibraryPaths(library))
			if (dlopen(path, flags) is var handle and not 0) return handle;
		return 0;
	}

	private static ICorDebug CreateDebugInterface()
	{
		nint core = Load("libcoreclr", LoadNow | Platform.OnlyIfLoaded);
		nint symbol = core == 0 ? 0 : dlsym(core, "coreclr_initialize");
		if (symbol == 0 || dladdr(symbol, out var info) == 0)
			throw new InvalidOperationException("The target CoreCLR is not loaded.");
		nint dbi = Load("libmscordbi", LoadNow);
		if (dbi == 0) throw new InvalidOperationException("Could not load the target debugging library.");
		nint entry = dlsym(dbi, "DllMain"), create = dlsym(dbi, "CoreCLRCreateCordbObject3");
		if (entry == 0 || create == 0) throw new InvalidOperationException("The target debugging library is missing required exports.");
		if (((delegate* unmanaged<nint, uint, nint, int>)entry)(0, 1, 0) == 0)
			throw new InvalidOperationException("Could not initialize the target debugging library.");
		nint result = 0;
		int hr;
		fixed (char* dac = Platform.DataAccessBesideDebugger ? null : DataAccessPath())
			hr = ((delegate* unmanaged<int, uint, nint, char*, nint, nint*, int>)create)(3, (uint)Environment.ProcessId, 0, dac, info.Base, &result);
		Marshal.ThrowExceptionForHR(hr);
		return ComInterfaceMarshaller<ICorDebug>.ConvertToManaged((void*)result)
			?? throw new InvalidOperationException("The debugging library returned no ICorDebug interface.");
	}

	private static string DataAccessPath()
	{
		nint dac = Load("libmscordaccore", LoadNow);
		nint symbol = dac == 0 ? 0 : dlsym(dac, "CLRDataCreateInstance");
		if (symbol == 0 || dladdr(symbol, out var info) == 0) throw new InvalidOperationException("Could not load the target data access library.");
		return Marshal.PtrToStringUTF8(info.Name)!;
	}
}
