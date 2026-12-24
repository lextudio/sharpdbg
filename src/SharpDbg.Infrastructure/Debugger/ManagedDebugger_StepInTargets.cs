using System.Runtime.InteropServices;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Stepping;

namespace SharpDbg.Infrastructure.Debugger;

public record StepInTargetInfo(int Id, string Label);

public partial class ManagedDebugger
{
	/// <summary>
	/// The call a step into was asked to stop in, found by where the stepping method is while a callee runs, rather than by the callee,
	/// so an override, a delegate's method, or a second call to the same method are told apart
	/// </summary>
	/// <param name="CallOffset">The offset of the call instruction</param>
	/// <param name="Frame">The stepping method's frame. It moves when the method is resumed after an await</param>
	private sealed record StepInTarget(int ThreadId, CORDB_ADDRESS ModuleBaseAddress, int MethodToken, int StatementStart, int StatementEnd, int CallOffset, (CORDB_ADDRESS Start, CORDB_ADDRESS End) Frame);

	// Only valid until the debuggee next runs
	private readonly Dictionary<int, StepInTarget> _stepInTargets = [];
	private int _nextStepInTargetId = 1;

	/// <summary>The target of the step in progress, until a stop is reported</summary>
	private StepInTarget? _steppingInto;

	/// <summary>
	/// The calls left to make in the statement a frame is stopped at, in IL order: the order they are made, except where a condition skips one. Only the top frame can step, so there
	/// are none for another frame
	/// </summary>
	public IReadOnlyList<StepInTargetInfo> GetStepInTargets(int frameId)
	{
		if (_run is not RunState.Stopped) throw new InvalidOperationException("The debuggee is not stopped");
		if (_frameReferenceManager.GetFrameInfoById(frameId) is not var (threadId, frameStackDepth)) throw new InvalidOperationException($"Unknown frame {frameId}");
		if (frameStackDepth.Value is not 0 || GetThread(threadId).ActiveFrame is not ICorDebugILFrame frame) return [];
		if (_modules.TryGetValue(frame.Function.Module.BaseAddress, out var module) is false) return [];

		var methodToken = (int)frame.Function.Token;
		var currentOffset = frame.IP.pnOffset;
		if (module.MetadataReader.GetStartAndEndSequencePointIlOffsetsForIlOffset(methodToken, currentOffset) is not var (statementStart, statementEnd)) return [];
		if (statementEnd == statementStart) statementEnd = frame.Function.ILCode.Size;

		var result = new List<StepInTargetInfo>();
		foreach (var call in module.MetadataReader.GetCallSites(methodToken, GetNextCallOffset(frame), statementEnd))
		{
			if (CanStepInto(module, call) is false) continue;
			var id = _nextStepInTargetId++;
			_stepInTargets[id] = new StepInTarget(threadId.Value, module.BaseAddress, methodToken, statementStart, statementEnd, call.Offset, frame.StackRange);
			result.Add(new StepInTargetInfo(id, call.Label));
		}
		return result;
	}

	/// <summary>With Just My Code a step does not stop in other modules' code, though a delegate declared there can run the user's</summary>
	private bool CanStepInto(ModuleInfo caller, ModuleMetadataReader.CallSite call) =>
		_justMyCode is false
		|| call.IsDelegateInvoke
		|| (call.AssemblyName is null
			? caller.IsUserCode
			: _modules.Values.Any(module => module.IsUserCode && string.Equals(Path.GetFileNameWithoutExtension(module.ModuleName), call.AssemblyName, StringComparison.OrdinalIgnoreCase)));

	/// <summary>Find the target a client asked to step into, before continuing invalidates it</summary>
	private StepInTarget ResolveStepInTarget(int threadId, int targetId)
	{
		if (_stepInTargets.TryGetValue(targetId, out var target) is false) throw new InvalidOperationException($"Unknown step in target {targetId}. A target is only valid until the debuggee runs.");
		if (target.ThreadId != threadId) throw new InvalidOperationException($"Step in target {targetId} belongs to thread {target.ThreadId}, not thread {threadId}.");
		return target;
	}

