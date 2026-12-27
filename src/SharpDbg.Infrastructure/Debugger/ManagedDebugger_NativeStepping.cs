using System.Buffers.Binary;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.MixedMode;
using SharpDbg.Infrastructure.Debugger.Stepping;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Steps in C++ code. The processor runs the line instruction by instruction, and a call in it at full speed, up to a breakpoint
/// where it returns. Where the code returns to managed code the step goes on as one of the runtime's
/// </summary>
public partial class ManagedDebugger
{
	private sealed class NativeStep(int threadId, StepType type)
	{
		public int ThreadId => threadId;
		public StepType Type => type;
		public bool IsOneInstruction { get; init; }

		/// <summary>The line that is left: its code, and its function to tell it from the same line of another one</summary>
		public ulong Start { get; set; }
		public ulong End { get; set; }
		public (ulong Function, string? Path, int Line) Line { get; set; }

		/// <summary>The address to run to; 0 while it goes instruction by instruction</summary>
		public ulong RunTo { get; set; }
		/// <summary>An activation further down the stack has a lower one, e.g. of a recursive function</summary>
		public ulong RunToStack { get; set; }
		public bool EndsThere { get; set; }

		public bool IsTrapped { get; set; }
		public ulong LastRip { get; set; }
		public ulong LastRsp { get; set; }
	}

	private NativeStep? _nativeStep;

	/// <summary>Where a step from managed code stops if the statement calls native code</summary>
	/// <param name="Pending">Functions of libraries that may only be loaded by the call</param>
	private sealed record NativeCallees(int ThreadId, HashSet<ulong> Entries, IReadOnlyList<ModuleMetadataReader.NativeCallee> Pending);
	private NativeCallees? _nativeCallees;

	/// <returns>False when the thread is not in native code with lines, so that the step is a managed one</returns>
	private bool TryStartNativeStep(int threadId, StepType type, bool singleThread, bool byInstruction)
	{
		if (_native is not { } native) return false;
		var thread = TryGetThread(threadId);
		var frames = thread is null ? native.GetContext(threadId) is { } context ? native.Walk(context, isTop: true).ToList() : []
			: EnumerateMixedStack(thread).TakeWhile(entry => entry.Native is not null).Select(entry => entry.Native!).ToList();
		// The code that the compiler adds to a function has no line: a step from there goes to the next one that has
		var index = frames.FindIndex(frame => frame.Line is { IsHidden: false } || (frame.IsTop && frame.Procedure is { HasLines: true }));
		if (index < 0) return thread is null ? throw new InvalidOperationException("The thread is not in code with source lines") : false;
		if (_step is not StepState.Idle || _nativeStep is not null) throw new InvalidOperationException("A step operation is already in progress");

		_singleThreadStep = singleThread;
		_steppingInto = null;
		var frame = frames[index];
		if (type is StepType.StepOut)
		{
			if (frames.Skip(index + 1).FirstOrDefault(caller => caller.Line is { IsHidden: false }) is { } caller)
				_nativeStep = new NativeStep(threadId, type) { RunTo = caller.Context.Rip, RunToStack = caller.Context.Rsp, EndsThere = true };
			else if (thread is not null) StepOutToManagedCaller(thread);
		}
		else
		{
			_nativeStep = new NativeStep(threadId, type) { IsOneInstruction = byInstruction && frame.IsTop };
			SetNativeLine(_nativeStep, frame.Module, (uint)((frame.IsTop ? frame.Context.Rip : frame.Context.Rip - 1) - frame.Module.Base));
			if (frame.IsTop is false) RunNativeStepTo(_nativeStep, frame.Context.Rip, frame.Context.Rsp);
			else if (_nativeStep.IsOneInstruction is false) PrepareNativeInstruction(native, _nativeStep, frame.Context);
		}
		UpdateNativeBreakpoints();
		ContinueFromStop(threadId, singleThread);
		return true;
	}

	private void EndNativeStep()
	{
		if (_nativeStep is null && _nativeCallees is null) return;
		_nativeStep = null;
		_nativeCallees = null;
		_native?.SetPending(callees: []);
		UpdateNativeBreakpoints();
	}

	/// <returns>Whether there is code of a line at the address</returns>
	private static bool SetNativeLine(NativeStep step, NativeModule module, uint offset)
	{
		if (module.FindProcedure(module.Base + offset) is not { } procedure || procedure.LineAt(offset) is not var (line, start, end)) return false;
		(step.Start, step.End) = (module.Base + start, module.Base + end);
		if (line.IsHidden is false) step.Line = (module.Base + procedure.Start, line.Path, line.Line);
		return true;
	}

