using Microsoft.Diagnostics.NETCore.Client;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Ardalis.GuardClauses;
using ICorDebugSharp;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator.Compiler;
using SharpDbg.Infrastructure.Debugger.MixedMode;
using SharpDbg.Infrastructure.Debugger.Models;
using SharpDbg.Infrastructure.Debugger.Models.Response;
using SharpDbg.Infrastructure.Debugger.PresentationHintModels;
using ZLinq;
using SharpDbg.Infrastructure.Debugger.Breakpoints;
using SharpDbg.Infrastructure.Debugger.Stepping;

namespace SharpDbg.Infrastructure.Debugger;

/// <param name="Filter">The threads and processes it is for, see <see cref="BreakpointFilter"/></param>
/// <param name="Key">The client's name for the breakpoint: it keeps its hit count when it is set again, and others can wait for it</param>
/// <param name="WaitFor">The key of the breakpoint that has to be hit first</param>
public record SharpDbgBreakpointRequest(int Line, string? Condition = null, string? HitCondition = null, int? Column = null, string? LogMessage = null, bool Snapshot = false,
	string? Filter = null, string? Key = null, string? WaitFor = null, int? SnapshotLimit = null, IReadOnlyList<string>? SnapshotExpressions = null);
public record SharpDbgFunctionBreakpointRequest(string Name, string? Condition = null, string? HitCondition = null);

/// <summary>A breakpoint on the machine instruction at an address</summary>
public record SharpDbgInstructionBreakpointRequest(string InstructionReference, long Offset = 0, string? Condition = null, string? HitCondition = null);
/// <param name="Modules">The modules the exception has to be thrown in, in the syntax of the condition; null for any</param>
public record SharpDbgExceptionBreakpointRequest(SharpDbgExceptionBreakpointFilter Filter, string? Condition = null, string? Modules = null);
public enum SharpDbgExceptionBreakpointFilter { All, UserUnhandled, Unhandled }

public partial class ManagedDebugger
{
	/// <summary>
	/// Stores the launch request info for use in handling ConfigurationDone
	/// </summary>
	public void Launch(LaunchInfo launchInfo, bool justMyCode)
	{
		EnsureSessionNotStarted();
		_logger?.Invoke($"Launching program: {launchInfo.Program} {string.Join(' ', launchInfo.Arguments)}");
		_justMyCode = justMyCode;
		_noDebug = launchInfo.NoDebug;
		// A launch through the terminal attaches through StartAttach; it must not inherit an earlier attach's options.
		_debuggerLibraryDirectory = null;
		_continueStoppedProcess = false;
		_resumeThreadId = null;
		_entryBreakpoint = launchInfo.StopAtEntry ? EntryBreakpointState.Armed.Instance : EntryBreakpointState.NotRequested.Instance;
		_session = new SessionState.LaunchRequested(launchInfo);
	}

	/// <summary>
	/// Actually perform the launch using DbgShim APIs
	/// </summary>
	private async Task PerformLaunch(LaunchInfo launchInfo)
	{
		var processStartInfo = new ProcessStartInfo
		{
			FileName = launchInfo.Program,
			WorkingDirectory = launchInfo.Cwd ?? Environment.CurrentDirectory,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			RedirectStandardInput = false,
		};
		foreach (var arg in launchInfo.Arguments)
		{
			processStartInfo.ArgumentList.Add(arg);
		}

		foreach (var (key, value) in launchInfo.Env)
		{
			processStartInfo.Environment[key] = value;
		}
		processStartInfo.Environment["DOTNET_DefaultDiagnosticPortSuspend"] = "1";

		var process = Process.Start(processStartInfo);
		if (process is null) throw new InvalidOperationException("Process start failed");

		try
		{
			process.OutputDataReceived += (_, e) =>
			{
				if (e.Data is not null) InvokeOnOutputWithTryCatch(e.Data + Environment.NewLine, isError: false);
			};
			process.ErrorDataReceived += (_, e) =>
			{
				if (e.Data is not null) InvokeOnOutputWithTryCatch(e.Data + Environment.NewLine, isError: true);
			};
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();

			var processId = process.Id;

			_logger?.Invoke($"Process created suspended with PID: {processId}");

			// Register before resuming the diagnostic port suspension, so dbgshim is listening when the runtime reaches its startup notification,
			// and attach inside its callback, before the runtime continues, so no user code runs first
			await ClrDebugExtensions.Automatic(processId, resumeDiagnosticSuspension: true,
				onStartup: corDebug => AttachAtRuntimeStartup(corDebug, processId, process));
			OnProcessStarted?.Invoke(processId, launchInfo.Program, false);
			SendAllBreakpointEvents();
			return;
		}
		// Not a failed launch: a native program that ends without loading the .NET runtime, or a .NET host that found no runtime
		catch (Exception ex) when (ex is ServerNotAvailableException or TimeoutException && _session is SessionState.LaunchRequested && process.HasExited)
		{
			_logger?.Invoke($"Process {process.Id} ended before it loaded the .NET runtime");
			await WaitForRemainingOutput();
			var exitCode = process.ExitCode;
			process.Dispose();
			_session = SessionState.Ended.Instance;
			OnExited?.Invoke(exitCode);
			OnTerminated?.Invoke();
			return;
		}
		catch when (_session is not SessionState.Debugging { DebuggeeProcess: var debuggee } || !ReferenceEquals(debuggee, process))
		{
			try
			{
				if (!process.HasExited) process.Kill(entireProcessTree: true);
			}
			catch (Exception ex)
			{
				_logger?.Invoke($"Failed to kill launched process after startup failure: {ex.Message}");
			}
			finally
			{
				process.Dispose();
			}
			throw;
		}

		// A child that lives on can hold the output open, so not for as long as it takes
		async Task WaitForRemainingOutput()
		{
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
			try
			{
				await process.WaitForExitAsync(timeout.Token);
			}
			catch (OperationCanceledException)
			{
			}
		}

		// The DataReceived callbacks run on background threads - a throwing subscriber (e.g. a disposed protocol layer) must not crash the adapter
		void InvokeOnOutputWithTryCatch(string output, bool isError)
		{
			try
			{
				OnOutput?.Invoke(output, isError);
			}
			catch (Exception ex)
			{
				_logger?.Invoke($"Error forwarding debuggee output: {ex.Message}");
			}
		}
	}

