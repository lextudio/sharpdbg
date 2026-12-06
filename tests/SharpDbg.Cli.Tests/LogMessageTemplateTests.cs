using AwesomeAssertions;
using SharpDbg.Infrastructure.Debugger;
using static SharpDbg.Infrastructure.Debugger.LogMessageTemplate;

namespace SharpDbg.Cli.Tests;

public class LogMessageTemplateTests
{
	[Theory]
	[InlineData("x", "x", null, null)]
	[InlineData("x:N2", "x", null, "N2")]
	[InlineData("x,8", "x", 8, null)]
	[InlineData("x,-8:N2", "x", -8, "N2")]
	[InlineData("when:HH:mm", "when", null, "HH:mm")]
	[InlineData("a ? b : c", "a ? b : c", null, null)]
	[InlineData("(a ? b : c):X", "(a ? b : c)", null, "X")]
	[InlineData("a?.b ?? c", "a?.b ?? c", null, null)]
	[InlineData("Max(a, b)", "Max(a, b)", null, null)]
	[InlineData("items[1, 2]:D", "items[1, 2]", null, "D")]
	[InlineData("\"a:b,c\"", "\"a:b,c\"", null, null)]
	[InlineData("x, y", "x, y", null, null)] // not an alignment: the hole stays one expression
	public void A_hole_splits_at_the_top_level(string hole, string expression, int? alignment, string? format)
		=> ParseHole(hole).Should().Be(new Hole(expression, alignment, format));

	[Fact]
	public void Alignment_pads_like_an_interpolated_string()
	{
		Align("7", 3).Should().Be("  7");
		Align("7", -3).Should().Be("7  ");
		Align("1234", 2).Should().Be("1234");
	}
}