	private static void RunNativeStepTo(NativeStep step, ulong address, ulong stack, bool endsThere = false) =>
		(step.RunTo, step.RunToStack, step.EndsThere, step.IsTrapped) = (address, stack, endsThere, false);

	/// <summary>The thread has run one instruction</summary>
	/// <returns>Whether the step's stop was reported</returns>
	private bool OnNativeInstruction(NativeSession native, NativeStep step, NativeContext context)
	{
		step.IsTrapped = false;
		if (step.IsOneInstruction) return FinishNativeStep(native, step);
		// A call has put the address behind it on the stack
		const int maxInstructionSize = 15;
		if (context.Rsp == step.LastRsp - 8 && ReadAddress(native, context.Rsp) is { } returnAddress && returnAddress > step.LastRip && returnAddress <= step.LastRip + maxInstructionSize
			&& context.Rip != returnAddress)
		{
			if (step.Type is StepType.StepIn && FindEntryWithSource(native, context.Rip) is { } entry) RunNativeStepTo(step, entry, 0, endsThere: true);
			else RunNativeStepTo(step, returnAddress, step.LastRsp);
			UpdateNativeBreakpoints();
			return false;
		}
		return GoOnWithNativeStep(native, step, context);
	}

	private bool OnNativeTargetReached(NativeSession native, NativeStep step, NativeContext context)
	{
		var endsThere = step.EndsThere;
		RunNativeStepTo(step, 0, 0);
		UpdateNativeBreakpoints();
		return endsThere ? FinishNativeStep(native, step) : GoOnWithNativeStep(native, step, context);
	}

	private bool GoOnWithNativeStep(NativeSession native, NativeStep step, NativeContext context)
	{
		if (context.Rip < step.Start || context.Rip >= step.End)
		{
			var module = native.FindModule(context.Rip);
			if (module?.FindProcedure(context.Rip) is not { HasLines: true } procedure)
			{
				LeaveNativeFunction(native, step, context);
				return false;
			}
			var previous = step.Line;
			if (SetNativeLine(step, module, (uint)(context.Rip - module.Base)) is false || step.Line != previous)
			{
				// It got into another function by a jump: its variables have no places yet
				if (context.Rip < module.GetEntry(procedure) && previous.Function != step.Line.Function)
				{
					RunNativeStepTo(step, module.GetEntry(procedure), 0, endsThere: true);
					UpdateNativeBreakpoints();
					return false;
				}
				return FinishNativeStep(native, step);
			}
		}
		PrepareNativeInstruction(native, step, context);
		return false;
	}

	/// <summary>Lets the next instruction run alone, except where that is not possible or takes too long</summary>
	private void PrepareNativeInstruction(NativeSession native, NativeStep step, NativeContext context)
	{
		(step.LastRip, step.LastRsp) = (context.Rip, context.Rsp);
		Span<byte> code = stackalloc byte[4];
		if (native.TryReadMemory(context.Rip, code) is false) return;
		if (code is [0xc3 or 0xc2, ..] or [0xf3, 0xc3, ..])
		{
			// The runtime's code is not for single steps: the step becomes one of the runtime's before the function returns
			if (ReadAddress(native, context.Rsp) is { } returnAddress && native.FindModule(returnAddress) is null or { IsManagedOnly: true }) LeaveNativeFunction(native, step, context);
			return;
		}
		// A repeated instruction would stop after each repetition
		if (code[0] is not (0xf2 or 0xf3)) return;
		var size = code[1] is >= 0x40 and <= 0x4f or 0x66 ? 3 : 2;
		if (code[size - 1] is not (0xa4 or 0xa5 or 0xaa or 0xab)) return;
		RunNativeStepTo(step, context.Rip + (ulong)size, context.Rsp);
		UpdateNativeBreakpoints();
	}

	/// <summary>Runs to the next caller that has lines, native or managed. Without one the program just goes on</summary>
	private void LeaveNativeFunction(NativeSession native, NativeStep step, NativeContext context)
	{
		if (native.Walk(context, isTop: true).Skip(1).FirstOrDefault(frame => frame.Line is { IsHidden: false }) is { } caller)
		{
			RunNativeStepTo(step, caller.Context.Rip, caller.Context.Rsp);
			UpdateNativeBreakpoints();
			return;
		}
		EndNativeStep();
		if (TryGetThread(step.ThreadId) is { } thread) StepOutToManagedCaller(thread);
	}