	/// <summary>
	/// The part of a method's IL its frame is in, between two of the JIT's mapped offsets. Unlike the frame's own IL offset, which is only
	/// as fine as the statement's start, this tells a statement's calls apart, as the JIT maps the offset after each call
	/// </summary>
	/// <param name="isCaller">Whether the frame is waiting for a call to return, so its IP is after the call</param>
	/// <returns>The part's IL range, and whether the frame is at its first instruction. Null if the code has no such map</returns>
	private static (int Start, int End, bool IsAtStart)? GetMappedILRange(ICorDebugILFrame frame, bool isCaller)
	{
		if (frame is not ICorDebugNativeFrame nativeFrame || nativeFrame.TryGetIP(out var nativeOffset) is not Cor.S_OK) return null;
		// The function's own code can be another than the frame runs, such as that of another tier or instantiation
		var code = GetNativeCode(frame);
		if (code is null && frame.Function.TryGetNativeCode(out code) is not Cor.S_OK || code is null) return null;
		if (code.TryGetILToNativeMapping(0, out var count, null!) < 0 || count is 0) return null;
		var map = new COR_DEBUG_IL_TO_NATIVE_MAP[count];
		Marshal.ThrowExceptionForHR(code.TryGetILToNativeMapping(count, out _, map));

		// The prolog, the epilog and unmapped code have negative offsets
		if (isCaller) nativeOffset--;
		var current = map.Where(entry => entry.nativeStartOffset <= nativeOffset).OrderBy(entry => entry.nativeStartOffset).Cast<COR_DEBUG_IL_TO_NATIVE_MAP?>().LastOrDefault();
		if (current is not { } entry || (int)entry.ilOffset < 0) return null;
		var end = map.Select(each => (int)each.ilOffset).Where(offset => offset > (int)entry.ilOffset).DefaultIfEmpty(int.MaxValue).Min();
		return ((int)entry.ilOffset, end, entry.nativeStartOffset == nativeOffset);
	}

	/// <summary>The IL offset from which the top frame's calls are still to be made. Past a part's start, the call it ends with has returned</summary>
	private static int GetNextCallOffset(ICorDebugILFrame frame) => GetMappedILRange(frame, isCaller: false) is var (start, end, isAtStart)
		? isAtStart ? start : end
		: frame.IP.pnOffset;

	/// <summary>
	/// Keep a step into a chosen call going when a CLR step ended somewhere else: out of a callee that is not the target's, then into the
	/// statement's next call
	/// </summary>
	/// <returns>Whether another step was started. False once the target is reached, or can no longer be, and the step ends as usual</returns>
	private async Task<bool> TryStepOnToTarget(ICorDebugThread thread)
	{
		if (_steppingInto is not { } target) return false;
		var frames = EnumerateFramesForThread(thread).OfType<ICorDebugILFrame>().ToList();
		var depth = frames.FindIndex(frame => frame.StackRange == target.Frame);
		// An async method that has resumed after an await runs in another frame. Any other method has returned, and a frame with the same
		// function is another activation, e.g. of a recursive method
		if (depth < 0 && IsAsyncMethod(target)) depth = frames.FindIndex(frame => frame.TryGetFunction(out var function) is Cor.S_OK && (int)function.Token == target.MethodToken && function.Module.BaseAddress == target.ModuleBaseAddress);
		if (depth < 0)
		{
			_steppingInto = null;
			return false;
		}

		var steppingFrame = frames[depth];
		_steppingInto = target with { Frame = steppingFrame.StackRange };
		if (depth is 0)
		{
			var nextCall = GetNextCallOffset(steppingFrame);
			var isInStatement = nextCall > target.StatementStart && nextCall < target.StatementEnd;
			if (isInStatement && nextCall <= target.CallOffset)
			{
				await StartStepThroughRestOfStatement(thread, StepType.StepIn);
				return true;
			}
			_steppingInto = null;
			if (isInStatement is false) return false;
			// A condition skipped the call: finish the statement, as a step that finds nothing to step into does
			await StartStepThroughRestOfStatement(thread, StepType.StepOver);
			return true;
		}

		if (GetMappedILRange(steppingFrame, isCaller: true) is var (callStart, callEnd, _) && (target.CallOffset < callStart || target.CallOffset >= callEnd))
		{
			_logger?.Invoke($"The step into the call at IL offset {target.CallOffset} entered an earlier or later one, at {callStart}: stepping out of it");
			SetupStepper(thread, StepType.StepOut);
			return true;
		}
		// In the target's call. The target is kept until the stop is reported: a callee with nothing to show steps on, and that must not
		// end in the statement's next call
		return false;
	}

	private bool IsAsyncMethod(StepInTarget target) => _modules.TryGetValue(target.ModuleBaseAddress, out var module)
		&& (module.MetadataReader.IsRuntimeAsync(target.MethodToken) || module.MetadataReader.GetAsyncMethodSteppingInfo(target.MethodToken) is not null);
}
