using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;

/// <summary>
/// Expressions in F# code are compiled as C#, where three operators of F# mean something else: '=' compares in F# but assigns
/// in C#, '&lt;&gt;' is no operator, and '&lt;-' assigns in F# but is a comparison with a negative number in C#.
/// </summary>
internal static class FSharpOperators
{
	public static string ToCSharp(string expression)
	{
		var result = new StringBuilder();
		var copied = 0;
		// Inside of braces an '=' gives a property its value, as in the object initializers of C# and the records of F#
		var braces = 0;
		var previous = default(SyntaxToken);
		foreach (var token in SyntaxFactory.ParseTokens(expression))
		{
			var follows = previous.IsKind(SyntaxKind.LessThanToken) && previous.Span.End == token.SpanStart;
			if (token.IsKind(SyntaxKind.OpenBraceToken)) braces++;
			else if (token.IsKind(SyntaxKind.CloseBraceToken)) braces--;
			else if (token.IsKind(SyntaxKind.EqualsToken) && braces is 0) Replace(token.SpanStart, token.Span.End, "==");
			else if (token.IsKind(SyntaxKind.GreaterThanToken) && follows) Replace(previous.SpanStart, token.Span.End, "!=");
			else if (token.IsKind(SyntaxKind.MinusToken) && follows) Replace(previous.SpanStart, token.Span.End, "=");
			previous = token;
		}
		return result.Append(expression, copied, expression.Length - copied).ToString();

		void Replace(int start, int end, string text)
		{
			result.Append(expression, copied, start - copied).Append(text);
			copied = end;
		}
	}
}
