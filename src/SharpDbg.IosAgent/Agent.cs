using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ICorDebugSharp;

/// <summary>
/// The debug agent inside an iOS app on a device. The host starts the app with CORECLR_PROFILER naming this library, so it is loaded before
/// any managed code; it then waits for the host on OD_IOS_DEBUG_PORT, which the host reaches through USB (usbmuxd).
/// </summary>
internal static unsafe class Exports
{
	[StructLayout(LayoutKind.Sequential)]
	private struct DlInfo { public nint Name, Base, SymbolName, SymbolAddress; }
	[DllImport("libSystem.dylib")] private static extern nint dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
	[DllImport("libSystem.dylib")] private static extern nint dlsym(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
	[DllImport("libSystem.dylib")] private static extern int dladdr(nint address, out DlInfo info);

	internal static int StartCore()
	{
		try
		{
			var portText = Environment.GetEnvironmentVariable("OD_IOS_DEBUG_PORT");
			var token = Environment.GetEnvironmentVariable("OD_IOS_DEBUG_TOKEN");
			var modules = Environment.GetEnvironmentVariable("OD_IOS_DEBUG_MODULES") ?? AppContext.BaseDirectory;
			if (!int.TryParse(portText, out int port) || port is < 1 or > 65535 || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(modules))
				throw new InvalidOperationException("Missing iOS debugger port, session token or module directory.");
			new Thread(() => Serve(port, token, modules)) { IsBackground = true, Name = "iOS DAP" }.Start();
			return 0;
		}
		catch (Exception ex)
		{
			Profiler.Log(6, "SharpDbg", ex.Message);
			return -1;
		}
	}

	private static void Serve(int port, string token, string modules)
	{
		TcpListener? listener = null;
		try
		{
			// The USB connection arrives from the device itself; nothing on its network can reach the port
			listener = new TcpListener(IPAddress.Loopback, port);
			listener.Start();
			Profiler.Log(4, "SharpDbg", "listening on " + port);
			using var client = listener.AcceptTcpClient();
			using var stream = client.GetStream();
			new AndroidDapServer(stream, token, modules, CreateDebugInterface, () => Profiler.StartupGate.Set()).RunAsync().GetAwaiter().GetResult();
		}
		catch (Exception ex)
		{
			Profiler.Log(6, "SharpDbg", ex.ToString());
		}
		finally
		{
			Profiler.StartupGate.Set();
			listener?.Stop();
		}
	}

	private static nint Find(string name, int flags)
	{
		foreach (var path in new[] { $"@executable_path/{name}.dylib", $"@executable_path/Frameworks/{name}.dylib", $"@executable_path/Frameworks/{name}.framework/{name}" })
			if (dlopen(path, flags) is var handle and not 0) return handle;
		return 0;
	}

	private static ICorDebug CreateDebugInterface()
	{
		const int now = 2, noLoad = 0x10;
		nint core = Find("libcoreclr", now | noLoad);
		nint symbol = core == 0 ? 0 : dlsym(core, "coreclr_initialize");
		if (symbol == 0 || dladdr(symbol, out var info) == 0)
			throw new InvalidOperationException("The target CoreCLR is not loaded.");
		nint dbi = Find("libmscordbi", now);
		if (dbi == 0) throw new InvalidOperationException("Could not load the target debugging library.");
		nint entry = dlsym(dbi, "DllMain"), create = dlsym(dbi, "CoreCLRCreateCordbObject3");
		if (entry == 0 || create == 0) throw new InvalidOperationException("The target debugging library is missing required exports.");
		if (((delegate* unmanaged<nint, uint, nint, int>)entry)(0, 1, 0) == 0)
			throw new InvalidOperationException("Could not initialize the target debugging library.");
		// mscordbi looks for the DAC beside itself, but on iOS each library is a framework of its own
		nint dac = Find("libmscordaccore", now);
		nint dacSymbol = dac == 0 ? 0 : dlsym(dac, "CLRDataCreateInstance");
		if (dacSymbol == 0 || dladdr(dacSymbol, out var dacInfo) == 0) throw new InvalidOperationException("Could not load the target data access library.");
		var dacPath = Marshal.PtrToStringUTF8(dacInfo.Name)!;
		nint result = 0;
		int hr;
		fixed (char* path = dacPath)
			hr = ((delegate* unmanaged<int, uint, nint, char*, nint, nint*, int>)create)(3, (uint)Environment.ProcessId, 0, path, info.Base, &result);
		Marshal.ThrowExceptionForHR(hr);
		return ComInterfaceMarshaller<ICorDebug>.ConvertToManaged((void*)result)
			?? throw new InvalidOperationException("The debugging library returned no ICorDebug interface.");
	}
}
