using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

public class FormatSpecifierTests(ITestOutputHelper testOutputHelper)
{
	[Theory]
	[InlineData("x,h", "x", "h")]
	[InlineData("x, nq", "x", "nq")]
	[InlineData("x,h,nq", "x", "h nq")]
	[InlineData("Max(a, b),X", "Max(a, b)", "h H")]
	[InlineData("items[1, 2],d", "items[1, 2]", "d")]
	[InlineData("list,results", "list", "results")]
	[InlineData("obj,raw", "obj", "raw")]
	[InlineData("\"a,h\"", "\"a,h\"", "")]
	[InlineData("@\"a\"\",h\"", "@\"a\"\",h\"", "")]
	[InlineData("'\\'',h", "'\\''", "h")]
	[InlineData("x,y", "x,y", "")]
	[InlineData("new Dictionary<int,string>()", "new Dictionary<int,string>()", "")]
	[InlineData(",h", ",h", "")]
	public void Parse_SplitsTheKnownSpecifiersOffTheExpression(string text, string expression, string specifiers)
	{
		var parsed = FormatSpecifiers.Parse(text, out var bare);
		bare.Should().Be(expression);
		string.Join(" ", new[] { parsed.Hex ? "h" : null, parsed.UpperHex ? "H" : null, parsed.NoQuotes ? "nq" : null, parsed.Decimal ? "d" : null, parsed.Raw ? "raw" : null, parsed.Results ? "results" : null }.Where(s => s is not null))
			.Should().Be(specifiers);
	}

	[Theory]
	[InlineData("42", "int", false, "0x0000002a")]
	[InlineData("42", "int", true, "0x0000002A")]
	[InlineData("-1", "int", false, "0xffffffff")]
	[InlineData("-1", "sbyte", false, "0xff")]
	[InlineData("255", "byte", false, "0xff")]
	[InlineData("18446744073709551615", "ulong", false, "0xffffffffffffffff")]
	[InlineData("4", "int?", false, "0x00000004")]
	[InlineData("97 'a'", "char", false, "0x0061 'a'")]
	[InlineData("1.5", "double", false, "1.5")]
	[InlineData("null", "int?", false, "null")]
	[InlineData("\"s\"", "string", false, "\"s\"")]
	public void ToHex_ShowsIntegersWithTheDigitsOfTheirSize(string value, string type, bool upperCase, string expected)
		=> FormatSpecifiers.ToHex(value, type, upperCase).Should().Be(expected);

	[Fact]
	public async Task Evaluate_AppliesFormatSpecifiersAndTheHexOption()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, process) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(process);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(process.Id)
			.WaitForInitializedEvent();
		debugProtocolHost
			.WithBreakpointsRequest(22, Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "MyClass.cs"))
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(process.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		debugProtocolHost.WithStackTraceRequest(stoppedEvent.ThreadId!.Value, out var stackTrace);
		var frameId = stackTrace.StackFrames!.First().Id;

		debugProtocolHost.Evaluate(frameId, "myInt,h").Result.Should().Be("0x00000004");
		debugProtocolHost.Evaluate(frameId, "myInt + 251,X").Result.Should().Be("0x000000FF");
		debugProtocolHost.Evaluate(frameId, "anotherVar,nq").Result.Should().Be("asdf");
		debugProtocolHost.Evaluate(frameId, "anotherVar").Result.Should().Be("\"asdf\"");

		// The elements of an array written with ',h' are in hexadecimal too
		var array = debugProtocolHost.Evaluate(frameId, "_intArray,h");
		debugProtocolHost.WithVariablesRequest(array.VariablesReference, out var elements);
		elements.Select(e => e.Value).Should().Equal("0x00000002", "0x00000003", "0x00000005", "0x00000007");

		// ',results': the items of a list in place of its members
		var results = debugProtocolHost.Evaluate(frameId, "_intList,results");
		debugProtocolHost.WithVariablesRequest(results.VariablesReference, out var items);
		items.Select(v => v.Value).Should().Equal("1", "4", "8", "25");
		// ',raw': the list's own fields, without its debugger proxy
		var raw = debugProtocolHost.Evaluate(frameId, "_intList,raw");
		debugProtocolHost.WithVariablesRequest(raw.VariablesReference, out var fields);
		fields.Should().Contain(v => v.Name == "_items");
		// ',d' wins over the client's hexadecimal option, which applies otherwise
		var hexOption = new EvaluateArguments { Expression = "myInt", FrameId = frameId, Context = EvaluateArguments.ContextValue.Repl, Format = new ValueFormat { Hex = true } };
		debugProtocolHost.SendRequestSync(hexOption).Result.Should().Be("0x00000004");
		debugProtocolHost.SendRequestSync(hexOption with { Expression = "myInt,d" }).Result.Should().Be("4");
	}
}
