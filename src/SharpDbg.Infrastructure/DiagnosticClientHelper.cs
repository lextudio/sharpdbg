using System.Diagnostics;
using Microsoft.Diagnostics.NETCore.Client;

namespace SharpDbg.Infrastructure;

public static class DiagnosticClientHelper
{
	// For applications like godot, or a native host that loads the CLR through hostfxr, diagnostics IPC is only available
	// once the host gets around to starting the runtime, which can take arbitrarily long (and is noticeably slower for an
	// x86 host under load). A fixed retry budget left such a runtime parked on "awaiting ResumeStartup" forever, so keep
	// retrying for as long as the debuggee is alive.
	public static async Task DiagnosticClientResumeRuntime(int debuggeeProcessId)
	{
		await WaitUntilDiagnosticPipeIsListening(debuggeeProcessId);
		var diagnosticsClient = new DiagnosticsClient(debuggeeProcessId);
		const int maxDelayMs = 500;
		var delayMs = 50;

		while (true)
		{
			try
			{
				diagnosticsClient.ResumeRuntime();
				return;
			}
			catch (ServerNotAvailableException) when (IsProcessAlive(debuggeeProcessId))
			{
				await Task.Delay(delayMs);
				delayMs = Math.Min(delayMs * 2, maxDelayMs);
			}
		}
	}

	internal static bool IsProcessAlive(int processId)
	{
		try
		{
			using var process = Process.GetProcessById(processId);
			return process.HasExited is false;
		}
		catch (ArgumentException)
		{
			return false;
		}
		catch (InvalidOperationException)
		{
			return false;
		}
	}

	private static readonly TimeSpan DiagnosticPipeWaitTimeout = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan DiagnosticPipeListenGrace = TimeSpan.FromMilliseconds(50);

	// Remove once https://github.com/dotnet/runtime/pull/138447 is merged and released
	private static async Task WaitUntilDiagnosticPipeIsListening(int processId)
	{
		if (OperatingSystem.IsWindows() is false) return;
		var pipeName = $"dotnet-diagnostic-{processId}";
		var waited = Stopwatch.StartNew();
		while (Directory.GetFiles(@"\\.\pipe\", pipeName).Length is 0)
		{
			// Let the resume report why it cannot connect
			if (waited.Elapsed > DiagnosticPipeWaitTimeout) return;
			await Task.Delay(5);
		}
		await Task.Delay(DiagnosticPipeListenGrace);
	}
}
