using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ModuleMetadataReader
{
	/// <summary>A call in a method's IL</summary>
	/// <param name="Offset">The offset of the call instruction</param>
	/// <param name="Label">The called method as shown to the user, e.g. Type.Method</param>
	/// <param name="AssemblyName">The assembly the called method is declared in, or null for this module</param>
	/// <param name="IsDelegateInvoke">Whether the call may run a delegate, whose method can be declared anywhere</param>
	/// <param name="IsCompilerSupport">Whether the called method is there for the compiler to call, e.g. a task's awaiter or an interpolated string's handler</param>
	public readonly record struct CallSite(int Offset, string Label, string? AssemblyName, bool IsDelegateInvoke, bool IsCompilerSupport);

	/// <summary>
	/// The calls in a range of a method's IL, in IL order. For the C# compiler's output that is the order they run in, except where a
	/// condition skips one
	/// </summary>
	public IReadOnlyList<CallSite> GetCallSites(int methodToken, int startOffset, int endOffset)
	{
		if (Instructions(methodToken) is not { } instructions) return [];
		var result = new List<CallSite>();
		foreach (var instruction in instructions)
		{
			if (instruction.Offset < startOffset || instruction.Offset >= endOffset || IsCall(instruction.OpCode) is false || instruction.Operand is not int token) continue;
			if (DescribeCallSite(MetadataTokens.EntityHandle(token)) is var (label, assemblyName, isDelegateInvoke, isCompilerSupport)) result.Add(new CallSite(instruction.Offset, label, assemblyName, isDelegateInvoke, isCompilerSupport));
		}
		return result;
	}

	/// <summary>A native function that IL calls: at an address of this image (C++/CLI), or by name in a library (DllImport)</summary>
	public readonly record struct NativeCallee(uint Address, string? Library, string Name);

	/// <summary>The native functions called in a range of a method's IL</summary>
	public IReadOnlyList<NativeCallee> GetNativeCallees(int methodToken, int startOffset, int endOffset)
	{
		var result = new List<NativeCallee>();
		foreach (var instruction in Instructions(methodToken) ?? [])
		{
			if (instruction.Offset < startOffset || instruction.Offset >= endOffset || IsCall(instruction.OpCode) is false || instruction.Operand is not int token) continue;
			var handle = MetadataTokens.EntityHandle(token);
			if (handle.Kind is not HandleKind.MethodDefinition) continue;
			var method = _peMetadataReader.GetMethodDefinition((MethodDefinitionHandle)handle);
			var name = _peMetadataReader.GetString(method.Name);
			if ((method.ImplAttributes & MethodImplAttributes.CodeTypeMask) is MethodImplAttributes.Native && method.RelativeVirtualAddress is not 0)
				result.Add(new NativeCallee((uint)method.RelativeVirtualAddress, null, name));
			else if ((method.Attributes & MethodAttributes.PinvokeImpl) is not 0 && method.GetImport() is { Module.IsNil: false } import)
				result.Add(new NativeCallee(0, _peMetadataReader.GetString(_peMetadataReader.GetModuleReference(import.Module).Name), _peMetadataReader.GetString(import.Name)));
		}
		return result;
	}

	/// <summary>
	/// The offset that stands for the call a frame waits for, in the part of its IL the machine code of the call is mapped to. Precompiled
	/// code has few mapped offsets, so such a part can cover several statements
	/// </summary>
	/// <param name="returnOffset">Where the frame continues, as the runtime tells. Within the part this is its start, or its end, after the call</param>
	/// <param name="calleeName">The metadata name of the method that was called, if it is known</param>
	public int FindCall(int methodToken, int startOffset, int endOffset, int returnOffset, string? calleeName)
	{
		// What follows the call can be left out, or be elsewhere, such as in a handler: then the return offset says nothing about the call
		var isBeforeReturn = startOffset < returnOffset && returnOffset <= endOffset;
		// The IL of a method that Edit and Continue replaced is not in the module's file
		var calls = (_updatedMethodDebugInfo.ContainsKey(methodToken) ? [] : Instructions(methodToken) ?? [])
			.Where(instruction => instruction.Offset >= startOffset && instruction.Offset < (isBeforeReturn ? returnOffset : endOffset) && IsCall(instruction.OpCode))
			.Select(call => ((int Offset, bool IsCallee)?)(call.Offset, calleeName is not null && call.OpCode != OpCodes.Calli && call.Operand is int token && IsNamed(calleeName, CalledMethodName(token))))
			.ToList();
		return isBeforeReturn
			? (calls.LastOrDefault(call => call!.Value.IsCallee) ?? calls.LastOrDefault())?.Offset ?? returnOffset - 1
			: calls.FirstOrDefault(call => call!.Value.IsCallee)?.Offset ?? startOffset;
	}

	/// <summary>An explicit implementation is named with its interface, e.g. System.IDisposable.Dispose</summary>
	private static bool IsNamed(string calleeName, string? calledName) => calledName is not null
		&& (calleeName == calledName || calleeName.EndsWith("." + calledName, StringComparison.Ordinal));

	/// <returns>Null for a call the user did not write, e.g. to the constructor of a closure, or one with no name, e.g. calli</returns>
	private (string Label, string? AssemblyName, bool IsDelegateInvoke, bool IsCompilerSupport)? DescribeCallSite(EntityHandle callee)
	{
		if (callee.Kind is HandleKind.MethodSpecification) callee = _peMetadataReader.GetMethodSpecification((MethodSpecificationHandle)callee).Method;
		string methodName;
		EntityHandle declaringType;
		switch (callee.Kind)
		{
			case HandleKind.MethodDefinition:
				var definition = _peMetadataReader.GetMethodDefinition((MethodDefinitionHandle)callee);
				methodName = _peMetadataReader.GetString(definition.Name);
				declaringType = definition.GetDeclaringType();
				break;
			case HandleKind.MemberReference:
				var reference = _peMetadataReader.GetMemberReference((MemberReferenceHandle)callee);
				methodName = _peMetadataReader.GetString(reference.Name);
				declaringType = reference.Parent;
				break;
			default:
				return null;
		}

		if (DescribeDeclaringType(declaringType) is not var (typeName, assemblyName, @namespace)) return null;
		var isLocalFunction = false;
		if (methodName.StartsWith('<'))
		{
			// <Method>g__Local|0_1 is a local function. Anything else is the compiler's own
			var start = methodName.IndexOf(">g__", StringComparison.Ordinal);
			var end = methodName.LastIndexOf('|');
			if (start < 0 || end < start) return null;
			methodName = methodName[(start + 4)..end];
			isLocalFunction = true;
		}
		else if (typeName.StartsWith('<')) return null;

		var label = methodName switch
		{
			_ when isLocalFunction => methodName,
			".ctor" => $"new {typeName}",
			_ => $"{typeName}.{methodName}"
		};
		return (label, assemblyName, methodName is "Invoke", methodName is "GetAwaiter" || @namespace is "System.Runtime.CompilerServices");
	}

	private (string Name, string? AssemblyName, string Namespace)? DescribeDeclaringType(EntityHandle type)
	{
		switch (type.Kind)
		{
			case HandleKind.TypeDefinition:
				var definition = _peMetadataReader.GetTypeDefinition((TypeDefinitionHandle)type);
				return (WithoutArity(_peMetadataReader.GetString(definition.Name)), null, _peMetadataReader.GetString(definition.Namespace));
			case HandleKind.TypeReference:
				var reference = _peMetadataReader.GetTypeReference((TypeReferenceHandle)type);
				var name = WithoutArity(_peMetadataReader.GetString(reference.Name));
				var scope = reference.ResolutionScope;
				// A nested type's scope is the type it is declared in
				while (scope.Kind is HandleKind.TypeReference)
				{
					reference = _peMetadataReader.GetTypeReference((TypeReferenceHandle)scope);
					scope = reference.ResolutionScope;
				}
				var typeNamespace = _peMetadataReader.GetString(reference.Namespace);
				return (name, scope.Kind is HandleKind.AssemblyReference ? _peMetadataReader.GetString(_peMetadataReader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) : null, typeNamespace);
			case HandleKind.TypeSpecification:
				var blob = _peMetadataReader.GetBlobReader(_peMetadataReader.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
				// A generic type: the kind of its definition, then the definition. Arrays have no method to step into
				if (blob.ReadCompressedInteger() is not (int)SignatureTypeCode.GenericTypeInstance) return null;
				blob.ReadCompressedInteger();
				return DescribeDeclaringType(blob.ReadTypeHandle());
			default:
				return null;
		}
	}

	private static string WithoutArity(string typeName) => typeName.IndexOf('`') is > 0 and var arity ? typeName[..arity] : typeName;
}
