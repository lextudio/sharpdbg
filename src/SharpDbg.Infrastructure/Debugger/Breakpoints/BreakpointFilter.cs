namespace SharpDbg.Infrastructure.Debugger.Breakpoints;

/// <summary>
/// Which threads and processes a breakpoint is for, in Visual Studio's syntax: <c>ThreadName = "Worker"</c>, <c>ThreadId = 12</c>,
/// <c>ProcessId</c>, <c>ProcessName</c> or <c>MachineName</c>, also with <c>!=</c>, combined with <c>&amp;</c>, <c>||</c>, <c>!</c>
/// and parentheses. Names compare without regard to case.
/// </summary>
public sealed class BreakpointFilter
{
	private static readonly string[] Names = ["ThreadId", "ThreadName", "ProcessId", "ProcessName", "MachineName"];

	private readonly Func<Func<string, string?>, bool> _matches;

	private BreakpointFilter(string text, Func<Func<string, string?>, bool> matches) => (Text, _matches) = (text, matches);

	public string Text { get; }

	/// <param name="valueOf">The value of one of the names above; null when there is none, which equals no value</param>
	public bool Matches(Func<string, string?> valueOf) => _matches(valueOf);

	/// <returns>null when there is no filter</returns>
	/// <exception cref="FormatException">The text is not a filter; the message says where</exception>
	public static BreakpointFilter? Parse(string? text)
	{
		if (string.IsNullOrWhiteSpace(text)) return null;
		var parser = new Parser(text);
		return new BreakpointFilter(text, parser.ParseAll());
	}

	private sealed class Parser(string text)
	{
		private int _position;

		public Func<Func<string, string?>, bool> ParseAll()
		{
			var result = ParseOr();
			SkipWhiteSpace();
			return _position == text.Length ? result : throw Error("'&' or '||' expected");
		}

		private Func<Func<string, string?>, bool> ParseOr()
		{
			var left = ParseAnd();
			while (Take("||"))
			{
				var (first, second) = (left, ParseAnd());
				left = valueOf => first(valueOf) || second(valueOf);
			}
			return left;
		}

		private Func<Func<string, string?>, bool> ParseAnd()
		{
			var left = ParseTest();
			while (Take("&&") || Take("&"))
			{
				var (first, second) = (left, ParseTest());
				left = valueOf => first(valueOf) && second(valueOf);
			}
			return left;
		}

		private Func<Func<string, string?>, bool> ParseTest()
		{
			if (Take("!"))
			{
				var negated = ParseTest();
				return valueOf => negated(valueOf) is false;
			}
			if (Take("("))
			{
				var inner = ParseOr();
				return Take(")") ? inner : throw Error("')' expected");
			}
			SkipWhiteSpace();
			var start = _position;
			while (_position < text.Length && char.IsLetter(text[_position])) _position++;
			var word = text[start.._position];
			if (Names.FirstOrDefault(name => name.Equals(word, StringComparison.OrdinalIgnoreCase)) is not { } known)
			{
				_position = start;
				throw Error($"one of {string.Join(", ", Names)} expected");
			}
			var isEqual = Take("!=") is false;
			if (isEqual && Take("==") is false && Take("=") is false) throw Error("'=' or '!=' expected");
			var value = ParseValue();
			return known is "ProcessName"
				? valueOf => IsProcessName(valueOf(known), value) == isEqual
				: valueOf => string.Equals(valueOf(known), value, StringComparison.OrdinalIgnoreCase) == isEqual;
		}

		private string ParseValue()
		{
			SkipWhiteSpace();
			if (_position < text.Length && text[_position] is '"')
			{
				var end = text.IndexOf('"', _position + 1);
				if (end < 0) throw Error("'\"' expected at the end of the text");
				var quoted = text[(_position + 1)..end];
				_position = end + 1;
				return quoted;
			}
			var start = _position;
			while (_position < text.Length && (char.IsLetterOrDigit(text[_position]) || text[_position] is '.' or '_' or '-')) _position++;
			return _position > start ? text[start.._position] : throw Error("a value expected");
		}

		// With or without the extension, as Windows' tools leave it out
		private static bool IsProcessName(string? actual, string value) => actual is not null
			&& (actual.Equals(value, StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(actual).Equals(value, StringComparison.OrdinalIgnoreCase)
				|| actual.Equals(Path.GetFileNameWithoutExtension(value), StringComparison.OrdinalIgnoreCase) && value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

		private bool Take(string token)
		{
			SkipWhiteSpace();
			if (string.CompareOrdinal(text, _position, token, 0, token.Length) is not 0) return false;
			_position += token.Length;
			return true;
		}

		private void SkipWhiteSpace()
		{
			while (_position < text.Length && char.IsWhiteSpace(text[_position])) _position++;
		}

		private FormatException Error(string message) => new($"Invalid breakpoint filter: {message} at position {_position + 1}.");
	}
}
