namespace System.Runtime.CompilerServices;

// What the compiler looks for to declare closed classes and unions; .NET 11 has them.

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class IsClosedTypeAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
internal sealed class UnionAttribute : Attribute;

internal interface IUnion
{
	object? Value { get; }
}
