using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;

namespace SharpDbg.Cli.Tests;

public class FSharpTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string FilePath = Path.JoinFromGitRoot("tests", "FSharpConsoleApp", "Program.fs");

	[Theory]
	[InlineData("n = 2", "n == 2")]
	[InlineData("a.B=2 && c <> 3", "a.B==2 && c != 3")]
	[InlineData("n <- 2", "n = 2")]
	[InlineData("n == 2 || n <= 3 || n >= 4 || n != 5 || n < -1", "n == 2 || n <= 3 || n >= 4 || n != 5 || n < -1")]
	[InlineData("text = \"a = b <> c\"", "text == \"a = b <> c\"")]
	[InlineData("new Order { Id = 7 }.Id = 7", "new Order { Id = 7 }.Id == 7")]
	[InlineData("items.Where(x => x > 1).Count()", "items.Where(x => x > 1).Count()")]
	public void Operators_MeanWhatTheyMeanInFSharp(string expression, string expected) => FSharpOperators.ToCSharp(expression).Should().Be(expected);

	[Fact]
	public async Task AnEqualsSign_ComparesAndDoesNotAssign()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		await host.WithInitializeRequest()
			.WithLaunchRequest(Path.JoinFromGitRoot("artifacts", "bin", "FSharpConsoleApp", "debug", "FSharpConsoleApp.dll"), stopAtEntry: false, justMyCode: true)
			.WaitForInitializedEvent();
		var lines = File.ReadAllLines(FilePath).ToList();
		int Line(string text) => lines.FindIndex(line => line.Contains(text)) + 1;
		host.SendRequestSync(new SetBreakpointsArguments
		{
			Source = new Source { Path = FilePath },
			Breakpoints =
			[
				new SourceBreakpoint { Line = Line("WriteLine(shape)"), Condition = "total = 12" },
				new SourceBreakpoint { Line = Line("WriteLine(total)") }
			]
		});
		host.WithConfigurationDoneRequest();

		var frame = host.GetTopStackFrame((await host.WaitForStoppedEvent()).ThreadId!.Value);
		string Evaluate(string expression) => host.SendRequestSync(new EvaluateArguments { Expression = expression, FrameId = frame.Id }).Result;
		frame.Line.Should().Be(Line("WriteLine(shape)"));
		Evaluate("total").Should().Be("12");
		Evaluate("shape = 5").Should().Be("false");
		Evaluate("shape").Should().Be("7");
		Evaluate("shape <> 5").Should().Be("true");
		Evaluate("count <- 10").Should().Be("10");
		Evaluate("List.length shapes").Should().Contain("not supported").And.NotContain("format specifier");
		Evaluate("shapes.Length").Should().Be("3");

		host.WithContinueRequest();
		frame = host.GetTopStackFrame((await host.WaitForStoppedEvent()).ThreadId!.Value);
		frame.Line.Should().Be(Line("WriteLine(total)"));
		Evaluate("total").Should().Be("21"); // the condition changed nothing on its way
		Evaluate("count").Should().Be("11");
	}
}
