using AwesomeAssertions;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

public class ExceptionConditionMatcherTests
{
	const string Ioe = "System.InvalidOperationException";

	[Theory]
	[InlineData(null, true)]
	[InlineData("", true)]
	[InlineData("System.InvalidOperationException", true)]
	[InlineData("System.FormatException", false)]
	[InlineData("System.FormatException, System.InvalidOperationException", true)]
	[InlineData("System.*", true)]
	[InlineData("*OperationException", true)]
	[InlineData("System.Invalid?perationException", true)]
	[InlineData("System.IO.*", false)]
	[InlineData("!System.FormatException", true)] // only FormatException is excluded, everything else still stops
	[InlineData("!System.InvalidOperationException", false)]
	[InlineData("!System.*", false)]
	[InlineData("System.*, !System.InvalidOperationException", false)] // the exclusion wins
	[InlineData("!System.InvalidOperationException System.*", false)] // whatever the order
	[InlineData("!", true)] // a lone '!' names nothing and no longer disables the breakpoint
	[InlineData("!, System.FormatException", false)]
	public void A_single_breakpoint_condition(string? condition, bool expected)
		=> ExceptionConditionMatcher.Matches([condition], Ioe).Should().Be(expected);

	[Fact]
	public void No_breakpoint_for_the_filter_never_matches()
		=> ExceptionConditionMatcher.Matches([], Ioe).Should().BeFalse();

	[Fact]
	public void An_exclusion_in_one_breakpoint_wins_over_an_inclusion_in_another_in_either_order()
	{
		ExceptionConditionMatcher.Matches(["System.InvalidOperationException", "!System.InvalidOperationException"], Ioe).Should().BeFalse();
		ExceptionConditionMatcher.Matches(["!System.InvalidOperationException", "System.InvalidOperationException"], Ioe).Should().BeFalse();
		ExceptionConditionMatcher.Matches(["!System.FormatException", "System.ArgumentException"], Ioe).Should().BeTrue();
	}

	[Theory]
	[InlineData("!System.InvalidOperationException", true)]
	[InlineData("!System.*", true)]
	[InlineData("System.InvalidOperationException", false)] // a positive condition never excludes
	[InlineData("!", false)]
	[InlineData(null, false)]
	public void The_unhandled_filter_only_excludes(string? condition, bool excluded)
		=> ExceptionConditionMatcher.Excludes([condition], Ioe).Should().Be(excluded);

	[Theory]
	[InlineData("*", "", true)]
	[InlineData("a*b*c", "aXbYc", true)]
	[InlineData("a*b*c", "aXbY", false)]
	[InlineData("**", "abc", true)]
	[InlineData("abc", "ABC", false)] // type names are matched ordinally
	public void Wildcards_match_the_whole_name(string pattern, string text, bool expected)
		=> ExceptionConditionMatcher.IsMatch(pattern, text).Should().Be(expected);
}
