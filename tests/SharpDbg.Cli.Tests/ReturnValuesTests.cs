using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class ReturnValuesTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string SourceFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ReturnValuesClass.cs");
	private const int SumLine = 12;
	private const int TextLine = 13;
	private const int CountdownLine = 22;
	private const int NullableLine = 24;
	private const int SpanLine = 26;
	private const int AsyncLine = 32;
	private const int AddBodyLine = 38;

	[Fact]
	public async Task StepOver_ListsWhatEachCallOfTheStatementReturned()
	{
		using var session = await StopAtLine(SumLine);
		using var assertionScope = new AssertionScope();

		ReturnValueScope(session).Should().BeNull("nothing has been stepped over yet");
		await StepOver(session);
		Values(session).Should().Equal(("ReturnValuesClass.Add returned", "int", "3"), ("ReturnValuesClass.Add returned", "int", "6"));
		await StepOver(session);
		Values(session).Should().Equal(("ReturnValuesClass.Describe returned", "string", "\"value 6\""));
		await StepOver(session);
		Values(session).Should().Equal(("ReturnValuesClass.CreatePoint returned", "DebuggableConsoleApp.ReturnValuesClass.Point", "Point { X = 4, Y = 5 }"));
		await StepOver(session);
		Values(session).Should().Contain(("ReturnValuesClass.CreatePoint returned", "DebuggableConsoleApp.ReturnValuesClass.Point", "Point { X = 6, Y = 7 }"));
		await StepOver(session);
		Values(session).Select(value => value.Value).Should().Equal("Green");
		await StepOver(session);
		Values(session).Select(value => value.Value).Should().Equal("null");
		await StepOver(session);
		Values(session).Select(value => (value.Name, value.Value)).Should().Equal(("ReturnValuesClass.CreatePair returned", "[left, 8]"));
		// Neither the constructor nor List.Add returns anything, but a property's getter does
		await StepOver(session);
		Values(session).Should().Equal(("Point.get_X returned", "int", "4"));
		await StepOver(session);
		ReturnValueScope(session).Should().BeNull();
	}

	[Fact]
	public async Task ReturnValue_CanBeExpandedAndUsedInAnExpression()
	{
		using var session = await StopAtLine(SumLine);
		using var assertionScope = new AssertionScope();

		await StepOver(session);
		session.Evaluate("$ReturnValue").Should().Be("6");
		session.Evaluate("$ReturnValue1 + $ReturnValue2 * 10").Should().Be("63");
		session.Evaluate("$ReturnValue + sum").Should().Be("12");
		session.Host.Evaluate(session.TopFrameId, "$ReturnValue1").Result.Should().Be("3");
		await StepOver(session);
		session.Evaluate("$ReturnValue.Length").Should().Be("7");
		session.Host.WithScopesRequest(session.TopFrameId, out var scopes);
		session.Host.SendRequestSync(new SetVariableArguments { VariablesReference = scopes.Scopes[0].VariablesReference, Name = "sum", Value = "$ReturnValue.Length + 1" }).Value.Should().Be("8");
		await StepOver(session);
		session.Evaluate("$ReturnValue.X + $ReturnValue.Y").Should().Be("9");

		session.Host.WithVariablesRequest(ReturnValueScope(session)!.VariablesReference, out var variables);
		variables.Single().EvaluateName.Should().Be("$ReturnValue1");
		session.Host.WithVariablesRequest(variables.Single().VariablesReference, out var members);
		members.Should().Contain(member => member.Name == "X" && member.Value == "4");

		// Past the statements that create the Named and get the color
		await StepOver(session);
		await StepOver(session);
		await StepOver(session);
		session.Evaluate("$ReturnValue == null").Should().Be("true");
	}

	// The runtime does not support reading every kind of return value: on macOS arm64 it refuses a Nullable<int>
	[Fact]
	public async Task StepOver_ACallThatReturnsANullable_ShowsItsValueOrNothing()
	{
		using var session = await StopAtLine(NullableLine);
		using var assertionScope = new AssertionScope();

		var stop = await session.Host.WithStepOverRequest(session.ThreadId).WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(NullableLine + 1);
		if (Values(session) is { Count: > 0 } some) some.Should().Equal(("ReturnValuesClass.GetNullable returned", "int?", "5"));
		stop = await session.Host.WithStepOverRequest(session.ThreadId).WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(NullableLine + 2);
		if (Values(session) is { Count: > 0 } none) none.Should().Equal(("ReturnValuesClass.GetNullable returned", "int?", "null"));
	}

	// A span may refer to the stack, so it cannot be kept
	[Fact]
	public async Task StepOver_ACallThatReturnsARefStruct_ShowsOnlyItsType()
	{
		using var session = await StopAtLine(SpanLine);
		using var assertionScope = new AssertionScope();

		var stop = await session.Host.WithStepOverRequest(session.ThreadId).WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(SpanLine + 1);
		Values(session).Should().OnlyContain(value => value.Value == "{" + value.Type + "}");
		session.Evaluate("$ReturnValue").Should().StartWith("error:");
	}

	[Fact]
	public async Task ReturnValue_LastsUntilTheNextStatementIsSet()
	{
		using var session = await StopAtLine(TextLine);
		using var assertionScope = new AssertionScope();

		await StepOver(session);
		await StepOver(session);
		// Each use of the value lets go only of what it used itself
		for (var i = 0; i < 2; i++)
		{
			session.Evaluate("$ReturnValue").Should().Be("Point { X = 4, Y = 5 }");
			Values(session).Should().ContainSingle();
		}

		var target = session.Host.SendRequestSync(new GotoTargetsArguments { Source = new Source { Path = SourceFile }, Line = TextLine }).Targets.First();
		session.Host.SendRequestSync(new GotoArguments { ThreadId = session.ThreadId, TargetId = target.Id });
		(await session.Host.WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(TextLine);
		ReturnValueScope(session).Should().BeNull();
		session.Evaluate("$ReturnValue").Should().StartWith("error:");
	}

	[Fact]
	public async Task StepOut_ShowsWhatTheMethodReturned()
	{
		using var session = await StopAtLine(SumLine);
		using var assertionScope = new AssertionScope();

		await session.Host.WithStepInRequest(session.ThreadId).WaitForStoppedEvent();
		await session.Host.WithStepOutRequest(session.ThreadId).WaitForStoppedEvent();
		Values(session).Should().Equal(("ReturnValuesClass.Add returned", "int", "3"));
		// Only the call left is reported by the next step
		await StepOver(session);
		Values(session).Should().Equal(("ReturnValuesClass.Add returned", "int", "6"));
	}

	[Fact]
	public async Task StepOver_ARecursiveCall_ListsOnlyTheStatementsOwn()
	{
		using var session = await StopAtLine(CountdownLine);
		using var assertionScope = new AssertionScope();

		await StepOver(session);
		Values(session).Select(value => (value.Name, value.Value)).Should().Equal(
			("ReturnValuesClass.Countdown returned", "12"), ("ReturnValuesClass.Describe returned", "\"value 12\""));
	}

	[Fact]
	public async Task StepOver_AnAwait_ListsTheCallsAfterIt()
	{
		using var session = await StopAtLine(AsyncLine);
		using var assertionScope = new AssertionScope();

		var stop = await session.Host.WithStepOverRequest(session.ThreadId).WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(AsyncLine + 1);
		session.ThreadId = stop.ThreadId!.Value;
		if (ReturnValueScope(session) is not null) Values(session).Should().OnlyContain(value => value.Name.StartsWith("ReturnValuesClass."));
	}

	[Fact]
	public async Task ABreakpointInACalledMethod_ShowsNoReturnValuesOfTheEndedStep()
	{
		using var session = await StopAtLine(SumLine);
		using var assertionScope = new AssertionScope();

		session.Host.WithBreakpointsRequest([AddBodyLine], SourceFile);
		(await session.Host.WithStepOverRequest(session.ThreadId).WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(AddBodyLine);
		ReturnValueScope(session).Should().BeNull();
		session.Host.WithClearBreakpointsRequest(SourceFile);
		await session.Host.WithStepOutRequest(session.ThreadId).WaitForStoppedEvent();
		Values(session).Should().Equal(("ReturnValuesClass.Add returned", "int", "3"));
	}

	private static async Task StepOver(Session session) => await session.Host.WithStepOverRequest(session.ThreadId).WaitForStoppedEvent();

	private static Scope? ReturnValueScope(Session session)
	{
		session.Host.WithScopesRequest(session.TopFrameId, out var scopes);
		return scopes.Scopes.SingleOrDefault(scope => scope.PresentationHint == Scope.PresentationHintValue.ReturnValue);
	}

	private static List<(string Name, string? Type, string Value)> Values(Session session)
	{
		if (ReturnValueScope(session) is not { } scope) return [];
		session.Host.WithVariablesRequest(scope.VariablesReference, out var variables);
		return variables.Select(variable => (variable.Name, variable.Type, variable.Value)).ToList();
	}

	private async Task<Session> StopAtLine(int line)
	{
		var startSuspended = true;
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		var session = new Session(host, adapter, new ProcessKiller(debuggee));
		await host
			.WithInitializeRequest()
			.WithAttachRequest(debuggee.Id)
			.WaitForInitializedEvent();
		host
			.WithBreakpointsRequest([line], SourceFile)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(debuggee.Id, startSuspended);
		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(line);
		host.WithClearBreakpointsRequest(SourceFile);
		session.ThreadId = stoppedEvent.ThreadId!.Value;
		return session;
	}

	private sealed class Session(DebugProtocolHost host, IDisposable adapter, IDisposable debuggee) : IDisposable
	{
		public DebugProtocolHost Host => host;
		public int ThreadId { get; set; }
		public int TopFrameId => host.GetTopStackFrame(ThreadId).Id;
		public string Evaluate(string expression) => host.Evaluate(TopFrameId, expression).Result;

		public void Dispose()
		{
			host.Dispose();
			debuggee.Dispose();
			adapter.Dispose();
		}
	}
}