	/// <summary>Run Without Debugging: start the process, stream its output, but never attach the debugger.</summary>
	private void PerformLaunchWithoutDebugging(LaunchInfo launchInfo)
	{
		var processStartInfo = new ProcessStartInfo
		{
			FileName = launchInfo.Program,
			WorkingDirectory = launchInfo.Cwd ?? Environment.CurrentDirectory,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			RedirectStandardInput = false,
		};
		foreach (var arg in launchInfo.Arguments)
			processStartInfo.ArgumentList.Add(arg);
		foreach (var (key, value) in launchInfo.Env)
			processStartInfo.Environment[key] = value;

		var process = Process.Start(processStartInfo) ?? throw new InvalidOperationException("Process start failed");
		_noDebugProcess = process;
		_attachedProcessId = process.Id;
		process.OutputDataReceived += (_, e) => { if (e.Data is not null) ForwardOutput(e.Data + Environment.NewLine, isError: false); };
		process.ErrorDataReceived += (_, e) => { if (e.Data is not null) ForwardOutput(e.Data + Environment.NewLine, isError: true); };
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		process.EnableRaisingEvents = true;
		process.Exited += (_, _) =>
		{
			int? exitCode = null;
			try { exitCode = process.ExitCode; } catch { /* the process handle may already be gone */ }
			OnExited?.Invoke(exitCode);
		};

		_logger?.Invoke($"Process created without debugging, PID: {process.Id}");
		OnProcessStarted?.Invoke(process.Id, launchInfo.Program, false);

		void ForwardOutput(string output, bool isError)
		{
			try { OnOutput?.Invoke(output, isError); }
			catch (Exception ex) { _logger?.Invoke($"Error forwarding debuggee output: {ex.Message}"); }
		}
	}

	public bool RemoveBreakpoint(int id)
	{
		_logger?.Invoke($"RemoveBreakpoint: {id}");
		var bp = _breakpointManager.GetBreakpoint(id);
		if (bp is null) return false;
		var removed = _breakpointManager.RemoveBreakpoint(id);
		foreach (var corBreakpoint in bp.CorBreakpoints) DeactivateIfUnused(corBreakpoint);
		UpdateNativeBreakpoints();
		return removed;
	}

	// Breakpoints at the same location share a runtime breakpoint (as can the entry breakpoint), so it is only deactivated
	// once nothing uses it
	private void DeactivateIfUnused(ICorDebugFunctionBreakpoint corBreakpoint)
	{
		if (corBreakpoint == EntryCorBreakpoint || _breakpointManager.FindByCorBreakpoint(corBreakpoint) is not null) return;
		try
		{
			corBreakpoint.Activate(false);
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Error deactivating breakpoint: {ex.Message}");
		}
	}

	/// <summary>
	/// Store process ID for later attach (actual attach happens in ConfigurationDone). <paramref name="stopAtEntry"/> stops at the
	/// program's entry point, for a process the client started suspended before its runtime loaded the program.
	/// </summary>
	public void Attach(int processId, bool justMyCode, string? debuggerLibraryDirectory = null, bool continueStoppedProcess = false, int? resumeThreadId = null, bool stopAtEntry = false)
	{
		EnsureSessionNotStarted();
		_debuggerLibraryDirectory = debuggerLibraryDirectory;
		_continueStoppedProcess = continueStoppedProcess;
		_resumeThreadId = resumeThreadId;
		_logger?.Invoke($"Storing attach target: {processId}");
		_justMyCode = justMyCode;
		_entryBreakpoint = stopAtEntry ? EntryBreakpointState.Armed.Instance : EntryBreakpointState.NotRequested.Instance;
		_attachedProcessId = processId;
		_session = new SessionState.AttachRequested(processId);
	}

	/// <summary>Attach from inside the debuggee's own process (the Android agent), using the ICorDebug it already has.</summary>
	public void AttachInProcess(int processId, bool justMyCode, Func<ICorDebug> factory, Action? ready)
	{
		EnsureSessionNotStarted();
		ArgumentNullException.ThrowIfNull(factory);
		_justMyCode = justMyCode;
		_entryBreakpoint = EntryBreakpointState.NotRequested.Instance;
		_attachedProcessId = processId;
		_pendingInProcessFactory = factory;
		_pendingInProcessReady = ready;
		_session = new SessionState.AttachRequested(processId);
	}

	public void AttachRemote(RemoteAttachInfo remoteAttachInfo, bool justMyCode)
	{
		EnsureSessionNotStarted();
		_justMyCode = justMyCode;
		_entryBreakpoint = EntryBreakpointState.NotRequested.Instance;
		_session = new SessionState.RemoteAttachRequested(remoteAttachInfo);
	}

	/// <summary>
	/// Called when DAP configuration is complete - performs deferred launch or attach
	/// </summary>
	public async Task ConfigurationDone()
	{
		//System.Diagnostics.Debugger.Launch();
		_logger?.Invoke("ConfigurationDone");

		switch (_session)
		{
			case SessionState.LaunchRequested { LaunchInfo: { LaunchRequestConsoleType: LaunchRequestConsoleType.ExternalTerminal or LaunchRequestConsoleType.IntegratedTerminal } launchInfo }:
				var launchedProcessId = await Task.Run(() => SendRunInTerminalRequest.Invoke(launchInfo)); // get off the dispatcher thread
				StartAttach(launchedProcessId);
				try
				{
					await DiagnosticClientHelper.DiagnosticClientResumeRuntime(launchedProcessId);
				}
				catch (ServerNotAvailableException ex)
				{
					// The program ended first: the attach that waits for its runtime ends the session
					_logger?.Invoke($"Process {launchedProcessId} cannot be resumed: {ex.Message}");
				}
				break;
			case SessionState.LaunchRequested { LaunchInfo: var launchInfo }:
				if (InProcessLauncher is not null) PerformInProcessLaunch(InProcessLauncher, launchInfo);
				else if (_noDebug) PerformLaunchWithoutDebugging(launchInfo);
				else await PerformLaunch(launchInfo);
				break;
			case SessionState.DumpRequested dump:
				PerformOpenDump(dump);
				break;
			case SessionState.RemoteAttachRequested { RemoteAttachInfo: var remoteAttachInfo }:
				PerformRemoteAttach(remoteAttachInfo);
				break;
			case SessionState.AttachRequested { ProcessId: var processId } when _pendingInProcessFactory is not null:
				try
				{
					AttachAtRuntimeStartup(_pendingInProcessFactory(), processId);
				}
				finally
				{
					_pendingInProcessFactory = null;
					_pendingInProcessReady?.Invoke();
					_pendingInProcessReady = null;
				}
				break;
			case SessionState.AttachRequested { ProcessId: var processId }:
				StartAttach(processId);
				break;
			default:
				_logger?.Invoke($"Nothing to launch or attach to, in session state {_session.GetType().Name}");
				break;
		}
	}

	/// <summary>
	/// Continue execution
	/// </summary>
	/// <returns>Whether all threads are running, which is false only when the other threads are left suspended</returns>
	public bool HandleContinueRequest(int threadId, bool singleThread = false)
	{
		_logger?.Invoke("Continue");
		if (_run is not RunState.Stopped)
		{
			_logger?.Invoke("Ignoring the continue, as the debuggee is not stopped");
			return OtherThreadsSuspended is false;
		}
		if (singleThread) ThrowIfFrozen(threadId);
		ContinueFromStop(threadId, singleThread);
		return OtherThreadsSuspended is false;
	}