	private bool FinishNativeStep(NativeSession native, NativeStep step)
	{
		EndStep();
		ReportNativeStop(native, step.ThreadId, "step");
		return true;
	}

	/// <summary>Starts a step of the runtime that ends in the managed method that called the native code</summary>
	private void StepOutToManagedCaller(ICorDebugThread thread)
	{
		if (EnumerateFramesForThread(thread).OfType<ICorDebugILFrame>().FirstOrDefault() is not { } frame) return;
		var stepper = frame.CreateStepper();
		stepper.SetInterceptMask(CorDebugIntercept.INTERCEPT_ALL & ~(CorDebugIntercept.INTERCEPT_SECURITY | CorDebugIntercept.INTERCEPT_CLASS_INIT));
		stepper.SetUnmappedStopMask(CorDebugUnmappedStop.STOP_NONE);
		if (_justMyCode) stepper.SetJMC(true);
		// The declaration of the native function has a frame, but no IL. In optimized code the caller has taken it in
		if (frame.Function.TryGetILCode(out var code) >= 0 && code is not null && _modules.TryGetValue(frame.Function.Module.BaseAddress, out var module)
			&& module.MetadataReader.GetStartAndEndSequencePointIlOffsetsForIlOffset(frame.Function.Token, frame.IP.pnOffset) is var (start, end))
		{
			stepper.StepRange(false, [new COR_DEBUG_STEP_RANGE { startOffset = checked((uint)start), endOffset = checked((uint)(end == start ? code.Size : end)) }], 1);
		}
		else stepper.StepOut();
		StartStep(new StepState.Simple(stepper));
	}

	/// <summary>The runtime steps over calls of native code: breakpoints at the functions that the statement calls stop in them</summary>
	private void StopAtNativeCallees(ICorDebugThread thread)
	{
		if (_native is not { } native || thread.ActiveFrame is not ICorDebugILFrame frame || _modules.TryGetValue(frame.Function.Module.BaseAddress, out var module) is false) return;
		var token = (int)frame.Function.Token;
		if (module.MetadataReader.GetStartAndEndSequencePointIlOffsetsForIlOffset(token, frame.IP.pnOffset) is not var (start, end)) return;
		if (end == start) end = frame.Function.ILCode.Size;
		var callees = module.MetadataReader.GetNativeCallees(token, GetNextCallOffset(frame), end);
		if (callees.Count is 0) return;
		var entries = new HashSet<ulong>();
		foreach (var callee in callees)
		{
			if (callee.Address is not 0)
			{
				if (FindEntryWithSource(native, module.BaseAddress.Value + callee.Address) is { } entry) entries.Add(entry);
				continue;
			}
			foreach (var library in native.Modules)
				if (NativeSession.FindCallee(library, callee) is { } entry) entries.Add(entry);
		}
		var pending = callees.Where(callee => callee.Library is not null).ToList();
		_nativeCallees = new NativeCallees(thread.Id, entries, pending);
		native.SetPending(callees: pending);
		UpdateNativeBreakpoints();
	}

	/// <summary>Where a step into the function stops. Null without source, and for the C++ library, which is not what the user looks for</summary>
	private static ulong? FindEntryWithSource(NativeSession native, ulong address)
	{
		// The linker puts jumps before functions, to replace them or because they are in another library
		Span<byte> code = stackalloc byte[6];
		for (var i = 0; i < 8 && native.TryReadMemory(address, code); i++)
		{
			if (code[0] is 0xe9) address = address + 5 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[1..]);
			else if (code is [0xff, 0x25, ..] && ReadAddress(native, address + 6 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[2..])) is { } target) address = target;
			else break;
		}
		if (native.FindModule(address) is not { } module || module.FindProcedure(address) is not { } procedure || procedure.Name.StartsWith("std::", StringComparison.Ordinal)) return null;
		var line = procedure.Lines.Find(line => line.IsHidden is false);
		return line.Path is not null && File.Exists(line.Path) ? module.GetEntry(procedure) : null;
	}

	private static ulong? ReadAddress(NativeSession native, ulong address)
	{
		Span<byte> data = stackalloc byte[8];
		return native.TryReadMemory(address, data) ? BinaryPrimitives.ReadUInt64LittleEndian(data) : null;
	}
}
