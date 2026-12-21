using System.Globalization;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Names ($1, $2...) the user gives to objects, to find them again when no variable in scope refers to them
/// </summary>
public partial class ManagedDebugger
{
	// Weak handles, so an object lives as long as it would without the debugger
	private readonly SortedDictionary<int, ICorDebugHandleValue> _objectIds = [];
	private int _nextObjectId = 1;

	/// <returns>The object's id, which it may already have</returns>
	public int CreateObjectId(int variablesReference)
	{
		var reference = GetObjectReference(variablesReference);
		if (FindObjectId(reference) is { } existing) return existing;
		if (reference.Dereference() is not ICorDebugHeapValue2 heapValue) throw new InvalidOperationException("Only an object can have an object ID, not a value of a value type");
		var id = _nextObjectId++;
		_objectIds.Add(id, heapValue.CreateHandle(CorDebugHandleType.HANDLE_WEAK_TRACK_RESURRECTION));
		return id;
	}

	/// <returns>The id the object had, or null</returns>
	public int? DeleteObjectId(int variablesReference)
	{
		if (FindObjectId(GetObjectReference(variablesReference)) is not { } id) return null;
		_objectIds.Remove(id, out var handle);
		handle!.TryDispose();
		return id;
	}

	private ICorDebugReferenceValue GetObjectReference(int variablesReference)
	{
		if (_variableManager.GetReference(variablesReference) is not { } reference) throw new ArgumentException("Invalid variables reference");
		return reference.ReferenceKind is StoredReferenceKind.StackVariable or StoredReferenceKind.RawView && reference.ObjectValue is ICorDebugReferenceValue { IsNull: false } value
			? value
			: throw new InvalidOperationException("Only an object can have an object ID, not a value of a value type");
	}

	private int? FindObjectId(ICorDebugValue value)
	{
		if (_objectIds.Count is 0 || value is not ICorDebugReferenceValue { Type: not (CorElementType.BYREF or CorElementType.PTR), IsNull: false } reference) return null;
		var address = reference.Value;
		foreach (var (id, handle) in _objectIds)
		{
			// Zero once the object has been collected
			if (handle.TryGetValue(out var objectAddress) is Cor.S_OK && objectAddress == address) return id;
		}
		return null;
	}

	private ICorDebugValue? ResolveObjectId(string name)
	{
		if (int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var id) is false || _objectIds.TryGetValue(id, out var weakHandle) is false) return null;
		if (weakHandle.TryIsNull(out var isNull) is not Cor.S_OK || isNull) return null;
		return GetHandleForStop(weakHandle);
	}

	/// <summary>
	/// Another handle to the object, which the variable manager disposes of with the stop: listing or evaluating a value can put the value
	/// itself in a variables reference, so a handle that is to last longer must not be given out
	/// </summary>
	private ICorDebugValue? GetHandleForStop(ICorDebugHandleValue lasting)
	{
		if (lasting.Dereference() is not ICorDebugHeapValue2 heapValue) return null;
		var handle = heapValue.CreateHandle(CorDebugHandleType.HANDLE_STRONG);
		_variableManager.RetainHandle(handle);
		return handle;
	}

	private void ClearObjectIds()
	{
		foreach (var handle in _objectIds.Values) handle.TryDispose();
		_objectIds.Clear();
		_nextObjectId = 1;
	}
}
