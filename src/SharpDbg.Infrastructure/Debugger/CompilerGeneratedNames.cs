using Microsoft.CodeAnalysis.CSharp.Symbols;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>What a name the C# or the Visual Basic compiler made up stands for. All of Visual Basic's hold a '$', which no identifier can.</summary>
internal static class CompilerGeneratedNames
{
	private const string HoistedLocal = "$VB$Local_"; // $VB$Local_count
	private const string StateMachineLocal = "$VB$ResumableLocal_"; // $VB$ResumableLocal_count$0
	private const string Closure = "$VB$Closure_";
	private const string ClosureLink = "$VB$NonLocal_"; // $VB$NonLocal_$VB$Closure_2

	/// <param name="userName">For a hoisted variable the name it has in the source, else <paramref name="name"/></param>
	public static GeneratedNameKind GetKind(string name, out string userName)
	{
		userName = name;
		if (name.StartsWith("VB$StateMachine_", StringComparison.Ordinal)) return GeneratedNameKind.StateMachineType;
		if (name.StartsWith("_Closure$__", StringComparison.Ordinal)) return GeneratedNameKind.LambdaDisplayClass;
		if (name is "$VB$Me") return GeneratedNameKind.ThisProxyField;
		if (name.StartsWith(ClosureLink, StringComparison.Ordinal)) return GeneratedNameKind.DisplayClassLocalOrField;
		if (name.StartsWith(HoistedLocal, StringComparison.Ordinal))
		{
			userName = name[HoistedLocal.Length..];
			return GeneratedNameKind.HoistedLocalField;
		}
		if (name.StartsWith(StateMachineLocal, StringComparison.Ordinal))
		{
			var variable = name[StateMachineLocal.Length..];
			if (variable.StartsWith(Closure, StringComparison.Ordinal)) return GeneratedNameKind.DisplayClassLocalOrField;
			userName = variable.LastIndexOf('$') is > 0 and var slot ? variable[..slot] : variable;
			return GeneratedNameKind.HoistedLocalField;
		}
		// $State, $Builder, $A0 and others the user has no name for
		if (name.StartsWith('$')) return GeneratedNameKind.StateMachineStateField;

		if (GeneratedNameParser.TryParseGeneratedName(name, out var kind, out var openBracketOffset, out var closeBracketOffset) is false) return kind;
		// e.g. "<intVar>5__1"
		if (kind is GeneratedNameKind.HoistedLocalField) userName = name[(openBracketOffset + 1)..closeBracketOffset];
		return kind;
	}

	public static GeneratedNameKind GetKind(string name) => GetKind(name, out _);

	public static bool IsLambdaMethod(string name) => name.Contains(">b") || name.StartsWith("_Lambda$__", StringComparison.Ordinal);
}
