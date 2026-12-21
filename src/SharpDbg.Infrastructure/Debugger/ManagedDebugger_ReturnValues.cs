using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;
using SharpDbg.Infrastructure.Debugger.Models.Response;
using SharpDbg.Infrastructure.Debugger.PresentationHintModels;
using SharpDbg.Infrastructure.Debugger.Stepping;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	/// <summary>What a call the step ran returned</summary>
	/// <param name="Value">The object, or the box a struct was copied to. Null for a primitive, whose bytes are kept instead: they need no
	/// code to run in the debuggee while it steps</param>
	/// <param name="Text">The type and the value, for a value that could not be kept</param>
	private sealed record ReturnValue(string Label, ICorDebugHandleValue? Value, (ICorDebugClass Class, byte[] Bytes)? Primitive, (string Type, string Value) Text)
	{
		public bool IsNull { get; init; }
	}

	/// <summary>
	/// The breakpoints a step over or into has where each call of its statement has just returned: only there can the runtime tell what a
	/// call returned
	/// </summary>
	private sealed record ReturnValueWatch(int ThreadId, StepType StepType, (CORDB_ADDRESS Start, CORDB_ADDRESS End) Frame, List<(ICorDebugFunctionBreakpoint Breakpoint, int CallOffset, string Label)> Calls);

	private const int MaxReturnValues = 50;
	private const string ReturnValueAlias = "$ReturnValue";

	private ReturnValueWatch? _returnValueWatch;
	private readonly List<ReturnValue> _returnValues = [];
	private int? _returnValuesThreadId;

	// The step matters more than the values
	private void TryWatchReturnValues(ICorDebugThread thread, StepType stepType)
	{
		try
		{
			WatchReturnValues(thread, stepType);
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Unable to watch what the calls return: {ex.Message}");
		}
	}

	private void WatchReturnValues(ICorDebugThread thread, StepType stepType)
	{
		EndReturnValueWatch();
		if (thread.ActiveFrame is not ICorDebugILFrame frame || _modules.TryGetValue(frame.Function.Module.BaseAddress, out var module) is false) return;
		var methodToken = (int)frame.Function.Token;
		if (module.MetadataReader.GetStartAndEndSequencePointIlOffsetsForIlOffset(methodToken, frame.IP.pnOffset) is not var (statementStart, statementEnd)) return;
		if (statementEnd == statementStart) statementEnd = frame.Function.ILCode.Size;
		if (frame.Function.TryGetNativeCode(out var code) is not Cor.S_OK || code is null) return;

		var calls = new List<(ICorDebugFunctionBreakpoint, int, string)>();
		foreach (var call in module.MetadataReader.GetCallSites(methodToken, GetNextCallOffset(frame), statementEnd))
		{
			if (call.IsCompilerSupport) continue;
			// Fails for a call that returns nothing. An inlined or duplicated call has none or several offsets
			if (code.TryGetReturnValueLiveOffset((uint)call.Offset, 0, out var count, null!) < 0 || count is 0) continue;
			var liveOffsets = new uint[count];
			if (code.TryGetReturnValueLiveOffset((uint)call.Offset, count, out _, liveOffsets) < 0) continue;
			foreach (var liveOffset in liveOffsets)
			{
				if (code.TryCreateBreakpoint(liveOffset, out var breakpoint) is not Cor.S_OK || breakpoint is null) continue;
				if (breakpoint.TryActivate(true) is Cor.S_OK) calls.Add((breakpoint, call.Offset, call.Label));
			}
		}
		if (calls.Count is not 0) _returnValueWatch = new ReturnValueWatch(thread.Id, stepType, frame.StackRange, calls);
	}

	private void EndReturnValueWatch()
	{
		if (_returnValueWatch is not { } watch) return;
		_returnValueWatch = null;
		foreach (var (breakpoint, _, _) in watch.Calls) breakpoint.TryActivate(false);
	}

	/// <returns>Whether the breakpoint is one of the watch's, so the debuggee is to go on</returns>
	private async Task<bool> TryHandleReturnValueBreakpoint(ICorDebugThread thread, ICorDebugBreakpoint breakpoint)
	{
		if (_returnValueWatch is not { } watch) return false;
		var index = watch.Calls.FindIndex(call => call.Breakpoint == breakpoint);
		if (index < 0) return false;
		// Another thread, or another activation of the method, shares its code
		if (thread.Id == watch.ThreadId && thread.ActiveFrame is ICorDebugILFrame frame && frame.StackRange == watch.Frame)
		{
			// Once: the thread would hit it again after an evaluation
			breakpoint.TryActivate(false);
			// A step that has just finished has its StepComplete queued, which an evaluation would deliver in the middle of itself, and one
			// that is over must not be started again
			var canEvaluate = _step is not StepState.Idle && _step.CorStepper is not { IsActive: false };
			if (await AddReturnValue(thread, watch.Calls[index].CallOffset, watch.Calls[index].Label, canEvaluate))
			{
				// The runtime loses a step whose own frame evaluates: go on with it from here
				EndStep();
				await StartStepThroughRestOfStatement(thread, watch.StepType);
			}
		}
		return true;
	}

	/// <summary>A step that left a method: the caller stands where its call has just returned</summary>
	private async Task AddReturnValueOfLeftMethod(ICorDebugThread thread)
	{
		if (TryFindCallJustReturned(thread) is not var (callOffset, label)) return;
		// The step went through a method on its way: the call's own breakpoint reports it
		if (_returnValueWatch is { } watch && watch.ThreadId == thread.Id && watch.Frame == thread.ActiveFrame.StackRange && watch.Calls.Exists(watched => watched.CallOffset == callOffset)) return;
		await AddReturnValue(thread, callOffset, label, canEvaluate: true);
	}

	private (int CallOffset, string Label)? TryFindCallJustReturned(ICorDebugThread thread)
	{
		try
		{
			return FindCallJustReturned(thread);
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Unable to find the call that returned: {ex.Message}");
			return null;
		}
	}

	private (int CallOffset, string Label)? FindCallJustReturned(ICorDebugThread thread)
	{
		if (thread.ActiveFrame is not ICorDebugILFrame frame || _modules.TryGetValue(frame.Function.Module.BaseAddress, out var module) is false) return null;
		if (GetMappedILRange(frame, isCaller: true) is not var (start, end, _)) return null;
		// The part ends with the call
		if (module.MetadataReader.GetCallSites((int)frame.Function.Token, start, end) is not [.., { IsCompilerSupport: false } call]) return null;
		return (call.Offset, call.Label);
	}

	/// <returns>Whether code ran in the debuggee</returns>
	private async Task<bool> AddReturnValue(ICorDebugThread thread, int callOffset, string label, bool canEvaluate)
	{
		if (_returnValues.Count >= MaxReturnValues) return false;
		var evaluated = false;
		try
		{
			if (ReadReturnValue(thread, callOffset) is not { } value) return false;
			_returnValuesThreadId = thread.Id;
			switch (value)
			{
				case ICorDebugReferenceValue { Type: not (CorElementType.BYREF or CorElementType.PTR) } reference:
					var rooted = InStrongHandleIfReference(reference);
					var isNull = reference.IsNull;
					_returnValues.Add(new ReturnValue(label, rooted as ICorDebugHandleValue, null, (isNull ? "object" : "", "null")) { IsNull = isNull });
					return false;
				case ICorDebugGenericValue primitive when IsPrimitiveElementType(value.Type):
					var formatted = GetValueForCorDebugValue(value, true);
					(ICorDebugClass, byte[])? kept = CorElementToValueClassMap.TryGetValue(value.Type, out var primitiveClass) ? (primitiveClass, primitive.GetValueAsBytes()) : null;
					_returnValues.Add(new ReturnValue(label, null, kept, (formatted.FriendlyTypeName, formatted.Value)));
					return false;
				case ICorDebugObjectValue:
					var typeName = GetCorDebugTypeFriendlyName(value.ExactType);
					evaluated = canEvaluate && HasQueuedCallbacks() is false && IsByRefLike(value.ExactType) is false;
					var box = evaluated ? await BoxReturnValue(thread, value.ExactType, callOffset) : null;
					_returnValues.Add(new ReturnValue(label, box, null, (typeName, $"{{{typeName}}}")));
					break;
				default:
					_logger?.Invoke($"Cannot show what {label} returned: {value.Type}");
					return false;
			}
		}
		catch (Exception ex)
		{
			// The step matters more than the value
			_logger?.Invoke($"Unable to read what {label} returned: {ex.Message}");
		}
		return evaluated;
	}

	/// <summary>A ref struct, e.g. a Span, which must not be put on the heap: it can hold a reference the garbage collector does not follow there</summary>
	private static bool IsByRefLike(ICorDebugType type)
	{
		var valueClass = type.Class;
		return valueClass.Module.GetMetaDataInterface<IMetaDataImport>().TryGetCustomAttributeByName(valueClass.Token, "System.Runtime.CompilerServices.IsByRefLikeAttribute", out _, out _) is Cor.S_OK;
	}

	private ICorDebugValue? ReadReturnValue(ICorDebugThread thread, int callOffset)
	{
		if (thread.ActiveFrame is not ICorDebugILFrame frame) return null;
		var result = frame.TryGetReturnValueForILOffset((uint)callOffset, out var value);
		if (result is Cor.S_OK) return value;
		_logger?.Invoke($"The runtime does not tell what the call at IL offset {callOffset} returned: 0x{result:X8}");
		return null;
	}

	/// <summary>
	/// A struct is in registers or on the stack, where it is overwritten once the debuggee runs: copy it to the heap. The value is read after
	/// the allocation, which may have moved what it refers to
	/// </summary>
	private async Task<ICorDebugHandleValue?> BoxReturnValue(ICorDebugThread thread, ICorDebugType type, int callOffset)
	{
		var typeArguments = type.TypeParameters;
		var box = await thread.CreateEval().NewParameterizedObjectNoConstructorAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, type.Class, typeArguments.Length, typeArguments.Length is 0 ? null : typeArguments, throwOnException: true);
		if (box is not ICorDebugHandleValue handle) return null;
		if (ReadReturnValue(thread, callOffset) is ICorDebugGenericValue source && handle.UnwrapDebugValue() is ICorDebugGenericValue destination)
		{
			SetBytes(destination, source.GetValueAsBytes());
			return handle;
		}
		handle.TryDispose();
		return null;
	}

	private static unsafe void SetBytes(ICorDebugGenericValue destination, byte[] bytes)
	{
		fixed (byte* pointer = bytes) destination.SetValue((nint)pointer);
	}

	private void ClearReturnValues()
	{
		// Kept apart from the variable manager's handles, which are disposed of whenever the debuggee goes on, also in the middle of a step
		foreach (var returnValue in _returnValues) returnValue.Value?.TryDispose();
		_returnValues.Clear();
		_returnValuesThreadId = null;
	}

	private async Task AddReturnValues(List<VariableInfo> result, ThreadId threadId, FrameStackDepth stackDepth)
	{
		foreach (var (index, returnValue) in _returnValues.Index().ToList())
		{
			var evaluateName = $"{ReturnValueAlias}{index + 1}";
			var name = $"{returnValue.Label} returned";
			if (GetReturnValueForStop(returnValue) is not { } value)
			{
				result.Add(new VariableInfo { Name = name, EvaluateName = evaluateName, Value = returnValue.Text.Value, Type = returnValue.Text.Type, PresentationHint = null, VariablesReference = 0 });
				continue;
			}
			await WithFailureHandling(result, name, async () =>
			{
				var (friendlyTypeName, text, debuggerProxyTypeName, resultIsError) = await GetValueForCorDebugValueAsync(value, threadId, stackDepth, true);
				result.Add(new VariableInfo
				{
					Name = name,
					EvaluateName = evaluateName,
					Value = text,
					Type = friendlyTypeName,
					PresentationHint = resultIsError ? new VariablePresentationHint { Attributes = AttributesValue.FailedEvaluation } : null,
					VariablesReference = GetVariablesReference(value, friendlyTypeName, threadId, stackDepth, debuggerProxyTypeName)
				});
			});
		}
	}

	/// <summary>$ReturnValue is what the last call returned, and $ReturnValue1 what the first one did, as in Visual Studio</summary>
	private async Task<ICorDebugValue?> ResolveReturnValueAlias(string name, ICorDebugThread thread)
	{
		if (thread.Id != _returnValuesThreadId || _returnValues.Count is 0) return null;
		var index = name.Length == ReturnValueAlias.Length ? _returnValues.Count - 1 : int.Parse(name.AsSpan(ReturnValueAlias.Length), System.Globalization.CultureInfo.InvariantCulture) - 1;
		if (index < 0 || index >= _returnValues.Count) return null;
		var returnValue = _returnValues[index];
		if (returnValue.IsNull) return thread.CreateEval().CreateValue(CorElementType.CLASS, null);
		if (returnValue.Value is not null || returnValue.Primitive is not var (primitiveClass, bytes)) return GetReturnValueForStop(returnValue);
		var box = await thread.CreateEval().NewParameterizedObjectNoConstructorAsync(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, primitiveClass, 0, null, throwOnException: true);
		if (box is not ICorDebugHandleValue handle) return null;
		if (handle.UnwrapDebugValue() is ICorDebugGenericValue destination) SetBytes(destination, bytes);
		_returnValues[index] = returnValue = returnValue with { Value = handle };
		return GetReturnValueForStop(returnValue);
	}

	private ICorDebugValue? GetReturnValueForStop(ReturnValue returnValue) => returnValue.Value is { } value ? GetHandleForStop(value) : null;
}
