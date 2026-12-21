using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace SharpDbg.Infrastructure.Debugger.ExpressionEvaluator.Compiler;

/// <summary>
/// Compiles an expression entered in a Visual Basic module. An adapter supplies it, and one that does not, such as the Android agent,
/// takes every expression as C#.
/// </summary>
public interface IVisualBasicExpressionCompiler
{
	/// <param name="assignmentTarget">What to assign the expression to, or null to get its value: "a = 1" is a comparison as an expression</param>
	ExpressionCompilation Compile(string expression, string? assignmentTarget, ExpressionScope scope);
}

/// <summary>The metadata of a loaded module, in this process.</summary>
public readonly record struct ExpressionModule(Guid Mvid, string Name, Guid GenerationId, IntPtr Metadata, int Size);

/// <summary>A variable that is none of the program's, such as an object ID.</summary>
public readonly record struct ExpressionVariable(string Name, string AssemblyQualifiedTypeName);

/// <summary>What an expression can refer to.</summary>
/// <param name="IntrinsicMethods">The assembly with the methods that stand for what only the debugger knows, such as the current exception</param>
/// <param name="MethodToken">The method the expression is evaluated in, or 0 for one that is evaluated on an object of <paramref name="TypeToken"/></param>
public sealed record ExpressionScope(IReadOnlyList<ExpressionModule> Modules, ImmutableArray<byte> IntrinsicMethods, Guid ModuleMvid, string ModuleName, int TypeToken,
	int MethodToken, int ILOffset, int LocalSignatureToken, MetadataReader? PdbReader, bool HasException, IReadOnlyList<ExpressionVariable> Variables);

/// <summary>The assembly an expression was compiled to, whose method the debugger interprets.</summary>
public sealed record ExpressionCompilation(byte[] Assembly, string TypeName, string MethodName)
{
	/// <summary>Null when the expression was compiled.</summary>
	public string? Error { get; private init; }
	public IReadOnlyList<string> ErrorIds { get; private init; } = [];

	public static ExpressionCompilation Failed(string error, IReadOnlyList<string> errorIds) => new([], "", "") { Error = error, ErrorIds = errorIds };
}
