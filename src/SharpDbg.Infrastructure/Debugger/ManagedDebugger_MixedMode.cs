using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Breakpoints;
using SharpDbg.Infrastructure.Debugger.MixedMode;
using SharpDbg.Infrastructure.Debugger.Models.Response;
using SharpDbg.Infrastructure.Debugger.PresentationHintModels;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// The program's C++ code: breakpoints in it, its functions between the managed ones on the stack, and their variables
/// </summary>
public partial class ManagedDebugger
{
	/// <summary>Null unless native code is debugged too</summary>
	private NativeSession? _native;
	// Threads that hit a native breakpoint and are to run the instruction under it when the program goes on
	private readonly Dictionary<int, ulong> _atNativeBreakpoint = [];
	// Threads that run that instruction now. The breakpoint is away until they have
	private readonly Dictionary<int, ulong> _passingNativeBreakpoint = [];
	private NativeExceptionEventArgs? _nativeException;

	/// <param name="Value">Null for the variables of the frame</param>
	/// <param name="Expression">What names the value</param>
	private sealed record NativeReference(NativeFrame Frame, NativeValue? Value, string Expression);
	private readonly Dictionary<int, NativeReference> _nativeReferences = [];

	private NativeSession? TryCreateNativeSession(ICorDebug corDebug, IInProcessProgram? inProcessProgram)
	{
		if (NativeDebugging is false) return null;
		if (OperatingSystem.IsWindows() is false || RuntimeInformation.ProcessArchitecture is not Architecture.X64 || inProcessProgram is not null)
		{
			OnImportantOutput?.Invoke("Native code can only be debugged on Windows x64: only managed code is.\n");
			return null;
		}
		var session = new NativeSession(e => _runtimeEventChannel.Writer.TryWrite(e), message => _logger?.Invoke(message));
		if (corDebug.TrySetUnmanagedHandler(session) is < 0 and var result)
		{
			OnImportantOutput?.Invoke($"Native code cannot be debugged (0x{result:X8}): only managed code is.\n");
			return null;
		}
		// The runtime does not change code while its native code is debugged
		EnableEditAndContinue = false;
		session.SetPending(GetBreakpointLines());
		return _native = session;
	}

