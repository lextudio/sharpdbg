using AwesomeAssertions;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;
using SharpDbg.Infrastructure.Debugger.Breakpoints;

namespace SharpDbg.Cli.Tests;

public class BreakpointFilterTests
{
	[Theory]
	[InlineData("ThreadName = \"Worker\"", true)]
	[InlineData("threadname==worker", true)]
	[InlineData("ThreadName != \"Worker\"", false)]
	[InlineData("!(ThreadId = 12)", false)]
	[InlineData("ThreadId = 13 || ThreadId = 12 & ProcessId = 7", true)]
	[InlineData("(ThreadId = 13 || ThreadId = 12) && ProcessId = 8", false)]
	[InlineData("ProcessName = \"MyApp\" & ProcessName = MyApp.exe", true)]
	[InlineData("ProcessName = My", false)]
	[InlineData("MachineName = x", false)]
	[InlineData("MachineName != x", true)]
	public void Matches(string filter, bool expected)
		=> BreakpointFilter.Parse(filter)!.Matches(name => name switch { "ThreadId" => "12", "ThreadName" => "Worker", "ProcessId" => "7", "ProcessName" => "MyApp.exe", _ => null }).Should().Be(expected);

	[Fact]
	public void AProcessNameWithoutExtension_IsAlsoFoundByItsWindowsName()
		=> BreakpointFilter.Parse("ProcessName = MyApp.exe")!.Matches(_ => "MyApp").Should().BeTrue();

	[Theory]
	[InlineData("Thread = 1", 1)]
	[InlineData("ThreadId 1", 10)]
	[InlineData("ThreadId =", 11)]
	[InlineData("(ThreadId = 1", 14)]
	[InlineData("ThreadId = 1 ThreadId = 2", 14)]
	[InlineData("ThreadName = \"a", 14)]
	public void AnInvalidFilter_SaysWhere(string filter, int position)
		=> FluentActions.Invoking(() => BreakpointFilter.Parse(filter)).Should().Throw<FormatException>().WithMessage($"*at position {position}.");

	[Theory]
	[InlineData(null)]
	[InlineData(" ")]
	public void NoFilter(string? filter) => BreakpointFilter.Parse(filter).Should().BeNull();

	[Theory]
	[InlineData("MyApp.*", "myapp.DLL", true)]
	[InlineData("MyApp.dll, Other.dll", "Third.dll", false)]
	[InlineData("!System.*", "System.Private.CoreLib.dll", false)]
	[InlineData("!System.*", "MyApp.dll", true)]
	[InlineData("!System.*", null, true)]
	[InlineData("MyApp.dll", null, false)]
	public void ExceptionModules(string modules, string? module, bool expected) => ExceptionConditionMatcher.MatchesModule(modules, module).Should().Be(expected);
}

public class BreakpointRulesTests(ITestOutputHelper testOutputHelper)
{
	private static string FilePath(string name) => Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", name);

	[Fact]
	public async Task ABreakpoint_WaitsForAnother_AndKeepsItsCountWhenSetAgain()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		// Line 15 comes by before line 22 does, which only then activates it
		List<SharpDbgBreakpointRequest> breakpoints = [new(15, HitCondition: ">=2", Key: "waiting", WaitFor: "first"), new(22, HitCondition: "2", Key: "first")];
		host.WithBreakpointsRequest(FilePath("MyClass.cs"), breakpoints)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(debuggee.Id, true);
		var stop = await host.WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(22, "nothing has hit the breakpoint line 15 waits for");

		// Its second hit from now on; the first comes by with the breakpoint of an unrelated change
		host.WithBreakpointsRequest(FilePath("MyClass.cs"), [.. breakpoints, new(12, HitCondition: "2", Key: "other")]).WithContinueRequest();
		stop = await host.WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(12);
		// Had the count started again, line 12 of the next pass would come first
		host.WithBreakpointsRequest(FilePath("MyClass.cs"), [.. breakpoints, new(12, HitCondition: "1", Key: "next")]).WithContinueRequest();
		stop = await host.WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(15);
	}

	[Fact]
	public async Task AFilter_LimitsABreakpointToAThread()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest(FilePath("OtherThreadBreakpointDuringStepClass.cs"),
				[
					new SharpDbgBreakpointRequest(36, Filter: "ThreadName = \"Another\""),
					new SharpDbgBreakpointRequest(37, Filter: $"ThreadName = \"OtherThreadBreakpointDuringStepWorker\" & ProcessId = {debuggee.Id}"),
					new SharpDbgBreakpointRequest(38, Filter: "Thread = 1")
				], out var response)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(debuggee.Id, true);
		(await host.WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(37);
		response.Breakpoints[2].Verified.Should().BeFalse();
		response.Breakpoints[2].Message.Should().StartWith("Invalid breakpoint filter: one of ThreadId");
	}

	[Fact]
	public async Task ASnapshotPoint_EvaluatesItsExpressions_AndEndsAtItsLimit()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest(FilePath("MyClass.cs"),
				[
					new SharpDbgBreakpointRequest(15, Snapshot: true, SnapshotLimit: 2, SnapshotExpressions: ["myInt + 1", "this._intList.Count", "missing"]),
					new SharpDbgBreakpointRequest(22, HitCondition: "4")
				])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(debuggee.Id, true);
		await host.WaitForStoppedEvent();
		var snapshots = host.ReceivedEvents.OfType<SnapshotTakenEvent>().ToList();
		snapshots.Select(snapshot => snapshot.HitCount).Should().Equal(1, 2);
		snapshots[1].Expressions.Select(result => result.Name).Should().Equal("myInt + 1", "this._intList.Count", "missing");
		snapshots[1].Expressions.Take(2).Select(result => result.Value).Should().Equal("5", "4");
		snapshots[1].Expressions[2].Value.Should().Contain("missing");
	}

	[Theory]
	// int.Parse throws in the framework, which the program's code called
	[InlineData("ExternalCode", "DebuggableConsoleApp.*", false)]
	[InlineData("ExternalCode", "!System.*", false)]
	[InlineData("ExternalCode", "System.*", true)]
	[InlineData("Normal", "!System.*", true)]
	[InlineData("Normal", "System.*", false)]
	public async Task AnExceptionBreakpoint_IsLimitedToTheModulesThatThrow(string exception, string modules, bool stops)
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.SendRequestSync(new SetExceptionBreakpointsArguments
		{
			// The first leaves out everything the second is for, which decides for itself
			Filters = [],
			FilterOptions = [new() { FilterId = "all", Condition = "No.Such,!System.*" }, new() { FilterId = "all", Condition = "System.*", AdditionalProperties = new() { ["modules"] = modules } }]
		});
		host.WithBreakpointsRequest([24], FilePath("Program.cs"))
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(debuggee.Id, true);
		var stop = await host.WaitForStoppedEvent();
		host.Evaluate(host.GetTopStackFrame(stop.ThreadId!.Value).Id, $"exceptionToThrow = ExceptionToThrow.{exception}");
		host.WithContinueRequest();
		stop = await host.WaitForStoppedEvent();
		(stop.Reason == StoppedEvent.ReasonValue.Exception).Should().Be(stops);
	}
}
