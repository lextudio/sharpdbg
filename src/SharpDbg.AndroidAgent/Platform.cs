using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;

/// <summary>The Android side of the debug agent (see SharpDbg.DeviceAgent).</summary>
internal static class Platform
{
	internal const string DynamicLoader = "libdl.so";
	/// <summary>RTLD_NOLOAD</summary>
	internal const int OnlyIfLoaded = 4;
	/// <summary>All native libraries of an app are in one folder, where mscordbi finds the DAC by itself.</summary>
	internal const bool DataAccessBesideDebugger = true;
	internal static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(25);

	[DllImport("libc.so")] private static extern uint geteuid();
	[DllImport("log")] private static extern int __android_log_write(int priority, [MarshalAs(UnmanagedType.LPUTF8Str)] string tag, [MarshalAs(UnmanagedType.LPUTF8Str)] string message);

	internal static void Log(int priority, string message) => __android_log_write(priority, "SharpDbg", message);

	internal static string[] LibraryPaths(string library) => [library + ".so"];

	/// <summary>adb connects from the device itself.</summary>
	internal static IPAddress ListenAddress => IPAddress.Loopback;

	/// <summary>The host writes them to a file in the app's own folder, which no other app can read.</summary>
	internal static (string? Port, string? Token, string? Modules) ReadSettings()
	{
		var package = Environment.GetEnvironmentVariable("OD_ANDROID_DEBUG_PACKAGE");
		if (string.IsNullOrEmpty(package)) throw new InvalidOperationException("Missing Android debugger package name.");
		var userId = geteuid() / 100000;
		var settings = File.ReadAllLines(Path.Combine("/data/user", userId.ToString(CultureInfo.InvariantCulture), package, "files", "sharpdbg", "session"));
		if (settings.Length != 3) throw new InvalidDataException("Invalid Android debugger configuration.");
		return (settings[0], settings[1], settings[2]);
	}
}
