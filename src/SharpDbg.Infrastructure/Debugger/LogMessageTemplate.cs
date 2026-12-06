namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// The <c>{expression,alignment:format}</c> holes of a logpoint message, as in a C# interpolated string (<c>{value,8:N2}</c>).
/// </summary>
public static class LogMessageTemplate
{
	public sealed record Hole(string Expression, int? Alignment, string? Format);

	/// <summary>
	/// Splits <c>expression[,alignment][:format]</c> at the top level: a comma or colon inside parentheses, brackets or a
	/// literal belongs to the expression, and so does the colon of a conditional (<c>a ? b : c</c>).
	/// </summary>
	public static Hole ParseHole(string hole)
	{
		int depth = 0, pendingConditionals = 0, comma = -1, colon = -1;
		char quote = '\0';
		for (var i = 0; i < hole.Length && colon < 0; i++)
		{
			var c = hole[i];
			if (quote is not '\0')
			{
				if (c is '\\') i++;
				else if (c == quote) quote = '\0';
				continue;
			}
			switch (c)
			{
				case '"' or '\'': quote = c; break;
				case '(' or '[': depth++; break;
				case ')' or ']': depth--; break;
				case '?' when depth is 0:
					// '?.' and '??' are not conditionals
					if (i + 1 < hole.Length && hole[i + 1] is '.' or '?') i++;
					else pendingConditionals++;
					break;
				case ':' when depth is 0:
					if (pendingConditionals > 0) pendingConditionals--;
					else colon = i;
					break;
				case ',' when depth is 0 && comma < 0 && pendingConditionals is 0:
					comma = i;
					break;
			}
		}

		var expressionEnd = comma >= 0 ? comma : colon >= 0 ? colon : hole.Length;
		int? alignment = null;
		if (comma >= 0)
		{
			var alignmentText = hole[(comma + 1)..(colon >= 0 ? colon : hole.Length)].Trim();
			if (int.TryParse(alignmentText, out var parsed)) alignment = parsed;
			else return new Hole(hole.Trim(), null, null); // not an alignment after all: keep the hole as one expression
		}
		var format = colon >= 0 ? hole[(colon + 1)..] : null;
		return new Hole(hole[..expressionEnd].Trim(), alignment, string.IsNullOrEmpty(format) ? null : format);
	}

	/// <summary>Applies an interpolation alignment: positive pads on the left, negative on the right.</summary>
	public static string Align(string value, int? alignment) => alignment switch
	{
		> 0 => value.PadLeft(alignment.Value),
		< 0 => value.PadRight(-alignment.Value),
		_ => value
	};

	/// <summary>The C# literal for <paramref name="value"/>, to pass a format to <c>ToString(string)</c>.</summary>
	public static string StringLiteral(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