	private void ContinueWithVariableClear()
	{
		Guard.Against.Null(CorProcess);
		if (TryReportHeldStepStop()) return;
		ClearStopState();
		RestoreThreadStatesAfterEvaluations();
		ForgetReportedHitUnlessQueued();
		PrepareNativeContinue();

		CorProcess.Continue(false);
	}

	/// <summary>
	/// Pause execution, reporting the stop on the main thread
	/// </summary>
	/// <remarks>
	/// The thread the client names is ignored, as all threads stop, and a pause while stopped is ignored
	/// </remarks>
	public void Pause()
	{
		_logger?.Invoke("Pause");
		if (CorProcess is null) throw new InvalidOperationException("There is no process to pause, as it has not finished starting");
		if (_run is RunState.Stopped)
		{
			_logger?.Invoke("Ignoring the pause, as the debuggee is already stopped");
			return;
		}
		var threadId = _mainThreadId is { } mainThreadId && _threads.ContainsKey(mainThreadId) ? mainThreadId
			: _threads.Count is not 0 ? _threads.Keys.First()
			: throw new InvalidOperationException("There is no thread to pause, as the process has not finished starting");
		CorProcess.Stop(0);
		EndStep();
		ReportStop(threadId, "pause");
	}

	/// <summary>
	/// Step to the next line
	/// </summary>
	public async Task StepNext(int threadId, bool singleThread = false, bool byInstruction = false)
	{
		_logger?.Invoke($"StepNext on thread {threadId}{(singleThread ? " (single thread)" : null)}{(byInstruction ? " (instruction)" : null)}");
		await StartUserStep(threadId, StepType.StepOver, singleThread, byInstruction: byInstruction);
	}

	/// <summary>
	/// Step into
	/// </summary>
	/// <param name="targetId">The call to stop in, from <see cref="GetStepInTargets"/>, or null for the first one</param>
	public async Task StepIn(int threadId, bool singleThread = false, int? targetId = null, bool byInstruction = false)
	{
		_logger?.Invoke($"StepIn on thread {threadId}{(singleThread ? " (single thread)" : null)}{(byInstruction ? " (instruction)" : null)}");
		await StartUserStep(threadId, StepType.StepIn, singleThread, targetId is { } id && byInstruction is false ? ResolveStepInTarget(threadId, id) : null, byInstruction);
	}

	/// <summary>
	/// Step out
	/// </summary>
	public async Task StepOut(int threadId, bool singleThread = false)
	{
		_logger?.Invoke($"StepOut on thread {threadId}{(singleThread ? " (single thread)" : null)}");
		await StartUserStep(threadId, StepType.StepOut, singleThread);
	}

	/// <summary>
	/// Set breakpoints for a source file with optional conditions
	/// </summary>
	public List<SourceBreakpoint> SetBreakpoints(string filePath, SharpDbgBreakpointRequest[] breakpoints)
	{
		//System.Diagnostics.Debugger.Launch();
		_logger?.Invoke($"SetBreakpoints: {filePath}, breakpoints: {string.Join(",", breakpoints.Select(b => $"L{b.Line} {(b.Column is not null ? $"C{b.Column}" : null)} {(b.Condition is not null ? $"[{b.Condition}]" : null)}"))}");

		// Clear and deactivate existing breakpoints for this file
		var previous = _breakpointManager.GetBreakpointsForFile(filePath);
		var existingCorBreakpoints = previous.SelectMany(bp => bp.CorBreakpoints).Distinct().ToList();
		_breakpointManager.ClearBreakpointsForFile(filePath);
		foreach (var corBreakpoint in existingCorBreakpoints)
		{
			DeactivateIfUnused(corBreakpoint);
		}

		// The client provides the symbols of a decompiled document along with the first breakpoint in it
		foreach (var module in _modules.Values.Where(HasProvidedSymbols).ToList()) LoadMissingSymbols(module);

		// Create new breakpoints
		var result = new List<SourceBreakpoint>();
		foreach (var request in breakpoints)
		{
			BreakpointFilter? filter = null;
			var problem = ConditionContainsLambda(request.Condition) ? LambdaConditionNotSupportedMessage : null;
			try
			{
				filter = BreakpointFilter.Parse(request.Filter);
			}
			catch (FormatException ex)
			{
				problem ??= ex.Message;
			}
			var bp = _breakpointManager.CreateBreakpoint(filePath, request, filter);
			KeepCounts(previous, bp);
			if (problem is not null)
			{
				bp.Binding = new BreakpointBinding.Rejected(problem);
				result.Add(bp);
				continue;
			}

			// Without a process the breakpoint stays unbound until modules load
			if (CorProcess is not null) TryBindBreakpoint(bp);

			result.Add(bp);
		}

		UpdateNativeBreakpoints();
		return result;
	}

	private const string LambdaConditionNotSupportedMessage = "Lambda expressions are not supported in breakpoint conditions.";

	private static bool ConditionContainsLambda(string? condition) =>
		condition is not null && SyntaxFactory.ParseExpression(condition).DescendantNodesAndSelf().Any(static node => node is AnonymousFunctionExpressionSyntax);

	public List<FunctionBreakpoint> SetFunctionBreakpoints(SharpDbgFunctionBreakpointRequest[] breakpoints)
	{
		var existingCorBreakpoints = _breakpointManager.GetFunctionBreakpoints().SelectMany(bp => bp.CorBreakpoints).Distinct().ToList();
		_breakpointManager.ClearFunctionBreakpoints();
		foreach (var corBreakpoint in existingCorBreakpoints)
		{
			DeactivateIfUnused(corBreakpoint);
		}

		var result = new List<FunctionBreakpoint>();
		foreach (var request in breakpoints)
		{
			var bp = _breakpointManager.CreateFunctionBreakpoint(request.Name, request.Condition, request.HitCondition);
			if (ConditionContainsLambda(request.Condition))
			{
				bp.Binding = new BreakpointBinding.Rejected(LambdaConditionNotSupportedMessage);
				result.Add(bp);
				continue;
			}
			try
			{
				_ = FunctionBreakpointPattern.Parse(request.Name);
				foreach (var module in _modules.Values)
				{
					TryBindFunctionBreakpoint(bp, module);
				}
				if (bp.Binding is BreakpointBinding.Unbound) bp.Binding = new BreakpointBinding.Unbound(CorProcess is null
					? BreakpointInfo.NotProcessedMessage
					: $"No functions matching '{request.Name}' were found.");
			}
			catch (ArgumentException ex)
			{
				// The name is not a valid function breakpoint pattern, so no module could ever match it
				bp.Binding = new BreakpointBinding.Rejected(ex.Message);
			}
			result.Add(bp);
		}
		return result;
	}

