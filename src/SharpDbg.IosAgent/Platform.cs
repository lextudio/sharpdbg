using System.Net;

/// <summary>The iOS side of the debug agent (see SharpDbg.DeviceAgent).</summary>
internal static class Platform
{
	internal const string DynamicLoader = "libSystem.dylib";
	/// <summary>RTLD_NOLOAD</summary>
	internal const int OnlyIfLoaded = 0x10;
	/// <summary>mscordbi looks for the DAC beside itself, but on iOS each library is a framework of its own.</summary>
	internal const bool DataAccessBesideDebugger = false;
	/// <summary>The app's main thread waits this long, and iOS ends an app that takes too long to launch.</summary>
	internal static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
	private static readonly bool verbose = Environment.GetEnvironmentVariable("OD_IOS_DEBUG_LOG") == "1";

	/// <summary>Writes to standard error, which the tool that launched the app shows: only errors, unless OD_IOS_DEBUG_LOG is 1.</summary>
	internal static void Log(int priority, string message)
	{
		if (priority >= 6 || verbose) Console.Error.WriteLine("[SharpDbg] " + message);
	}

	internal static string[] LibraryPaths(string library) =>
		[$"@executable_path/{library}.dylib", $"@executable_path/Frameworks/{library}.dylib", $"@executable_path/Frameworks/{library}.framework/{library}"];

	/// <summary>
	/// The loopback address, which a USB cable reaches. Without a cable the host passes the device's address in the encrypted tunnel that
	/// CoreDevice keeps between a Mac and a device paired with it; that address is always a unique local one, so no other is accepted.
	/// </summary>
	internal static IPAddress ListenAddress =>
		Environment.GetEnvironmentVariable("OD_IOS_DEBUG_ADDRESS") is not { Length: > 0 } text ? IPAddress.Loopback
		: IPAddress.TryParse(text, out var address) && address.IsIPv6UniqueLocal ? address
		: throw new InvalidOperationException("OD_IOS_DEBUG_ADDRESS is not the address of a CoreDevice tunnel.");

	/// <summary>The host passes them in the environment when it launches the app.</summary>
	internal static (string? Port, string? Token, string? Modules) ReadSettings() =>
		(Environment.GetEnvironmentVariable("OD_IOS_DEBUG_PORT"),
		 Environment.GetEnvironmentVariable("OD_IOS_DEBUG_TOKEN"),
		 Environment.GetEnvironmentVariable("OD_IOS_DEBUG_MODULES") ?? AppContext.BaseDirectory);
}
