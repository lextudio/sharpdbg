using System.Text.Json.Nodes;
using AwesomeAssertions;
using SharpDbg.DapProtocol;
using SharpDbg.Cli.Tests.Helpers;

namespace SharpDbg.Cli.Tests;

public class LaunchTests(ITestOutputHelper testOutputHelper)
{
	[Fact]
	public async Task StopAtEntry_StopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug", "DebuggableConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
	}

	// A client that starts the program suspended and attaches to it (OpenDevelop does) can stop at its entry too
	[Fact]
	public async Task StopAtEntry_OnAnAttachToASuspendedProcess_StopsInMain()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		var attach = DebugAdapterProcessHelper.GetAttachRequest(debuggee.Id);
		attach.AdditionalProperties["stopAtEntry"] = true;
		host.WithInitializeRequest().SendRequestSync(attach);
		await host.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest().WithOptionalResumeRuntime(debuggee.Id, true);

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
	}

	[Fact]
	public async Task StopAtEntry_TopLevelStatementsEntrypointStopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "TopLevelStatementsConsoleApp", "debug", "TopLevelStatementsConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
		topFrame.Line.Should().Be(2);
		host
			.WithScopesRequest(topFrame.Id, out var scopesResponse)
			.WithVariablesRequest(scopesResponse.Scopes.Single().VariablesReference, out var variables);
		variables.Should().Contain(variable => variable.Name == "test");
	}

	[Fact]
	public async Task StopAtEntry_AsyncEntrypointStopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "AsyncEntryConsoleApp", "debug", "AsyncEntryConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
		topFrame.Line.Should().Be(5);
		host
			.WithScopesRequest(topFrame.Id, out var scopesResponse)
			.WithVariablesRequest(scopesResponse.Scopes.Single().VariablesReference, out var variables);
		variables.Should().Contain(variable => variable.Name == "test");
	}

	[Fact]
	public async Task StopAtEntry_AsyncTopLevelStatementsEntrypointStopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "AsyncTopLevelStatementsConsoleApp", "debug", "AsyncTopLevelStatementsConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
		topFrame.Line.Should().Be(2);
		host
			.WithScopesRequest(topFrame.Id, out var scopesResponse)
			.WithVariablesRequest(scopesResponse.Scopes.Single().VariablesReference, out var variables);
		variables.Should().Contain(variable => variable.Name == "test");
	}

	[Fact]
	public async Task Launch_OfAProgramThatEndsWithoutLoadingDotNet_EndsTheSession()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var launch = DebugAdapterProcessHelper.GetLaunchRequest(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", stopAtEntry: false);
		launch.AdditionalProperties!["args"] = OperatingSystem.IsWindows() ? new JsonArray("/c", "echo hello& exit 3") : new JsonArray("-c", "echo hello; exit 3");

		host.WithInitializeRequest().SendRequestSync(launch);
		await host.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		await host.WaitForEvent<OutputEvent>(e => e.Output.Contains("hello"));
		(await host.WaitForEvent<ExitedEvent>()).ExitCode.Should().Be(3);
		await host.WaitForEvent<TerminatedEvent>();
	}

	[Fact]
	public async Task Attach_ToAProgramThatEndsWithoutLoadingDotNet_EndsTheSession()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		using var program = System.Diagnostics.Process.Start(OperatingSystem.IsWindows() ? "ping" : "sleep", OperatingSystem.IsWindows() ? "-n 3 127.0.0.1" : "2");

		host.WithInitializeRequest().WithAttachRequest(program.Id).WithConfigurationDoneRequest();

		await host.WaitForEvent<OutputEvent>(e => e.Output.Contains($"Process {program.Id} ended"), TimeSpan.FromSeconds(20));
		await host.WaitForEvent<ExitedEvent>();
		await host.WaitForEvent<TerminatedEvent>();
	}
}