	/// <summary>
	/// Set the breakpoints on machine instructions. Those the client had already set stay as they are, as their method may not be on the
	/// stack any more, nor the debuggee stopped
	/// </summary>
	/// <param name="isInstructionStart">Whether an instruction starts at the address: a breakpoint inside one would break the program's code</param>
	public List<AddressBreakpoint> SetInstructionBreakpoints(SharpDbgInstructionBreakpointRequest[] breakpoints, Func<NativeMethodCode, ulong, bool> isInstructionStart)
	{
		var requests = breakpoints.Select(request => (Request: request with { Condition = string.IsNullOrWhiteSpace(request.Condition) ? null : request.Condition }, Address: GetMemoryAddress(request.InstructionReference, request.Offset))).ToList();
		var existing = _breakpointManager.GetAllBreakpoints().OfType<AddressBreakpoint>().ToList();
		var result = new List<AddressBreakpoint>();
		foreach (var (request, address) in requests)
		{
			if (existing.FirstOrDefault(bp => bp.Verified && bp.Address == address && bp.Condition == request.Condition && bp.Request.HitCondition == request.HitCondition) is { } kept)
			{
				existing.Remove(kept);
				result.Add(kept);
				continue;
			}
			var bp = _breakpointManager.CreateAddressBreakpoint(address, request);
			BindAddressBreakpoint(bp, isInstructionStart);
			result.Add(bp);
		}
		foreach (var bp in existing)
		{
			_breakpointManager.RemoveBreakpoint(bp.Id);
			foreach (var corBreakpoint in bp.CorBreakpoints) DeactivateIfUnused(corBreakpoint);
		}
		return result;
	}

	/// <summary>
	/// Get all threads
	/// </summary>
	public List<(int id, string name)> GetThreads()
	{
		var result = new List<(int, string)>();
		if (CorProcess is null) return result;

		try
		{
			foreach (var (id, threadInfo) in _threads)
			{
				threadInfo.Name ??= threadInfo.Thread.GetThreadNameOrNull();
				result.Add((id, threadInfo.Name ?? (id == _mainThreadId ? "Main Thread" : "<No Name>")));
			}
			// One that never ran managed code is listed while the program is stopped on it
			if (_run is RunState.Stopped { ThreadId: var stopped } && _native is not null && _threads.ContainsKey(stopped) is false) result.Add((stopped, "<Native Thread>"));
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Error getting threads: {ex.Message}");
		}

		return result;
	}

