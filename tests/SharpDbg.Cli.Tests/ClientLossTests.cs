using System.Diagnostics;
using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

/// <summary>A client that goes away without a disconnect request, as a crashed IDE does, while the program is stopped at a breakpoint.</summary>
public class ClientLossTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string File = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "GotoClass.cs");

	[Fact]
	public async Task LostClient_WithDetachOnClientLoss_LeavesTheProgramRunning()
	{
		using var program = DebuggableProcessHelper.StartDebuggableProcess();
		using var _ = new ProcessKiller(program);
		await StopAtBreakpointAndLoseTheClient(program.Id, detachOnClientLoss: true);

		program.HasExited.Should().BeFalse();
		// Only a program that goes on reaches the breakpoint of another session
		using var adapter = DebugAdapterProcessHelper.GetDebugAdapterProcess();
		using var __ = new ProcessKiller(adapter);
		using var client = await StopAtBreakpoint(adapter, program.Id, detachOnClientLoss: true);
	}

	[Fact]
	public async Task LostClient_ByDefault_EndsTheProgram()
	{
		using var program = DebuggableProcessHelper.StartDebuggableProcess();
		using var _ = new ProcessKiller(program);
		await StopAtBreakpointAndLoseTheClient(program.Id, detachOnClientLoss: false);

		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		await program.WaitForExitAsync(timeout.Token);
	}

	private async Task StopAtBreakpointAndLoseTheClient(int processId, bool detachOnClientLoss)
	{
		using var adapter = DebugAdapterProcessHelper.GetDebugAdapterProcess();
		using var _ = new ProcessKiller(adapter);
		await StopAtBreakpoint(adapter, processId, detachOnClientLoss);

		adapter.StandardInput.Close();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		await adapter.WaitForExitAsync(timeout.Token);
	}

	private async Task<DebugProtocolHost> StopAtBreakpoint(Process adapter, int processId, bool detachOnClientLoss)
	{
		var client = DebugAdapterProcessHelper.GetDebugProtocolHost(adapter.StandardInput.BaseStream, adapter.StandardOutput.BaseStream, testOutputHelper);
		client.Run();
		client.WithInitializeRequest();
		var attach = DebugAdapterProcessHelper.GetAttachRequest(processId);
		attach.AdditionalProperties!["detachOnClientLoss"] = detachOnClientLoss;
		client.SendRequestSync(attach);
		await client.WaitForInitializedEvent();
		client.WithBreakpointsRequest([8], File).WithConfigurationDoneRequest();
		(await client.WaitForStoppedEvent()).Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);
		return client;
	}
}