	/// <summary>The runtime's interface may be waiting for a native event, and cannot leave the program either</summary>
	private void KillNativeProgram()
	{
		try
		{
			using var process = Process.GetProcessById(CorProcess!.Id);
			process.Kill();
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"The program could not be ended, or had ended: {ex.Message}");
		}
	}

	private List<(string File, int Line)> GetBreakpointLines() => _breakpointManager.GetAllBreakpoints().OfType<SourceBreakpoint>()
		.Where(breakpoint => breakpoint.Binding is not BreakpointBinding.Rejected).Select(breakpoint => (breakpoint.FilePath, breakpoint.RequestedLine)).ToList();

	/// <summary>Sets the native breakpoints that the user's and the step in progress need, and clears the others</summary>
	private void UpdateNativeBreakpoints()
	{
		if (_native is null || CorProcess is null) return;
		_native.SetPending(GetBreakpointLines());
		var addresses = _breakpointManager.GetAllBreakpoints().Select(breakpoint => breakpoint.Binding).OfType<BreakpointBinding.NativeBound>().SelectMany(bound => bound.Addresses);
		if (_nativeStep is { RunTo: not 0 and var runTo }) addresses = addresses.Append(runTo);
		if (_nativeCallees is { } callees) addresses = addresses.Concat(callees.Entries);
		_native.SetBreakpoints(addresses);
	}

	/// <param name="managed">What the line was resolved to in managed code, which is preferred unless native code is nearer to it</param>
	private bool TryBindNativeBreakpoint(SourceBreakpoint breakpoint, ModuleMetadataReader.ResolvedBreakpoint? managed, SourceDocumentMatch managedDocument)
	{
		if (_native is null) return false;
		(NativeModule Module, SourceDocumentMatch Document, int Line, IReadOnlyList<ulong> Addresses)? best = null;
		foreach (var module in _native.Modules)
		{
			if (module.Resolve(breakpoint.FilePath, breakpoint.RequestedLine) is not { } resolved) continue;
			if (best is null || resolved.Document.IsBetterThan(best.Value.Document)) best = (module, resolved.Document, resolved.Line, resolved.Addresses);
		}
		if (best is not { } native) return false;
		if (managed is not null && native.Document.IsBetterThan(managedDocument) is false
			&& (managedDocument.IsBetterThan(native.Document) || native.Line >= managed.StartLine || managed.StartLine <= breakpoint.RequestedLine)) return false;
		breakpoint.Binding = new BreakpointBinding.NativeBound(native.Module.Base, native.Line, [.. native.Addresses]);
		UpdateNativeBreakpoints();
		_logger?.Invoke($"Breakpoint bound at {breakpoint.FilePath}:{breakpoint.RequestedLine} -> native line {native.Line} at {string.Join(", ", native.Addresses.Select(address => $"0x{address:X}"))}");
		return true;
	}

	/// <summary>
	/// Called before every continue: a thread that stands on a breakpoint has to run the instruction under it first, for which the
	/// breakpoint is taken away for one instruction. Another thread that comes by just then misses it
	/// </summary>
	private void PrepareNativeContinue()
	{
		if (_native is not { } native) return;
		_nativeException = null;
		var trapped = new HashSet<int>();
		foreach (var (threadId, address) in _atNativeBreakpoint)
		{
			if (native.IsSet(address) is false && _passingNativeBreakpoint.ContainsValue(address) is false) continue;
			native.Lift(address);
			_passingNativeBreakpoint[threadId] = address;
			trapped.Add(threadId);
		}
		_atNativeBreakpoint.Clear();
		if (_nativeStep is { RunTo: 0, IsTrapped: false } step)
		{
			step.IsTrapped = true;
			trapped.Add(step.ThreadId);
		}
		foreach (var threadId in trapped)
		{
			if (native.GetContext(threadId) is not { } context) continue;
			context.StepsOneInstruction = true;
			native.SetContext(threadId, context);
		}
		native.Restore(_passingNativeBreakpoint.Values);
	}

	private void HandleNativeEvent(NativeDebugEventArgs e)
	{
		switch (e)
		{
			case NativeModuleEventArgs { IsUnloaded: true, Module: var unloaded }:
				foreach (var breakpoint in _breakpointManager.GetAllBreakpoints())
				{
					if (breakpoint.Binding is not BreakpointBinding.NativeBound bound || bound.ModuleBaseAddress != unloaded.Base) continue;
					breakpoint.Binding = new BreakpointBinding.Unbound(NoSymbolsForDocumentMessage);
					OnBreakpointChanged?.Invoke(breakpoint);
				}
				return;
			case NativeModuleEventArgs { Module: var module }:
				if (_nativeCallees is { } callees)
					foreach (var callee in callees.Pending)
						if (NativeSession.FindCallee(module, callee) is { } entry) callees.Entries.Add(entry);
				TryBindUnboundSourceBreakpoints();
				UpdateNativeBreakpoints();
				return;
			case NativeExceptionEventArgs exception when _native is { } native && HandleNativeException(native, exception):
				return;
			default:
				if (CorProcess is not null) Continue();
				return;
		}
	}

	/// <returns>Whether a stop was reported. If not, the program goes on, and an exception that is still there goes to the program</returns>
	private bool HandleNativeException(NativeSession native, NativeExceptionEventArgs e)
	{
		if (e.Code is NativeExceptionEventArgs.SingleStep)
		{
			var isPassing = _passingNativeBreakpoint.Remove(e.ThreadId);
			var isStep = _nativeStep is { RunTo: 0, IsTrapped: true } && _nativeStep.ThreadId == e.ThreadId;
			if (isPassing is false && isStep is false) return false;
			native.Process.TryClearCurrentException((uint)e.ThreadId);
			return isStep && native.GetContext(e.ThreadId) is { } context && OnNativeInstruction(native, _nativeStep!, context);
		}
		if (e.Code is NativeExceptionEventArgs.Breakpoint)
		{
			if (native.FindModule(e.Address) is not { } module) return false;
			var isSet = native.IsSet(e.Address);
			// The debugger's own breakpoint, though it was cleared while this thread was about to report it: the instruction is there again
			if (isSet || IsBreakInstruction(native, e.Address) is false)
			{
				native.Process.TryClearCurrentException((uint)e.ThreadId);
				if (native.GetContext(e.ThreadId) is not { } context) return false;
				context.Rip = e.Address;
				native.SetContext(e.ThreadId, context);
				_atNativeBreakpoint[e.ThreadId] = e.Address;
				return isSet && _run is not RunState.Evaluating && OnNativeBreakpoint(native, e.ThreadId, e.Address, context);
			}
			// __debugbreak() in the user's code. The runtime and Windows have some of their own
			if (module.FindProcedure(e.Address) is not { HasLines: true } || _run is RunState.Evaluating) return false;
			native.Process.TryClearCurrentException((uint)e.ThreadId);
			EndStep();
			ReportNativeStop(native, e.ThreadId, "breakpoint");
			return true;
		}
		// C++ exceptions, and those that .NET makes its own of, are the program's business until nothing handles them
		var isFault = e.Code is 0xC0000005 or 0xC000001D or 0xC0000094 or 0xC0000374 or 0xC0000409 or 0xC00000FD && native.FindModule(e.Address)?.FindProcedure(e.Address) is not null;
		if (_run is RunState.Evaluating || (e.IsFirstChance && isFault is false)) return false;
		EndStep();
		_nativeException = e;
		OnImportantOutput?.Invoke(DescribeNativeException(e).Description + "\n");
		ReportNativeStop(native, e.ThreadId, "exception");
		return true;
	}

	private static bool IsBreakInstruction(NativeSession native, ulong address)
	{
		Span<byte> code = stackalloc byte[1];
		return native.TryReadMemory(address, code) is false || code[0] is 0xcc or 0xcd;
	}

	/// <returns>Whether a stop was reported</returns>
	private bool OnNativeBreakpoint(NativeSession native, int threadId, ulong address, NativeContext context)
	{
		var hits = _breakpointManager.GetAllBreakpoints()
			.Where(breakpoint => breakpoint.Binding is BreakpointBinding.NativeBound bound && bound.Addresses.Contains(address))
			.OrderBy(breakpoint => breakpoint.Id)
			.Where(breakpoint => ProcessNativeBreakpointHit(native, threadId, breakpoint)).ToList();
		if (hits.Count > 0)
		{
			EndStep();
			ReportNativeStop(native, threadId, "breakpoint", hits.Select(breakpoint => breakpoint.Id).ToList());
			return true;
		}
		if (_nativeCallees is { } callees && callees.ThreadId == threadId && callees.Entries.Contains(address))
		{
			EndStep();
			ReportNativeStop(native, threadId, "step");
			return true;
		}
		return _nativeStep is { } step && step.ThreadId == threadId && step.RunTo == address && context.Rsp >= step.RunToStack && OnNativeTargetReached(native, step, context);
	}

	/// <returns>Whether the breakpoint stops</returns>
	private bool ProcessNativeBreakpointHit(NativeSession native, int threadId, BreakpointInfo breakpoint)
	{
		var thread = TryGetThread(threadId);
		if (IsActiveFor(threadId, thread, breakpoint) is false) return false;
		var conditionFailed = breakpoint.Condition is not null;
		if (conditionFailed) ReportBreakpointConditionError(breakpoint, "Conditions are not supported in native code");
		breakpoint.HitCount++;
		if (conditionFailed is false && breakpoint.HitCondition is { } hitCondition && hitCondition.Matches(breakpoint.HitCount) is false) return false;
		if (breakpoint.Key is not null) _hitBreakpointKeys.Add(breakpoint.Key);
		switch (breakpoint.Action)
		{
			case BreakpointAction.Stop:
				return true;
			case BreakpointAction.Log log:
				OnLogpointOutput?.Invoke(FormatNativeLogMessage(native, threadId, thread, breakpoint, log.Message) + "\n");
				return false;
			case BreakpointAction.Snapshot snapshot:
				if (snapshot.Message is not null) OnLogpointOutput?.Invoke(FormatNativeLogMessage(native, threadId, thread, breakpoint, snapshot.Message) + "\n");
				_logger?.Invoke("Snapshots are not supported in native code");
				return false;
			default:
				throw new UnreachableException();
		}
	}

	private string FormatNativeLogMessage(NativeSession native, int threadId, ICorDebugThread? thread, BreakpointInfo breakpoint, string logMessage)
	{
		var frame = GetTopNativeFrame(native, threadId);
		var builder = new StringBuilder();
		foreach (var segment in ParseDebuggerDisplay(logMessage))
		{
			if (segment.Expression is null)
			{
				if (thread is null) builder.Append(logMessage.AsSpan(segment.Literal));
				else AppendWithLogpointTokens(builder, logMessage.AsSpan(segment.Literal), thread, breakpoint);
				continue;
			}
			try
			{
				var reader = new NativeValueReader(native.TryReadMemory);
				builder.Append(reader.Format(EvaluateNative(reader, frame ?? throw new FormatException("There is no function"), segment.Expression)));
			}
			catch (FormatException ex)
			{
				builder.Append($"<Failed to evaluate '{segment.Expression}': '{ex.Message}'>");
			}
		}
		return builder.ToString();
	}

	private void ReportNativeStop(NativeSession native, int threadId, string reason, List<int>? hitBreakpointIds = null)
	{
		var line = GetTopNativeFrame(native, threadId)?.Line;
		ReportStop(threadId, reason, line is { IsHidden: false } visible ? (visible.Path, visible.Line, 1) : null, hitBreakpointIds, isNative: true);
	}

	private static NativeFrame? GetTopNativeFrame(NativeSession native, int threadId) =>
		native.GetContext(threadId) is { } context ? native.Walk(context, isTop: true).FirstOrDefault() : null;

	private ExceptionInfo DescribeNativeException(NativeExceptionEventArgs e)
	{
		var name = e.Code switch
		{
			0xC0000005 => "Access violation",
			0xC000001D => "Illegal instruction",
			0xC0000094 => "Integer division by zero",
			0xC0000374 => "Heap corruption",
			0xC0000409 => "Stack buffer overrun or fast fail",
			0xC00000FD => "Stack overflow",
			0xE06D7363 => "C++ exception",
			_ => "Native exception"
		};
		var module = _native?.FindModule(e.Address);
		var function = module?.FindProcedure(e.Address)?.Name;
		var place = module is null ? "" : $" in {(function is null ? "" : function + " of ")}{Path.GetFileName(module.Path)}";
		var code = $"0x{e.Code:X8}";
		var description = $"{(e.IsFirstChance ? "Exception thrown" : "Unhandled exception")} at 0x{e.Address:X}{place}: {code}: {name}";
		return new ExceptionInfo
		{
			ExceptionId = code,
			Description = description,
			BreakMode = e.IsFirstChance ? SharpDbgExceptionBreakMode.Always : SharpDbgExceptionBreakMode.Unhandled,
			Code = unchecked((int)e.Code),
			Details = new ExceptionInfo.ExceptionDetails
			{
				Message = description, TypeName = name, FullTypeName = name, EvaluateName = "", StackTrace = "", InnerException = [], FormattedDescription = description,
				HResult = unchecked((int)e.Code), Source = module is null ? "" : Path.GetFileName(module.Path)
			}
		};
	}

	/// <summary>The frames of a thread from the top, with the native functions that have symbols where they are among the managed ones</summary>
	private IEnumerable<(int ManagedDepth, ICorDebugFrame? Managed, NativeFrame? Native)> EnumerateMixedStack(ICorDebugThread thread)
	{
		var depth = 0;
		if (_native is not { } native)
		{
			foreach (var frame in EnumerateFramesForThread(thread)) yield return (depth++, frame, null);
			yield break;
		}
		var isTop = true;
		foreach (var chain in thread.EnumerateChains())
		{
			if (chain.IsManaged)
				foreach (var frame in chain.EnumerateFrames()) yield return (depth++, frame, null);
			else
				foreach (var frame in GetNativeFrames(native, thread.Id, chain, isTop)) yield return (depth, null, frame);
			isTop = false;
		}
	}

	private List<NativeFrame> GetNativeFrames(NativeSession native, int threadId, ICorDebugChain chain, bool isTop)
	{
		NativeContext? context;
		if (isTop) context = native.GetContext(threadId);
		else
		{
			context = new NativeContext();
			if (chain.TryGetRegisterSet(out var registers) < 0 || registers.TryGetThreadContext(NativeContext.Size, context.Bytes) < 0) context = null;
		}
		if (context is null) return [];
		var end = chain.TryGetStackRange(out var from, out var to) >= 0 ? Math.Max(from.Value, to.Value) : 0;
		return SelectShown(native.Walk(context, isTop, end > context.Rsp ? end : ulong.MaxValue), isTop && threadId == (_run as RunState.Stopped)?.ThreadId && _nativeException is not null);
	}

	/// <summary>The functions without symbols tell nothing, except where the program failed</summary>
	private static List<NativeFrame> SelectShown(IEnumerable<NativeFrame> frames, bool alwaysTop) =>
		frames.Where((frame, index) => frame.Procedure is not null || (alwaysTop && index is 0)).ToList();

	/// <summary>The stack of a thread that has never run managed code</summary>
	private List<StackFrameInfo> GetNativeThreadStackTrace(int threadId, int startFrame, int? levels)
	{
		if (_native is not { } native || _run is not RunState.Stopped || native.GetContext(threadId) is not { } context) return [];
		return SelectShown(native.Walk(context, isTop: true), alwaysTop: true).Index().Skip(startFrame).Take(levels is null or 0 ? int.MaxValue : levels.Value)
			.Select(entry => CreateNativeStackFrameInfo(_frameReferenceManager.GetOrCreateNativeFrameId(new ThreadId(threadId), entry.Index, entry.Item), entry.Item)).ToList();
	}

	private static StackFrameInfo CreateNativeStackFrameInfo(int frameId, NativeFrame frame)
	{
		var line = frame.Line is { IsHidden: false } visible ? visible : (WindowsPdb.NativeLine?)null;
		return new StackFrameInfo
		{
			Id = frameId,
			Name = frame.Procedure?.Name ?? $"[Native Code] {Path.GetFileName(frame.Module.Path)}",
			Line = line?.Line ?? 0,
			EndLine = null,
			Column = line is null ? 0 : 1,
			EndColumn = null,
			Source = line?.Path,
			InstructionAddress = frame.Context.Rip,
			IsUserCode = line is { } known && File.Exists(known.Path),
			IsResolved = frame.Procedure is not null,
			DecompiledSourceInfo = null
		};
	}

	private int CreateNativeReference(ThreadId threadId, NativeReference reference)
	{
		var id = _variableManager.CreateReference(new VariablesReference(StoredReferenceKind.Native, null, threadId, new FrameStackDepth(0), null));
		_nativeReferences[id] = reference;
		return id;
	}

	private void AddNativeVariables(List<VariableInfo> result, ThreadId threadId, int referenceId)
	{
		var reference = _nativeReferences[referenceId];
		var reader = new NativeValueReader(GetNativeSession().TryReadMemory);
		if (reference.Value is { } parent)
		{
			foreach (var (name, expression, value) in reader.GetChildren(parent, reference.Expression)) result.Add(CreateNativeVariable(reader, threadId, reference.Frame, name, expression, value));
			return;
		}
		foreach (var (name, value) in reference.Frame.Variables)
		{
			if (value is not null) result.Add(CreateNativeVariable(reader, threadId, reference.Frame, name, name, value));
			else result.Add(new VariableInfo { Name = name, Value = "<optimized away>", Type = null, VariablesReference = 0, PresentationHint = new VariablePresentationHint { Attributes = AttributesValue.FailedEvaluation } });
		}
	}

	private VariableInfo CreateNativeVariable(NativeValueReader reader, ThreadId threadId, NativeFrame frame, string name, string expression, NativeValue value) => new()
	{
		Name = name,
		EvaluateName = expression,
		Value = reader.Format(value),
		Type = value.Type.Name,
		VariablesReference = reader.HasChildren(value) ? CreateNativeReference(threadId, new NativeReference(frame, value, expression)) : 0,
		MemoryReference = value.Register is null ? $"0x{value.Address:X}" : null
	};

	private VariableInfo EvaluateNative(string expression, ThreadId threadId, NativeFrame frame, bool hex)
	{
		var specifiers = FormatSpecifiers.Parse(expression, out var bareExpression);
		try
		{
			var reader = new NativeValueReader(GetNativeSession().TryReadMemory);
			var result = CreateNativeVariable(reader, threadId, frame, bareExpression, bareExpression, EvaluateNative(reader, frame, bareExpression));
			if (specifiers.ShowsHex(hex)) result.Value = FormatSpecifiers.ToHex(result.Value, result.Type, specifiers.UpperHex);
			return result;
		}
		catch (FormatException ex)
		{
			return new VariableInfo { Name = null!, Value = ex.Message, Type = null, PresentationHint = new VariablePresentationHint { Attributes = AttributesValue.FailedEvaluation }, VariablesReference = 0 };
		}
	}

	private static NativeValue EvaluateNative(NativeValueReader reader, NativeFrame frame, string expression) =>
		reader.Evaluate(expression, name => frame.Variables.FirstOrDefault(variable => variable.Name == name).Value);

	private NativeSession GetNativeSession() => _native ?? throw new InvalidOperationException("The debug session has ended");
}