	/// <summary>
	/// Get stack trace for a thread
	/// </summary>
	public List<StackFrameInfo> GetStackTrace(int threadIdInt, int startFrame = 0, int? levels = null)
	{
		var result = new List<StackFrameInfo>();

		if (TryGetThread(threadIdInt) is not { } thread) return GetNativeThreadStackTrace(threadIdInt, startFrame, levels);

		// A stackTrace request that never returns hangs the client with nothing in the log (seen on linux-arm64 after a step
		// over an await in a .NET 11 async method). Name the phase it is stuck in, without logging anything when it is quick.
		var phase = "enumerating physical frames";
		var watch = System.Diagnostics.Stopwatch.StartNew();
		using var watchdog = new System.Threading.Timer(_ => _logger?.Invoke($"stackTrace on thread {threadIdInt} still running after {watch.Elapsed.TotalSeconds:0}s: {Volatile.Read(ref phase)}"),
			null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
		try
		{
			var endFrame = levels is null or 0 ? long.MaxValue : (long)startFrame + levels.Value;
			var index = 0;

			// Physical frames come first and are enumerated lazily, so a request for the topmost frames does not
			// have to walk the entire stack. We store the frames so their synthetic async caller frames can be
			// appended after all physical frames, once enumeration reaches past them.
			var framesForSyntheticAsyncFrames = new List<(int physicalDepth, ICorDebugFrame frame)>();
			var threadId = new ThreadId(threadIdInt);
			ICorDebugFrame? next = null;
			foreach (var (physicalDepth, managedFrame, nativeFrame) in EnumerateMixedStack(thread))
			{
				if (nativeFrame is not null)
				{
					if (index >= endFrame) return result;
					if (index >= startFrame) result.Add(CreateNativeStackFrameInfo(_frameReferenceManager.GetOrCreateNativeFrameId(threadId, index, nativeFrame), nativeFrame));
					index++;
					continue;
				}
				var frame = managedFrame!;
				var above = next;
				next = frame;
				framesForSyntheticAsyncFrames.Add((physicalDepth, frame));
				Volatile.Write(ref phase, $"enumerating physical frames (at depth {physicalDepth})");
				if (IsHiddenRuntimeFrame(frame)) continue;
				// The runtime's code for the call of a native function, which is shown itself
				if (_native is not null && frame is not ICorDebugILFrame and ICorDebugNativeFrame) continue;
				if (index >= endFrame) return result;
				if (index >= startFrame)
				{
					var frameId = _frameReferenceManager.GetOrCreateFrameId(threadId, new FrameStackDepth(physicalDepth));
					result.Add(CreateStackFrameInfo(frameId, frame, above, false));
				}
				index++;
			}

			// Dispatcher info and physical frames have the same order, so advance them together to attach each chain to its frame
			Volatile.Write(ref phase, $"reading runtime-async dispatchers ({framesForSyntheticAsyncFrames.Count} physical frames)");
			using var dispatchers = framesForSyntheticAsyncFrames.Count is 0 ? null : _runtimeAsyncDispatchers.Dispatchers(framesForSyntheticAsyncFrames[0].frame).GetEnumerator();
			foreach (var (physicalDepth, frame) in framesForSyntheticAsyncFrames)
			{
				Volatile.Write(ref phase, $"synthetic async caller frames of physical depth {physicalDepth} ({(_runtimeAsyncDispatchers.IsDispatcher(frame) ? "runtime-async dispatcher" : frame.GetType().Name)})");
				var physicalFrameStackDepth = new FrameStackDepth(physicalDepth);
				var syntheticFrames = frame switch
				{
					_ when _runtimeAsyncDispatchers.IsDispatcher(frame) => dispatchers!.MoveNext() ? GetRuntimeAsyncCallerFrames(thread.Process, dispatchers.Current) : [],
					ICorDebugILFrame ilFrame => GetSyntheticAsyncCallerFrames(ilFrame),
					_ => []
				};
				foreach (var (syntheticFrameIndex, syntheticFrame) in syntheticFrames.AsValueEnumerable().Index())
				{
					if (index >= endFrame) return result;
					if (index < startFrame)
					{
						index++;
						continue;
					}
					index++;

					var syntheticFrameId = _frameReferenceManager.GetOrCreateSyntheticAsyncFrameId(threadId, physicalFrameStackDepth, syntheticFrameIndex, syntheticFrame);
					result.Add(CreateSyntheticAsyncStackFrameInfo(syntheticFrameId, threadId, physicalFrameStackDepth, syntheticFrame, decompileIfNeeded: false));
				}
			}
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Error getting stack trace: {ex.Message}");
		}

		return result;
	}

	/// <summary>
	/// Runtime plumbing the runtime marks both [DebuggerHidden] and [StackTraceHidden], e.g. since .NET 11 the managed
	/// exception dispatcher (System.Runtime.EH.DispatchEx, RhThrowEx) at an exception's first chance, and
	/// System.Environment.CallEntryPoint below Main. Exception.StackTrace omits these frames, and so do we
	/// </summary>
	private static bool IsHiddenRuntimeFrame(ICorDebugFrame frame)
	{
		if (frame is not ICorDebugILFrame ilFrame) return false;
		try
		{
			var function = ilFrame.Function;
			var metadataImport = function.Module.GetMetaDataInterface<IMetaDataImport>();
			return metadataImport.HasAnyAttribute(function.Token, [AttributeConstants.DebuggerHiddenAttributeName])
				&& metadataImport.HasAnyAttribute(function.Token, [AttributeConstants.StackTraceHiddenAttributeName]);
		}
		catch (Exception)
		{
			return false;
		}
	}

	public StackFrameInfo ResolveStackFrame(int frameId)
	{
		if (_frameReferenceManager.GetNativeFrameById(frameId) is var (_, nativeFrame)) return CreateNativeStackFrameInfo(frameId, nativeFrame);
		var syntheticFrame = _frameReferenceManager.GetSyntheticAsyncFrameById(frameId);
		if (syntheticFrame is not null) return CreateSyntheticAsyncStackFrameInfo(frameId, syntheticFrame.Value.threadId, syntheticFrame.Value.physicalFrameStackDepth, syntheticFrame.Value.frame, decompileIfNeeded: true);
		var frameInfo = _frameReferenceManager.GetFrameInfoById(frameId) ?? throw new ArgumentException($"Unknown stack frame ID '{frameId}'.", nameof(frameId));
		var frame = GetFrameForThreadIdAndStackDepth(frameInfo.threadId, frameInfo.frameStackDepth);
		if (frame is not ICorDebugILFrame) throw new InvalidOperationException($"Stack frame '{frameId}' cannot be resolved because it is not an IL frame.");

		var above = frameInfo.frameStackDepth.Value is 0 ? null : GetFrameForThreadIdAndStackDepth(frameInfo.threadId, new FrameStackDepth(frameInfo.frameStackDepth.Value - 1));
		return CreateStackFrameInfo(frameId, frame, above, true);
	}

	private StackFrameInfo CreateStackFrameInfo(int frameId, ICorDebugFrame frame, ICorDebugFrame? above, bool decompileIfNeeded)
	{
		var stackFrameInfo = new StackFrameInfo
		{
			Id = frameId,
			Name = null!,
			Line = 0,
			EndLine = null,
			Column = 0,
			EndColumn = null,
			Source = null,
			IsUserCode = false,
			IsResolved = true,
			DecompiledSourceInfo = null
		};

		if (frame is ICorDebugILFrame ilFrame)
		{
			var function = ilFrame.Function;
			if (_modules.TryGetValue(function.Module.BaseAddress, out var module) is false)
			{
				stackFrameInfo.Name = GetMethodNameFromLoadedMetadata(function);
				stackFrameInfo.InstructionAddress = GetInstructionAddress(ilFrame);
				return stackFrameInfo;
			}
			// returns null if the function is not a state machine method
			var kickoffMethodToken = module.MetadataReader.GetStateMachineKickoffMethodToken(function.Token);
			stackFrameInfo.Name = GetMethodFormattedName(module, kickoffMethodToken ?? function.Token, ilFrame.TypeParameters);
			stackFrameInfo.InstructionAddress = GetInstructionAddress(ilFrame);
			stackFrameInfo.MethodToken = function.Token;
			stackFrameInfo.IlOffset = ilFrame.IP.pnOffset;
			stackFrameInfo.InstructionPointerReference = "0x" + function.Token + "+0x" + ilFrame.IP.pnOffset;
			var sourceInfo = GetSourceInfoAtFrame(ilFrame, decompileIfNeeded, above);
			stackFrameInfo.IsUserCode = module.IsUserCode;
			stackFrameInfo.IsResolved = module.MetadataReader.HasSymbols;
			if (sourceInfo is not null)
			{
				stackFrameInfo.Line = sourceInfo.Value.StartLine;
				stackFrameInfo.EndLine = sourceInfo.Value.EndLine;
				stackFrameInfo.Column = sourceInfo.Value.StartColumn;
				stackFrameInfo.EndColumn = sourceInfo.Value.EndColumn;
				stackFrameInfo.Source = sourceInfo.Value.FilePath;
				stackFrameInfo.SourceReference = GetEmbeddedSourceReference(module, sourceInfo.Value.FilePath);
				stackFrameInfo.DecompiledSourceInfo = sourceInfo.Value.DecompiledSourceInfo;
			}
		}
		else if (frame is ICorDebugInternalFrame internalFrame)
		{
			stackFrameInfo.Name = internalFrame.FrameType.ToDisplayName();
		}
		else if (frame is ICorDebugNativeFrame)
		{
			stackFrameInfo.Name = "[Native Frame]";
		}
		else throw new ArgumentOutOfRangeException(nameof(frame), "Unknown frame type");

		return stackFrameInfo;
	}

	private StackFrameInfo CreateSyntheticAsyncStackFrameInfo(int frameId, ThreadId threadId, FrameStackDepth physicalFrameStackDepth, SyntheticAsyncCallerFrame frame, bool decompileIfNeeded)
	{
		var source = GetSyntheticAsyncFrameSourceInfo(frame, threadId, physicalFrameStackDepth, decompileIfNeeded);
		return new StackFrameInfo
		{
			Id = frameId,
			Name = frame.Name,
			Line = source?.StartLine ?? 0,
			EndLine = source?.EndLine,
			Column = source?.StartColumn ?? 0,
			EndColumn = source?.EndColumn,
			Source = source?.FilePath,
			SourceReference = source is null ? 0 : GetEmbeddedSourceReference(frame.Module, source.Value.FilePath),
			IsUserCode = frame.Module.IsUserCode,
			IsResolved = frame.Module.MetadataReader.HasSymbols,
			DecompiledSourceInfo = source?.DecompiledSourceInfo
		};
	}

	/// <summary>
	/// Get scopes for a stack frame
	/// </summary>
	/// <param name="registers">Whether to add the frame's registers, which most clients would only show in the way of its variables</param>
	public List<ScopeInfo> GetScopes(int frameId, bool registers = false)
	{
		var result = new List<ScopeInfo>();

		if (_frameReferenceManager.GetNativeFrameById(frameId) is var (nativeThreadId, nativeFrame))
		{
			result.Add(new ScopeInfo { Name = "Locals", VariablesReference = CreateNativeReference(nativeThreadId, new NativeReference(nativeFrame, null, "")), Expensive = false });
			return result;
		}
		var syntheticFrame = _frameReferenceManager.GetSyntheticAsyncFrameById(frameId);
		if (syntheticFrame is not null)
		{
			var syntheticLocalsReference = _variableManager.CreateReference(new VariablesReference(StoredReferenceKind.SyntheticAsyncScope,
				syntheticFrame.Value.frame.StateMachine, syntheticFrame.Value.threadId, syntheticFrame.Value.physicalFrameStackDepth, null, Frame: syntheticFrame.Value.frame.RuntimeAsyncFrame));
			result.Add(new ScopeInfo { Name = "Locals", VariablesReference = syntheticLocalsReference, Expensive = false });
			return result;
		}
		var frameInfo = _frameReferenceManager.GetFrameInfoById(frameId);
		if (frameInfo is not var (threadId, frameStackDepth)) return result;
		var frame = GetFrameForThreadIdAndStackDepth(threadId, frameStackDepth);
		if (frame is not ICorDebugILFrame ilFrame) return result;

		// Only whether there are any is needed, so they are counted rather than read
		Marshal.ThrowExceptionForHR(ilFrame.TryEnumerateLocalVariables(out var localVariables));
		Marshal.ThrowExceptionForHR(ilFrame.TryEnumerateArguments(out var arguments));
		var thread = GetThread(threadId);
		var hasCurrentException = thread.TryGetCurrentException(out _) is Cor.S_OK;
		if (localVariables.Count is not 0 || arguments.Count is not 0 || hasCurrentException)
		{
			// can this just be the same reference?
			var localsRef = _variableManager.CreateReference(new VariablesReference(StoredReferenceKind.Scope, null, threadId, frameStackDepth, null));
			result.Add(new ScopeInfo
			{
				Name = "Locals",
				VariablesReference = localsRef,
				Expensive = false
			});
		}

		// Last, as clients expand the first scope
		if (frameStackDepth.Value is 0 && threadId.Value == _returnValuesThreadId && _returnValues.Count is not 0)
		{
			result.Add(new ScopeInfo
			{
				Name = "Return Value",
				VariablesReference = _variableManager.CreateReference(new VariablesReference(StoredReferenceKind.ReturnValues, null, threadId, frameStackDepth, null)),
				Expensive = false,
				IsReturnValue = true
			});
		}

		if (registers)
		{
			result.Add(new ScopeInfo
			{
				Name = "Registers",
				VariablesReference = _variableManager.CreateReference(new VariablesReference(StoredReferenceKind.Registers, null, threadId, frameStackDepth, null)),
				Expensive = true,
				IsRegisters = true
			});
		}
		return result;
	}

	/// <summary>
	/// Get variables for a scope
	/// </summary>
	/// <param name="hex">Whether the client asked for integers in hexadecimal (the DAP format option)</param>
	public async Task<List<VariableInfo>> GetVariables(int variablesReferenceInt, bool hex = false)
	{
		var result = await GetVariablesCore(variablesReferenceInt);
		// The children of an expression written with ',h' are in hexadecimal too, and so are theirs
		if (_variableManager.GetReference(variablesReferenceInt) is { } reference && (hex || reference.Hex))
			ShowInHex(result, reference.Hex ? reference.UpperHex : false);
		return result;
	}

	private void ShowInHex(List<VariableInfo> variables, bool upperCase)
	{
		foreach (var variable in variables)
		{
			variable.Value = FormatSpecifiers.ToHex(variable.Value, variable.Type, upperCase);
			if (variable.VariablesReference is not 0) _variableManager.Update(variable.VariablesReference, r => r with { Hex = true, UpperHex = upperCase });
		}
	}

	private async Task<List<VariableInfo>> GetVariablesCore(int variablesReferenceInt)
	{
		var result = new List<VariableInfo>();

		var variablesReferenceNullable = _variableManager.GetReference(variablesReferenceInt);
		if (variablesReferenceNullable is not {} variablesReference) throw new ArgumentException("Invalid variables reference");
		try
		{
			if (variablesReference.ReferenceKind is StoredReferenceKind.Native)
			{
				AddNativeVariables(result, variablesReference.ThreadId, variablesReferenceInt);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.Scope)
			{
				var ilFrame = GetIlFrameForThreadIdAndStackDepth(variablesReference.ThreadId, variablesReference.FrameStackDepth);
				var corDebugFunction = ilFrame.Function;
				await AddCurrentException(result, variablesReference.ThreadId, variablesReference.FrameStackDepth);
				// Without its module's file, which a dump's can lack, there are no names for the frame's variables
				if (_modules.TryGetValue(corDebugFunction.Module.BaseAddress, out var module) is false) return result;
				var classContainingHoistedLocalsValue = await AddArguments(module, corDebugFunction, result, variablesReference.ThreadId, variablesReference.FrameStackDepth);
				await AddLocalVariables(module, corDebugFunction, result, variablesReference.ThreadId, variablesReference.FrameStackDepth, classContainingHoistedLocalsValue);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.SyntheticAsyncScope && variablesReference.Frame is { } runtimeAsyncFrame)
			{
				// The continuation exposes locals and arguments directly, so no state-machine field lookup is needed
				var corDebugFunction = runtimeAsyncFrame.Function;
				var module = _modules[corDebugFunction.Module.BaseAddress];
				var classContainingHoistedLocalsValue = await AddArguments(module, corDebugFunction, result, variablesReference.ThreadId, variablesReference.FrameStackDepth, runtimeAsyncFrame);
				await AddLocalVariables(module, corDebugFunction, result, variablesReference.ThreadId, variablesReference.FrameStackDepth, classContainingHoistedLocalsValue, runtimeAsyncFrame);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.SyntheticAsyncScope)
			{
				var stateMachine = variablesReference.ObjectValue!;
				await AddMembers(stateMachine, stateMachine.ExactType, variablesReference.ThreadId, variablesReference.FrameStackDepth, result);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.StackVariable)
			{
				await AddStackVariableChildren(variablesReference, result);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.StaticClassVariable)
			{
				var objectValue = variablesReference.ObjectValue!.UnwrapDebugValueToObject();
				await AddStaticMembers(objectValue.ExactType, variablesReference.ThreadId, variablesReference.FrameStackDepth, result);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.RawView)
			{
				var objectValue = variablesReference.ObjectValue!.UnwrapDebugValueToObject();
				await AddMembersAndStaticPseudoVariable(variablesReference.ObjectValue!, objectValue.ExactType, variablesReference.ThreadId, variablesReference.FrameStackDepth, result);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.ReturnValues)
			{
				await AddReturnValues(result, variablesReference.ThreadId, variablesReference.FrameStackDepth);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.Registers)
			{
				AddRegisters(result, variablesReference.ThreadId, variablesReference.FrameStackDepth);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.EnumerableResults)
			{
				await AddEnumerableResults(variablesReference, result);
			}
			else if (variablesReference.ReferenceKind is StoredReferenceKind.ArrayRange)
			{
				var arrayValue = (ICorDebugArrayValue)variablesReference.ObjectValue!.UnwrapDebugValue();
				await AddArrayElements(arrayValue, variablesReference.ThreadId, variablesReference.FrameStackDepth, result, variablesReference.ArrayIndices, variablesReference.ArrayStartOffset, variablesReference.ArrayCount, variablesReference.ObjectValue);
			}
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Error getting variables: {ex.Message}, {ex}");
			throw;
		}

		return result;
	}

	/// <summary>
	/// Evaluate an expression
	/// </summary>
	/// <param name="expression">An expression, maybe with Visual Studio's format specifiers after it (<see cref="FormatSpecifiers"/>)</param>
	/// <param name="hex">Whether the client asked for integers in hexadecimal (the DAP format option)</param>
	public async Task<VariableInfo> Evaluate(string expression, int? frameId, bool hex = false)
	{
		_logger?.Invoke($"Evaluate: {expression}");
		if (frameId is null or 0) throw new InvalidOperationException("Frame ID is required for evaluation");
		if (_frameReferenceManager.GetNativeFrameById(frameId.Value) is var (nativeThreadId, nativeFrame)) return EvaluateNative(expression, nativeThreadId, nativeFrame, hex);
		if (_frameReferenceManager.GetSyntheticAsyncFrameById(frameId.Value) is not null)
			throw new InvalidOperationException("Expression evaluation is not supported for synthetic async caller frames");

		var frameInfo = _frameReferenceManager.GetFrameInfoById(frameId.Value);
		if (frameInfo is not var (threadId, frameStackDepth)) throw new InvalidOperationException("Frame ID does not exist");
		var specifiers = FormatSpecifiers.Parse(expression, out var bareExpression);
		var result = await EvaluateInFrame(FromLanguageOfFrame(bareExpression, threadId, frameStackDepth), threadId, frameStackDepth, specifiers: specifiers, hexByDefault: hex);
		// The compiler takes what follows an expression for format specifiers: in F# it is the argument of a function
		if (result.PresentationHint?.Attributes is AttributesValue.FailedEvaluation && result.Value.Contains("is not a valid format specifier", StringComparison.Ordinal)
		    && GetModuleInfoForModule(GetIlFrameForThreadIdAndStackDepth(threadId, frameStackDepth).Function.Module).MetadataReader.IsFSharp)
			result.Value = "error: Calling an F# function with a space before its argument is not supported here. Use a property or a method, such as list.Length or text.Contains(\"a\").";
		return result;
	}

	/// <param name="assignmentTarget">What to assign the expression to, in a Visual Basic frame. The result then has no value</param>
	private async Task<VariableInfo> EvaluateInFrame(string expression, ThreadId threadId, FrameStackDepth frameStackDepth, EvaluationAlias? boundVariable = null, bool throwOnError = false, string? assignmentTarget = null, FormatSpecifiers specifiers = default, bool hexByDefault = false)
	{
		var thread = GetThread(threadId);

		var evalContext = new CompiledExpressionEvaluationContext(thread, threadId, frameStackDepth) { AssignmentTarget = assignmentTarget, Aliases = boundVariable is null ? await GetAliases(expression, thread) : [boundVariable, .. await GetAliases(expression, thread)] };
		ArgumentNullException.ThrowIfNull(_expressionEvaluator);
		using var result = await _expressionEvaluator.Evaluate(expression, evalContext);

		if (result.Error is not null)
		{
			_logger?.Invoke($"Evaluation error: {result.Error}");
			if (throwOnError) throw new InvalidOperationException(result.Error);
			return new VariableInfo
			{
				Name = null!,
				Value = result.Error,
				Type = null,
				PresentationHint = new VariablePresentationHint { Attributes = AttributesValue.FailedEvaluation },
				VariablesReference = 0
			};
		}
		if (assignmentTarget is not null) return new VariableInfo { Name = null!, Value = "", Type = null, VariablesReference = 0 };
		// ',raw' leaves out DebuggerDisplay and ToString for this value, which the async local tells the formatting below
		if (specifiers.Raw) RawFormatSpecifier.Value = true;
		var (friendlyTypeName, value, debuggerProxyTypeName, resultIsError) = await GetValueForCorDebugValueAsync(result.Value!, threadId, frameStackDepth, escapeStringValue: specifiers.NoQuotes is false);
		VariablePresentationHint? variablePresentationHint = resultIsError ? new VariablePresentationHint { Attributes = AttributesValue.FailedEvaluation } : null;
		var variablesReference = GetVariablesReference(result.Value!, friendlyTypeName, threadId, frameStackDepth, debuggerProxyTypeName, specifiers);
		var hex = specifiers.ShowsHex(hexByDefault);
		if (hex)
		{
			value = FormatSpecifiers.ToHex(value, friendlyTypeName, specifiers.UpperHex);
			if (variablesReference is not 0 && specifiers.Hex) _variableManager.Update(variablesReference, r => r with { Hex = true, UpperHex = specifiers.UpperHex });
		}
		var variableInfo = new VariableInfo
		{
			Name = null!,
			Value = value,
			Type = friendlyTypeName,
			PresentationHint = variablePresentationHint,
			VariablesReference = variablesReference,
			MemoryReference = GetMemoryReference(result.Value!)
		};
		if (variablesReference != 0) result.RelinquishResultHandleOwnership();
		return variableInfo;
	}

	/// <summary>
	/// Terminate the debugged process
	/// </summary>
	public void Terminate()
	{
		_logger?.Invoke("Terminate");
		if (CorProcess is not null && IsDump is false)
		{
			try
			{
				// CORDBG_E_PROCESS_NOT_SYNCHRONIZED is thrown if attempting to terminate a running process. We need to stop it first.
				if (CorProcess.TryIsRunning(out var isRunning) is Cor.S_OK && isRunning)
				{
					var stopResult = CorProcess.TryStop(0);
					if (stopResult is not (Cor.S_OK or Cor.CORDBG_E_PROCESS_TERMINATED)) _logger?.Invoke($"Error stopping process before terminating it: {stopResult}");
				}
				if (_session is SessionState.Debugging { InProcessProgram: { } program }) program.Kill();
				else CorProcess.Terminate(0);
			}
			catch (Exception ex)
			{
				_logger?.Invoke($"Error terminating process: {ex.Message}");
			}
			if (_native is not null) KillNativeProgram();
		}
		Dispose();
	}

	/// <summary>
	/// Disconnect from the debuggee and Dispose
	/// </summary>
	public void Disconnect(bool terminateDebuggee)
	{
		_logger?.Invoke($"Disconnect (terminate: {terminateDebuggee})");
		if (terminateDebuggee is false && _native is not null)
		{
			// The runtime's interface cannot leave a program whose native code it debugs
			OnImportantOutput?.Invoke("The program ends with the debug session, as its native code is debugged too.\n");
			terminateDebuggee = true;
		}

		if (terminateDebuggee)
		{
			Terminate();
		}
		else
		{
			if (CorProcess is { } process && process.TryIsRunning(out var isRunning) is Cor.S_OK && isRunning)
			{
				var hResult = process.TryStop(0);
				if (hResult is not (Cor.S_OK or Cor.CORDBG_E_PROCESS_TERMINATED)) _logger?.Invoke($"Error stopping process during disconnect: {hResult}");
			}
			Dispose();
		}
	}

	public async Task<ExceptionInfo> ExceptionInfo(ThreadId threadId)
	{
		_logger?.Invoke($"ExceptionInfo for thread {threadId.Value}");
		if (_nativeException is { } nativeException && nativeException.ThreadId == threadId.Value) return DescribeNativeException(nativeException);
		var thread = GetThread(threadId);
		if (thread.TryGetCurrentException(out var currentException) is not Cor.S_OK)
		{
			_logger?.Invoke("No current exception");
			throw new InvalidOperationException("No current exception on thread");
		}

		var frameStackDepth = new FrameStackDepth(0);
		var details = await GetExceptionDetails(currentException, 0);

		var description = $"Exception thrown: '{details.FullTypeName}' in {details.Source}.dll: '{details.Message}'";
		if (details.InnerException is [var firstInner])
		{
			var innermost = firstInner;
			while (innermost.InnerException is [var next]) innermost = next;
			description += $"\n Inner exceptions found, see $exception in variables window for more details.\n Innermost exception \t {innermost.FullTypeName} : {innermost.Message}";
		}

		var exceptionInfo = new ExceptionInfo
		{
			ExceptionId = $"CLR/{details.FullTypeName}",
			Description = description,
			BreakMode = _exceptionBreakModes.GetValueOrDefault(threadId, SharpDbgExceptionBreakMode.Unknown),
			Code = 0,
			Details = details
		};
		return exceptionInfo;

		async Task<ExceptionInfo.ExceptionDetails> GetExceptionDetails(ICorDebugValue exception, int depth)
		{
			var (friendlyTypeName, _, _, _) = await GetValueForCorDebugValueAsync(exception, threadId, frameStackDepth, false);

			var hResult = await GetExceptionPropertyValue(exception, "HResult");
			var source = await GetExceptionPropertyValue(exception, "Source");
			var message = await GetExceptionPropertyValue(exception, "Message");
			var stackTrace = await GetExceptionPropertyValue(exception, "StackTrace");

			var lastDot = -1;
			var genericDepth = 0;
			for (var i = 0; i < friendlyTypeName.Length; i++)
			{
				switch (friendlyTypeName[i])
				{
					case '<': genericDepth++; break;
					case '>': genericDepth--; break;
					case '.' when genericDepth is 0: lastDot = i; break;
				}
			}
			var exceptionTypeNameNoNamespace = lastDot is not -1
				? friendlyTypeName[(lastDot + 1)..]
				: friendlyTypeName;

			// Each level nests the next, as ExceptionDetails is recursive. The depth limit guards against a chain made cyclic via reflection
			List<ExceptionInfo.ExceptionDetails> innerException = [];
			if (depth < MaxInnerExceptionDepth)
			{
				ICorDebugValue? innerValue = null;
				try
				{
					innerValue = await GetExceptionProperty(exception, "InnerException");
				}
				catch (EvalException ex)
				{
					_logger?.Invoke($"Exception property 'InnerException' could not be read: {ex.Message}");
				}
				try
				{
					if (innerValue is not null and not ICorDebugReferenceValue { IsNull: true }) innerException.Add(await GetExceptionDetails(innerValue, depth + 1));
				}
				finally
				{
					if (innerValue is ICorDebugHandleValue handle) handle.TryDispose();
				}
			}

			return new ExceptionInfo.ExceptionDetails
			{
				Message = message,
				TypeName = exceptionTypeNameNoNamespace,
				FullTypeName = friendlyTypeName,
				EvaluateName = "$exception",
				StackTrace = stackTrace,
				InnerException = innerException,
				FormattedDescription = $"**{friendlyTypeName}:** '{message}'",
				HResult = int.TryParse(hResult, out var parsedHResult) ? parsedHResult : 0,
				Source = source
			};
		}

		async Task<ICorDebugValue> GetExceptionProperty(ICorDebugValue exception, string propertyName)
		{
			if (IsDump) return GetExceptionFieldOfDump(exception, propertyName) ?? throw new EvalException(DumpCannotRunMessage);
			return await exception.GetPropertyValue(ProcessRuntimeEventsUntilEvalEvent, EvalStatus, (ICorDebugILFrame)thread.ActiveFrame, propertyName)
				?? throw new InvalidOperationException($"Exception property '{propertyName}' returned no value");
		}

		// A getter that throws (an overridden Message, say) must not fail the whole request: that one detail says why instead
		async Task<string> GetExceptionPropertyValue(ICorDebugValue exception, string propertyName)
		{
			ICorDebugValue propertyValue;
			try
			{
				propertyValue = await GetExceptionProperty(exception, propertyName);
			}
			catch (EvalException ex)
			{
				_logger?.Invoke($"Exception property '{propertyName}' could not be read: {ex.Message}");
				const string threwPrefix = "Evaluation threw ";
				return ex.Message.StartsWith(threwPrefix, StringComparison.Ordinal)
					? $"<{propertyName} threw {ex.Message[threwPrefix.Length..]}>"
					: $"<{propertyName} could not be read: {ex.Message}>";
			}
			try
			{
				var (typeName, value, _, _) = await GetValueForCorDebugValueAsync(propertyValue, threadId, frameStackDepth, false);
				// When the getter throws, the evaluation hands back the exception it threw instead of the property's value
				var isThrownException = propertyName is not "HResult"
					&& propertyValue.UnwrapDebugValue() is not ICorDebugStringValue
					&& propertyValue is not ICorDebugReferenceValue { IsNull: true };
				return isThrownException ? $"<{propertyName} threw {typeName}>" : value;
			}
			finally
			{
				if (propertyValue is ICorDebugHandleValue handle) handle.TryDispose();
			}
		}
	}

	private const int MaxInnerExceptionDepth = 20;

	public void SetExceptionBreakpoints(IReadOnlyList<SharpDbgExceptionBreakpointRequest> breakpoints)
	{
		_exceptionBreakpoints = breakpoints.ToArray();
	}
}
