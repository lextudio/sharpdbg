using System.Text.RegularExpressions;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	[GeneratedRegex(@"\$(?:ReturnValue\d{0,3}|\d{1,9})(?!\w)")]
	private static partial Regex AliasReference();

	/// <summary>The debugger's own variables an expression names, which the compiler has to be told about</summary>
	private async Task<IReadOnlyList<EvaluationAlias>> GetAliases(string expression, ICorDebugThread thread)
	{
		if (expression.Contains('$') is false) return [];
		var result = new List<EvaluationAlias>();
		foreach (var name in AliasReference().Matches(expression).Select(match => match.Value).Distinct())
		{
			if ((char.IsAsciiDigit(name[1]) ? ResolveObjectId(name) : await ResolveReturnValueAlias(name, thread)) is { } value) result.Add(CreateAlias(name, value));
		}
		return result;
	}

	// The compiled expression casts a debugger variable to its type, which unboxes a value type
	private EvaluationAlias CreateAlias(string name, ICorDebugValue value) =>
		new(name, value is ICorDebugReferenceValue { IsNull: true } ? typeof(object).AssemblyQualifiedName! : GetAssemblyQualifiedTypeName(value.UnwrapDebugValue().ExactType), value);
}
