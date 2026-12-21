using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;

public class CompiledExpressionEvaluationContext(ICorDebugThread thread, ThreadId threadId, FrameStackDepth stackDepth, ICorDebugValue? rootValue = null)
{
	public ICorDebugThread Thread { get; set; } = thread;
	public FrameStackDepth StackDepth { get; set; } = stackDepth;
	public ThreadId ThreadId { get; set; } = threadId;
	/// Used as the root value for identifier resolution, if provided. Primarily for evaluating DebuggerDisplay expressions, which only have access to the current object.
	public ICorDebugValue? RootValue { get; set; } = rootValue;
	public IReadOnlyList<EvaluationAlias> Aliases { get; init; } = [];
	/// What to assign the value of the expression to, in Visual Basic, where an assignment is not an expression
	public string? AssignmentTarget { get; init; }
}

public sealed record EvaluationAlias(string Name, string AssemblyQualifiedTypeName, ICorDebugValue Value);

public class RuntimeAssemblyPrimitiveTypeClasses(Dictionary<CorElementType, ICorDebugClass> corElementToValueClassMap, ICorDebugClass? corVoidClass, ICorDebugClass? corDecimalClass)
{
	public Dictionary<CorElementType, ICorDebugClass> CorElementToValueClassMap { get; } = corElementToValueClassMap;
	public ICorDebugClass? CorVoidClass { get; } = corVoidClass;
	public ICorDebugClass? CorDecimalClass { get; } = corDecimalClass;
}
