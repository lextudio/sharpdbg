using AwesomeAssertions;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class TasksTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string SourcePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "AsyncUnawaitedTaskClass.cs");
	private const int CallerAwaitLine = 10;
	private const int AfterDelayLine = 18;

	// After its delay WorkAsync runs on a pool thread, while TestAsync waits for it at its await
	[Fact]
	public async Task Tasks_ListsTheRunningAndTheAwaitingAsyncMethods()
	{
		var startSuspended = true;
		var (host, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = host;

		await host.WithInitializeRequest().WithAttachRequest(p2.Id).WaitForInitializedEvent();
		host
			.WithBreakpointsRequest(AfterDelayLine, SourcePath)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);
		var stopped = await host.WaitForStoppedEvent();
		stopped.ReadStopInfo().line.Should().Be(AfterDelayLine);

		var tasks = host.SendRequestSync(new TasksArguments()).Tasks;
		testOutputHelper.WriteLine(string.Join(Environment.NewLine, tasks.Select(task => $"{task.Id} {task.Status} {task.Name} {task.ThreadId} {task.Source?.Path}:{task.Line}")));

		var running = tasks.Should().ContainSingle(task => task.Name.EndsWith("AsyncUnawaitedTaskClass.WorkAsync")).Subject;
		running.Status.Should().Be("active");
		running.ThreadId.Should().Be(stopped.ThreadId);
		running.Line.Should().Be(AfterDelayLine);
		running.Source!.Path.Should().EndWith("AsyncUnawaitedTaskClass.cs");

		var awaiting = tasks.Should().ContainSingle(task => task.Name.EndsWith("AsyncUnawaitedTaskClass.TestAsync")).Subject;
		awaiting.Status.Should().Be("awaiting");
		awaiting.ThreadId.Should().BeNull();
		awaiting.Line.Should().Be(CallerAwaitLine);

		// TestAsync waits for WorkAsync, so the running task's chain already shows it; its own stack is itself at its await
		awaiting.Awaited.Should().BeTrue();
		var frame = awaiting.Frames.Should().ContainSingle().Subject;
		frame.Name.Should().Contain("AsyncUnawaitedTaskClass.TestAsync");
		frame.Line.Should().Be(CallerAwaitLine);
		running.Awaited.Should().BeFalse();
		running.Frames.Should().BeNull();
	}
}
