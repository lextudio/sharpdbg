using System.Globalization;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Visual Studio's format specifiers, written after an expression in the Watch window or an evaluate request:
/// <c>count,h</c>, <c>name,nq</c>, <c>items,results</c>. <c>nq</c> shows a string without quotes, <c>h</c> or <c>x</c>
/// (<c>H</c> or <c>X</c> for upper case) shows integers in hexadecimal, <c>d</c> in decimal, <c>raw</c> the raw structure
/// without DebuggerDisplay, ToString or the debugger proxy, and <c>results</c> the items of an enumerable.
/// </summary>
public readonly record struct FormatSpecifiers(bool NoQuotes, bool Hex, bool UpperHex, bool Decimal, bool Raw, bool Results)
{
	public bool IsEmpty => this == default;

	/// <summary>Whether integers are to be shown in hexadecimal, <paramref name="hexByDefault"/> being the client's choice.</summary>
	public bool ShowsHex(bool hexByDefault) => Decimal is false && (Hex || hexByDefault);

	/// <summary>
	/// Splits the specifiers off <paramref name="expression"/>: those after its last comma outside brackets and literals, when
	/// every one of them is known. Otherwise the whole text is the expression, for the compiler to judge.
	/// </summary>
	public static FormatSpecifiers Parse(string expression, out string bareExpression)
	{
		bareExpression = expression;
		var comma = LastTopLevelComma(expression);
		if (comma < 0) return default;
		var specifiers = new FormatSpecifiers();
		foreach (var part in expression[(comma + 1)..].Split(','))
		{
			switch (part.Trim())
			{
				case "nq": specifiers = specifiers with { NoQuotes = true }; break;
				case "h" or "x": specifiers = specifiers with { Hex = true }; break;
				case "H" or "X": specifiers = specifiers with { Hex = true, UpperHex = true }; break;
				case "d": specifiers = specifiers with { Decimal = true }; break;
				case "raw": specifiers = specifiers with { Raw = true }; break;
				case "results": specifiers = specifiers with { Results = true }; break;
				default: return default;
			}
		}
		var bare = expression[..comma].TrimEnd();
		if (bare.Length is 0) return default;
		// The first comma of a run of specifiers ("x,h,nq"): what is left before it is the expression
		var inner = Parse(bare, out var innerBare);
		if (inner.IsEmpty is false)
		{
			bareExpression = innerBare;
			return new(inner.NoQuotes || specifiers.NoQuotes, inner.Hex || specifiers.Hex, inner.UpperHex || specifiers.UpperHex,
				inner.Decimal || specifiers.Decimal, inner.Raw || specifiers.Raw, inner.Results || specifiers.Results);
		}
		bareExpression = bare;
		return specifiers;
	}

	static int LastTopLevelComma(string text)
	{
		var depth = 0;
		var last = -1;
		for (var i = 0; i < text.Length; i++)
		{
			switch (text[i])
			{
				case '"' or '\'':
					var verbatim = text[i] is '"' && i > 0 && text[i - 1] is '@';
					i = SkipLiteral(text, i, verbatim);
					if (i < 0) return -1;
					break;
				case '(' or '[' or '{':
					depth++;
					break;
				case ')' or ']' or '}':
					depth--;
					break;
				case ',' when depth is 0:
					last = i;
					break;
			}
		}
		return last;
	}

	/// <summary>The index of the literal's closing quote, or -1 when it has none.</summary>
	static int SkipLiteral(string text, int start, bool verbatim)
	{
		var quote = text[start];
		for (var i = start + 1; i < text.Length; i++)
		{
			if (verbatim && text[i] is '"' && i + 1 < text.Length && text[i + 1] is '"') { i++; continue; }
			if (verbatim is false && text[i] is '\\') { i++; continue; }
			if (text[i] == quote) return i;
		}
		return -1;
	}

	/// <summary>
	/// <paramref name="value"/>, an integer of the type <paramref name="friendlyTypeName"/> as the debugger shows it, in hexadecimal
	/// with the digits of the type's size, as Visual Studio shows it: <c>0x0000002a</c>; a char keeps its character
	/// (<c>0x0061 'a'</c>). Any other value is returned as it is.
	/// </summary>
	public static string ToHex(string value, string? friendlyTypeName, bool upperCase = false)
	{
		if (friendlyTypeName is null) return value;
		var type = friendlyTypeName.TrimEnd('?');
		var digits = type switch
		{
			"sbyte" or "byte" => 2,
			"short" or "ushort" or "char" => 4,
			"int" or "uint" => 8,
			"long" or "ulong" => 16,
			"nint" or "nuint" => IntPtr.Size * 2,
			_ => 0
		};
		if (digits is 0) return value;
		var number = value;
		var rest = "";
		if (type is "char" && value.IndexOf(' ') is > 0 and var space)
		{
			number = value[..space];
			rest = value[space..];
		}
		ulong bits;
		if (long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signed)) bits = unchecked((ulong)signed);
		else if (ulong.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var unsigned)) bits = unsigned;
		else return value;
		if (digits < 16) bits &= (1UL << (digits * 4)) - 1;
		return "0x" + bits.ToString((upperCase ? "X" : "x") + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) + rest;
	}
}
