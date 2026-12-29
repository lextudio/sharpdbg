using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class StepInTargetsTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string SourceFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "StepInTargetsClass.cs");
	private const int NestedLine = 36;
	private const int MixedLine = 37;
	private const int BoxLine = 38;
	private const int ConditionalLine = 39;
	private const int LocalFunctionLine = 44;
	private const int AsyncLine = 57;
	private const int RecursiveLine = 52;
	private const int IncrementBodyLine = 68;
	private const int ConstructedLine = 46;

	private const string Add = "StepInTargetsClass.Add";
	private const string Increment = "StepInTargetsClass.Increment";
	private const string IncrementAsync = "StepInTargetsClass.IncrementAsync";

	[Theory]
	// The calls run in the listed order, whatever order they are written in
	[InlineData(NestedLine, 0, "Increment", "value", "1")]
	[InlineData(NestedLine, 1, "Increment", "value", "2")]
	[InlineData(NestedLine, 2, "Increment", "value", "3")]
	[InlineData(NestedLine, 3, "Add", "right", "4")]
	// An interface call lands in the implementation, and a delegate's in the lambda
	[InlineData(MixedLine, 1, "Area", "size", "7")]
	[InlineData(MixedLine, 2, "Test", "value", "3")]
	[InlineData(MixedLine, 3, "Add", "left", "49")]
	[InlineData(BoxLine, 1, "Box", "size", "58")]
	[InlineData(LocalFunctionLine, 0, "LocalFunction", "value", "1")]
	[InlineData(LocalFunctionLine, 1, "Add", "right", "2")]
	public async Task StepIn_WithATarget_StopsInThatCall(int line, int targetIndex, string method, string argument, string argumentValue)
	{
		var (host, disposable, threadId) = await StopAtLine(line);
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var stop = await StepInto(host, threadId, Targets(host, threadId)[targetIndex]);

		stop.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		var frame = host.GetTopStackFrame(threadId);
		frame.Name.Should().Contain(method);
		host.Evaluate(frame.Id, argument).Result.Should().Be(argumentValue);

		// The step is over: stepping out goes back to the statement, and the next step in is an ordinary one
		(await host.WithStepOutRequest(threadId).WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(line);
	}

	[Fact]
	public async Task StepIn_GoesPastAConstructorWithoutSource_IntoTheNextCallOfTheStatement()
	{
		var (host, disposable, threadId) = await StopAtLine(ConstructedLine);
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		await host.WithStepInRequest(threadId).WaitForStoppedEvent();
		host.GetTopStackFrame(threadId).Name.Should().Contain("MyClassNoMembers.Test");

		// Back in the statement, which has no other call, the step in ends as a step over does
		(await host.WithStepOutRequest(threadId).WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(ConstructedLine);
		(await host.WithStepInRequest(threadId).WaitForStoppedEvent()).ReadStopInfo().line.Should().BeGreaterThan(ConstructedLine);
	}

	[Fact]
	public async Task StepInTargets_ListTheUsersCallsLeftInTheStatement()
	{
		var (host, disposable, threadId) = await StopAtLine(NestedLine);
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		Labels(host, threadId).Should().Equal(Increment, Increment, Increment, Add);
		// Once the first call has returned, only the others are left
		await host.WithStepInRequest(threadId).WaitForStoppedEvent();
		await host.WithStepOutRequest(threadId).WaitForStoppedEvent();
		Labels(host, threadId).Should().Equal(Increment, Increment, Add);

		// Math.Max is not the user's code
		await host.WithStepOverRequest(threadId).WaitForStoppedEvent();
		Labels(host, threadId).Should().Equal(Increment, "IShape.Area", "Func.Invoke", Add);
		await host.WithStepOverRequest(threadId).WaitForStoppedEvent();
		Labels(host, threadId).Should().Equal(Increment, "new Box");
	}

	[Fact]
	public async Task StepIn_WithATargetTheStatementDoesNotReach_StopsAfterTheStatement()
	{
		var (host, disposable, threadId) = await StopAtLine(ConditionalLine);
		using var _ = disposable;

		var targets = Targets(host, threadId);
		targets.Select(target => target.Label).Should().Equal("Box.get_Size", Increment, Increment);
		// The compiler puts the false branch first. box.Size is not negative, so that is the one that runs
		var stop = await StepInto(host, threadId, targets[2]);
		stop.ReadStopInfo().line.Should().Be(LocalFunctionLine);
		host.GetTopStackFrame(threadId).Name.Should().Contain("Test");
	}

	[Theory]
	[InlineData(0, "IncrementAsync", "value", "1")]
	[InlineData(1, "IncrementAsync", "value", "2")]
	[InlineData(2, "Increment", "value", "3")]
	[InlineData(3, "Add", "right", "4")]
	public async Task StepIn_WithATargetInAnAsyncMethod_StopsInThatCall(int targetIndex, string method, string argument, string argumentValue)
	{
		var (host, disposable, threadId) = await StopAtLine(AsyncLine);
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var targets = Targets(host, threadId);
		targets.Select(target => target.Label).Should().Equal(IncrementAsync, IncrementAsync, Increment, Add);
		var stop = await StepInto(host, threadId, targets[targetIndex]);

		// The method may have gone on on another thread
		var frame = host.GetTopStackFrame(stop.ThreadId!.Value);
		frame.Name.Should().Contain(method);
		host.Evaluate(frame.Id, argument).Result.Should().Be(argumentValue);
	}

	[Fact]
	public async Task StepIn_WithATargetARecursiveCallReturnsWithout_StopsInItsCaller()
	{
		var (host, disposable, threadId) = await StopAtLine(RecursiveLine);
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		await StepInto(host, threadId, Targets(host, threadId).Single(target => target.Label == "StepInTargetsClass.Recurse"));
		await host.WithStepOverRequest(threadId).WaitForStoppedEvent();
		host.Evaluate(host.GetTopStackFrame(threadId).Id, "depth").Result.Should().Be("0");

		// The caller makes the same call, but in its own activation
		var stop = await StepInto(host, threadId, Targets(host, threadId).Single(target => target.Label == Increment));
		stop.ReadStopInfo().line.Should().BeOneOf(RecursiveLine, RecursiveLine + 1);
		host.GetTopStackFrame(threadId).Name.Should().Contain("Recurse");
	}

	[Fact]
	public async Task StepIn_WithATarget_ABreakpointOnTheWayStillStops()
	{
		var (host, disposable, threadId) = await StopAtLine(NestedLine);
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var add = Targets(host, threadId)[^1];
		host.WithBreakpointsRequest([IncrementBodyLine], SourceFile);
		var stop = await StepInto(host, threadId, add);
		stop.Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);
		stop.ReadStopInfo().line.Should().Be(IncrementBodyLine);

		// The breakpoint ended the step: its target does not carry over to the next one
		host.WithClearBreakpointsRequest(SourceFile);
		(await host.WithStepOutRequest(threadId).WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(NestedLine);
		await host.WithStepInRequest(threadId).WaitForStoppedEvent();
		host.Evaluate(host.GetTopStackFrame(threadId).Id, "value").Result.Should().Be("2");
	}

	[Fact]
	public async Task StepIn_WithAnUnknownOrOutdatedTarget_Fails()
	{
		var (host, disposable, threadId) = await StopAtLine(NestedLine);
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		StepIn(host, threadId, 9999).ShouldBeError();
		var outdated = Targets(host, threadId)[0].Id;
		await host.WithStepOverRequest(threadId).WaitForStoppedEvent();
		StepIn(host, threadId, outdated).ShouldBeError();
		// A caller's frame cannot step
		var stackTrace = host.SendRequestSync(new StackTraceArguments { ThreadId = threadId });
		host.SendRequestSync(new StepInTargetsArguments { FrameId = stackTrace.StackFrames[1].Id }).Targets.Should().BeEmpty();
	}

	private static IReadOnlyList<StepInTarget> Targets(DebugProtocolHost host, int threadId) =>
		host.SendRequestSync(new StepInTargetsArguments { FrameId = host.GetTopStackFrame(threadId).Id }).Targets;

	private static IEnumerable<string> Labels(DebugProtocolHost host, int threadId) => Targets(host, threadId).Select(target => target.Label);

	private static DapResult<StepInResponse> StepIn(DebugProtocolHost host, int threadId, int targetId) =>
		host.SendRequest(new StepInArguments { ThreadId = threadId, TargetId = targetId });

	private static async Task<StoppedEvent> StepInto(DebugProtocolHost host, int threadId, StepInTarget target)
	{
		StepIn(host, threadId, target.Id).ShouldBeResponse();
		return await host.WaitForStoppedEvent();
	}

	private async Task<(DebugProtocolHost, IDisposable, int ThreadId)> StopAtLine(int line)
	{
		var startSuspended = true;
		var (host, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		var disposable = new CompositeDisposable(host, new ProcessKiller(p2), adapter);

		await host
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();
		host
			.WithBreakpointsRequest([line], SourceFile)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(line);
		host.WithClearBreakpointsRequest(SourceFile);
		return (host, disposable, stoppedEvent.ThreadId!.Value);
	}

	private sealed class CompositeDisposable(params IDisposable[] disposables) : IDisposable
	{
		public void Dispose()
		{
			foreach (var disposable in disposables) disposable.Dispose();
		}
	}
}

file static class DapResultAssertions
{
	public static T ShouldBeResponse<T>(this DapResult<T> result) => result switch
	{
		DapError error => throw new AwesomeAssertions.Execution.AssertionFailedException($"Expected a response, but got error '{error.Message}'"),
		T response => response,
		_ => throw new AwesomeAssertions.Execution.AssertionFailedException("Expected a response, but got nothing")
	};

	public static void ShouldBeError<T>(this DapResult<T> result, string because = "")
	{
		if (result is not DapError) AwesomeAssertions.Execution.AssertionChain.GetOrCreate().FailWith($"Expected an error {because}, but got a response");
	}
}
