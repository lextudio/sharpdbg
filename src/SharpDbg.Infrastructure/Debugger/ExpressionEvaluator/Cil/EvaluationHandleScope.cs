using System.Runtime.InteropServices;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger.ExpressionEvaluator.Cil;

// 🤖
internal sealed class EvaluationHandleScope : IDisposable
{
	private readonly HashSet<ICorDebugHandleValue> _handles = new(ReferenceEqualityComparer.Instance);

	public T? Track<T>(T? value) where T : ICorDebugValue
	{
		if (value is ICorDebugHandleValue handle) _handles.Add(handle);
		return value;
	}

	public CilValue Root(CilValue value)
	{
		if (value.CorValue is ICorDebugHandleValue) return value;
		if (value.CorValue is not ICorDebugReferenceValue { IsNull: false, Type: not CorElementType.BYREF } reference) return value;

		return CreateOwnedHandle(reference) is { } handle ? CilValue.FromCorValue(handle) : value;
	}

	/// <summary>Null for an object of a dump, which cannot have a handle and, as nothing moves it, does not need one.</summary>
	public ICorDebugHandleValue? CreateOwnedHandle(ICorDebugReferenceValue reference)
	{
		var heap = reference.Dereference() as ICorDebugHeapValue2
			?? throw new InvalidOperationException("The referenced debuggee value cannot be rooted");
		var result = heap.TryCreateHandle(CorDebugHandleType.HANDLE_STRONG, out var handle);
		if (result is unchecked((int)0x80004001)) return null; // E_NOTIMPL
		Marshal.ThrowExceptionForHR(result);
		_handles.Add(handle);
		return handle;
	}

	/// <summary>
	/// Removes from _handles and returns <paramref name="value"/> when it is a handle owned by this scope.
	/// This means the handle will not be disposed when this scope is disposed, and the caller is responsible for disposing it.
	/// </summary>
	public ICorDebugHandleValue? DetachIfOwned(ICorDebugValue value)
	{
		if (value is not ICorDebugHandleValue handle) return null;
		return _handles.Remove(handle) ? handle : null;
	}

	public void Dispose()
	{
		foreach (var handle in _handles)
		{
			handle.TryDispose();
		}
		_handles.Clear();
	}
}
