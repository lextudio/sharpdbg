using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class VisualBasicTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string FilePath = Path.JoinFromGitRoot("tests", "VisualBasicConsoleApp", "Program.vb");

	[Fact]
	public async Task Expressions_AreVisualBasic()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		await host.WithInitializeRequest()
			.WithLaunchRequest(Path.JoinFromGitRoot("artifacts", "bin", "VisualBasicConsoleApp", "debug", "VisualBasicConsoleApp.dll"), stopAtEntry: false, justMyCode: true)
			.WaitForInitializedEvent();
		var lines = File.ReadAllLines(FilePath).ToList();
		int Line(string text) => lines.FindIndex(line => line.Contains(text)) + 1;
		host.SendRequestSync(new SetBreakpointsArguments
		{
			Source = new Source { Path = FilePath },
			Breakpoints =
			[
				new SourceBreakpoint { Line = Line("Return sum"), Condition = "count = 2 AndAlso Not (Customer Is Nothing)" },
				new SourceBreakpoint { Line = Line("Return product") },
				new SourceBreakpoint { Line = Line("WriteLine(before)") },
				new SourceBreakpoint { Line = Line("WriteLine(kept)") }
			]
		});
		host.WithConfigurationDoneRequest();
		using var assertionScope = new AssertionScope();

		var frame = host.GetTopStackFrame((await host.WaitForStoppedEvent()).ThreadId!.Value);
		frame.Line.Should().Be(Line("Return sum"));
		var localsReference = 0;
		string Evaluate(string expression)
		{
			var result = host.SendRequestSync(new EvaluateArguments { Expression = expression, FrameId = frame.Id }).Result;
			testOutputHelper.WriteLine($"{expression} -> {result}");
			return result;
		}
		Evaluate("count").Should().Be("2");
		Evaluate("SUM").Should().Be("12"); // names have no case
		Evaluate("numbers(1) + sum").Should().Be("32");
		Evaluate("numbers.Length \\ 2").Should().Be("1");
		Evaluate("sum Mod 5 = 2 And sum <> 3").Should().Be("true");
		Evaluate("2 ^ 3").Should().Be("8");
		Evaluate("Me.Id").Should().Be("42");
		Evaluate("Me(3)").Should().Be("\"item 3\"");
		Evaluate("Customer & \"!\"").Should().Be("\"Ada!\"");
		Evaluate("Customer = \"Ada\"").Should().Be("true");
		Evaluate("secret").Should().Be("\"hidden\"");
		Evaluate("calls").Should().Be("2");
		Evaluate("If(count > 1, \"many\", \"one\")").Should().Be("\"many\"");
		Evaluate("CType(sum, Long)").Should().Be("12");
		Evaluate("DirectCast(CObj(Me), Order).Id").Should().Be("42");
		Evaluate("TypeOf CObj(Me) Is Order").Should().Be("true");
		Evaluate("New Order With {.Id = 7}.Id").Should().Be("7");
		Evaluate("numbers.Where(Function(n) n > 10).Count()").Should().Be("2");
		Evaluate("$pid > 0").Should().Be("true");
		Evaluate("count ==").Should().StartWith("error");
		Evaluate("missing").Should().Contain("'missing' is not declared");
		Evaluate("Me").Should().Be("Order 42 \"Ada\"");

		List<Variable> Variables(int reference)
		{
			var variables = host.SendRequestSync(new VariablesArguments { VariablesReference = reference }).Variables.ToList();
			foreach (var variable in variables) testOutputHelper.WriteLine($"  {variable.Name} = {variable.Value}");
			return variables;
		}
		List<Variable> Locals()
		{
			host.WithScopesRequest(frame.Id, out var scopes);
			localsReference = scopes.Scopes.First().VariablesReference;
			return Variables(localsReference);
		}
		string Set(int reference, string name, string value) => host.SendRequestSync(new SetVariableArguments { VariablesReference = reference, Name = name, Value = value }).Value;

		// An assignment is a statement in Visual Basic, and "sum = 5" as an expression a comparison
		var locals = Locals();
		locals.Select(variable => variable.Name).Should().Equal("Me", "count", "numbers", "Total", "sum", "size"); // a function's name holds its result
		Set(localsReference, "sum", "count + 100").Should().Be("102");
		Evaluate("sum").Should().Be("102");
		Set(locals.Single(variable => variable.Name is "numbers").VariablesReference, "[1]", "&HFF").Should().Be("255");
		Evaluate("numbers(1)").Should().Be("255");
		Set(locals.Single(variable => variable.Name is "Me").VariablesReference, "Customer", "Nothing").Should().Be("null");
		Evaluate("Customer Is Nothing").Should().Be("true");

		// Through a setter, which runs in the debuggee and has to change the variable itself
		Set(locals.Single(variable => variable.Name is "size").VariablesReference, "Width", "Math.Abs(-7) * -1").Should().Be("7");
		Evaluate("size.Width").Should().Be("7");
		Evaluate("sum").Should().Be("102");

		// The variables of a closure and of a state machine
		host.WithContinueRequest();
		frame = host.GetTopStackFrame((await host.WaitForStoppedEvent()).ThreadId!.Value);
		Evaluate("factor * 100 + offset * 10 + value").Should().Be("523");
		Locals().Select(variable => $"{variable.Name}={variable.Value}").Should().BeEquivalentTo("factor=5", "offset=2", "value=3", "product=17");
		Set(localsReference, "offset", "9").Should().Be("9");
		Evaluate("offset").Should().Be("9");
		host.WithContinueRequest();
		frame = host.GetTopStackFrame((await host.WaitForStoppedEvent()).ThreadId!.Value);
		Evaluate("before + seconds").Should().Be("15");
		Locals().Select(variable => $"{variable.Name}={variable.Value}").Should().BeEquivalentTo("seconds=7", "before=8");

		host.WithContinueRequest();
		frame = host.GetTopStackFrame((await host.WaitForStoppedEvent()).ThreadId!.Value);
		Locals();
		Set(localsReference, "kept", "$exception").Should().Contain("InvalidOperationException");
		Evaluate("kept.Message & $exception.Message").Should().Be("\"caughtcaught\"");
	}

	[Fact]
	public async Task StepOver_FollowsAnAwait()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		await host.WithInitializeRequest()
			.WithLaunchRequest(Path.JoinFromGitRoot("artifacts", "bin", "VisualBasicConsoleApp", "debug", "VisualBasicConsoleApp.dll"), stopAtEntry: false, justMyCode: true)
			.WaitForInitializedEvent();
		var awaitLine = File.ReadAllLines(FilePath).ToList().FindIndex(line => line.Contains("Await ")) + 1;
		host.WithBreakpointsRequest([awaitLine], FilePath).WithConfigurationDoneRequest();
		var threadId = (await host.WaitForStoppedEvent()).ThreadId!.Value;

		var stopped = await host.WithStepOverRequest(threadId).WaitForStoppedEvent();

		stopped.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		host.GetTopStackFrame(stopped.ThreadId!.Value).Line.Should().Be(awaitLine + 1);
	}
}
