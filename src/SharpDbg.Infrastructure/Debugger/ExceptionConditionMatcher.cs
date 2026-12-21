namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Matches an exception type against the conditions of the exception breakpoints of one filter.
/// A condition is a list of exception type names separated by commas or white space. A name may use <c>*</c> (any run of
/// characters) and <c>?</c> (one character) as wildcards, and a leading <c>!</c> excludes that type (and only that one).
/// Exclusions win over inclusions whatever the order of the tokens or of the breakpoints, and a lone <c>!</c> is ignored.
/// </summary>
public static class ExceptionConditionMatcher
{
	/// <summary>True when the breakpoints of one filter want a stop for <paramref name="exceptionType"/>.</summary>
	/// <param name="conditions">The condition of each breakpoint of the filter; null or empty means "every exception".</param>
	public static bool Matches(IEnumerable<string?> conditions, string exceptionType)
	{
		var anyBreakpoint = false;
		var included = false;
		foreach (var condition in conditions)
		{
			anyBreakpoint = true;
			var (positives, negatives) = Parse(condition);
			if (negatives.Any(pattern => IsMatch(pattern, exceptionType))) return false;
			if (positives.Count is 0 || positives.Any(pattern => IsMatch(pattern, exceptionType))) included = true;
		}
		return anyBreakpoint && included;
	}

	/// <summary>True when an exception thrown in <paramref name="moduleName"/> is one of <paramref name="modules"/>: names with
	/// wildcards such as <c>MyApp.*</c>, or <c>!System.*</c> to leave modules out. An unknown module is in none.</summary>
	public static bool MatchesModule(string modules, string? moduleName)
		=> Matches([modules.ToLowerInvariant()], moduleName?.ToLowerInvariant() ?? "");

	/// <summary>True when one of the conditions excludes <paramref name="exceptionType"/> with a <c>!</c> token.</summary>
	public static bool Excludes(IEnumerable<string?> conditions, string exceptionType)
		=> conditions.Any(condition => Parse(condition).Negatives.Any(pattern => IsMatch(pattern, exceptionType)));

	internal static (List<string> Positives, List<string> Negatives) Parse(string? condition)
	{
		var positives = new List<string>();
		var negatives = new List<string>();
		if (string.IsNullOrWhiteSpace(condition)) return (positives, negatives);
		foreach (var token in condition.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			if (token[0] is '!')
			{
				var name = token[1..];
				if (name.Length > 0) negatives.Add(name); // a lone '!' names nothing and is ignored
			}
			else
			{
				positives.Add(token);
			}
		}
		return (positives, negatives);
	}

	/// <summary>Ordinal match of the whole type name, with <c>*</c> and <c>?</c> wildcards.</summary>
	public static bool IsMatch(string pattern, string text)
	{
		int p = 0, t = 0, star = -1, starText = 0;
		while (t < text.Length)
		{
			if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
			{
				p++;
				t++;
			}
			else if (p < pattern.Length && pattern[p] == '*')
			{
				star = p++;
				starText = t;
			}
			else if (star >= 0)
			{
				p = star + 1;
				t = ++starText;
			}
			else
			{
				return false;
			}
		}
		while (p < pattern.Length && pattern[p] == '*') p++;
		return p == pattern.Length;
	}
}
