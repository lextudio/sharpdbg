using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>A task of the program that has not finished, for a client's Tasks window</summary>
/// <param name="Id">The task's Task.Id, or null while nothing has asked for it</param>
/// <param name="Status">active (a thread runs it), awaiting (an async method waits at an await) or scheduled (not started yet)</param>
/// <param name="Name">The async method, or the method of the task's delegate</param>
/// <param name="ThreadId">The thread that runs an active task</param>
/// <param name="Location">Where an active task runs, or where an async method waits</param>
/// <param name="Frames">
/// An awaiting async method's logical stack, the innermost first: the method at its await, then the async methods that wait for it.
/// Null for other tasks: an active task's stack is its thread's
/// </param>
/// <param name="Awaited">Another listed task's stack holds this task's method, as one of the async methods that wait for it</param>
public sealed record DebuggeeTask(int? Id, string Status, string Name, int? ThreadId, (string FilePath, int Line, int Column)? Location,
	IReadOnlyList<DebuggeeTaskFrame>? Frames = null, bool Awaited = false);

/// <summary>A call of an awaiting task's logical stack</summary>
/// <param name="Name">The method, as a stack frame names it</param>
/// <param name="Location">Where it waits</param>
public sealed record DebuggeeTaskFrame(string Name, (string FilePath, int Line, int Column)? Location);

public partial class ManagedDebugger
{
	private const int TaskCompletedFlags = 0x1000000 | 0x200000 | 0x400000; // TASK_STATE_RAN_TO_COMPLETION, _FAULTED, _CANCELED
	private const int TaskStartedFlag = 0x10000; // TASK_STATE_STARTED
	private const string TaskTypeName = "System.Threading.Tasks.Task";

	/// <summary>
	/// The program's tasks that have not finished: the async methods that have awaited (an async method has no task before its first
	/// await that yields) and the tasks of a delegate, as Task.Run starts. Read from the GC heap, so it needs a stop.
	/// The methods of runtime-async (.NET 11) have no task of their own and are not listed
	/// </summary>
	public IReadOnlyList<DebuggeeTask> GetTasks()
	{
		if (_run is not RunState.Stopped) throw new InvalidOperationException("The tasks can only be read while the debuggee is stopped");
		if (CorProcess is not ICorDebugProcess5 heap) return [];

		var running = RunningStateMachines();
		var currentTasks = CurrentTasks();
		var isTask = new Dictionary<(ulong, ulong), bool>();
		var tasks = new List<(DebuggeeTask Task, CORDB_ADDRESS? StateMachine, IReadOnlyList<CORDB_ADDRESS> Callers)>();
		foreach (var heapObject in heap.EnumerateHeap())
		{
			var typeKey = (heapObject.type.token1, heapObject.type.token2);
			if (isTask.TryGetValue(typeKey, out var taskType) is false)
			{
				try { taskType = DerivesFromTask(heap.GetTypeForTypeID(heapObject.type)); }
				catch { taskType = false; }
				isTask[typeKey] = taskType;
			}
			if (taskType is false) continue;
			try
			{
				if (ReadTask(heap.GetObject(heapObject.address), heapObject.address, running, currentTasks) is { } task) tasks.Add(task);
			}
			catch (Exception ex)
			{
				_logger?.Invoke($"The task at 0x{heapObject.address.Value:X} could not be read: {ex.Message}");
			}
		}
		// A task that another one's chain already shows, as one of the methods waiting for it
		var waiting = tasks.SelectMany(task => task.Callers).ToHashSet();
		return tasks.Select(task => task.StateMachine is { } key && waiting.Contains(key) ? task.Task with { Awaited = true } : task.Task).ToList();
	}

	private (DebuggeeTask Task, CORDB_ADDRESS? StateMachine, IReadOnlyList<CORDB_ADDRESS> Callers)? ReadTask(ICorDebugObjectValue task, CORDB_ADDRESS address, Dictionary<CORDB_ADDRESS, (int ThreadId, ICorDebugILFrame Frame)> running,
		Dictionary<CORDB_ADDRESS, int> currentTasks)
	{
		var flags = ReadInt32Field(task, "m_stateFlags") ?? 0;
		if ((flags & TaskCompletedFlags) != 0) return null;
		var id = ReadInt32Field(task, "m_taskId") is { } taskId and not 0 ? taskId : (int?)null;

		// An async method's box holds its state machine
		if (GetInstanceFieldValue(task, "StateMachine") is { } stateMachine && CreateSyntheticAsyncCallerFrame(stateMachine) is { } method)
		{
			var name = GetMethodFormattedName(method.Module, method.KickoffMethodToken, stateMachine.UnwrapDebugValueToObjectOrNull()?.ExactType.TypeParameters, MethodNameStyle.Qualified);
			var key = ValueAddress(stateMachine);
			var callers = GetAsyncCallers(stateMachine).ToList();
			var callerKeys = callers.Select(caller => caller.StateMachine is { } value ? ValueAddress(value) : null).OfType<CORDB_ADDRESS>().ToList();
			if (key is { } stateMachineAddress && running.TryGetValue(stateMachineAddress, out var run))
				return (new DebuggeeTask(id, "active", name, run.ThreadId, InnermostLocation(run.ThreadId, frame => IsSameFunction(frame, run.Frame))), key, callerKeys);
			var location = AwaitLocation(method);
			var frames = new[] { new DebuggeeTaskFrame(method.Name, location) }.Concat(callers.Select(caller => new DebuggeeTaskFrame(caller.Name, AwaitLocation(caller)))).ToList();
			return (new DebuggeeTask(id, "awaiting", name, null, location, frames), key, callerKeys);
		}

		if (GetInstanceFieldValue(task, "m_action")?.UnwrapDebugValue() is not ICorDebugDelegateObjectValue action) return null;
		var function = action.Function;
		if (_modules.TryGetValue(function.Module.BaseAddress, out var module) is false) return null;
		var delegateName = GetMethodFormattedName(module, (int)function.Token, null, MethodNameStyle.Qualified);
		if (currentTasks.TryGetValue(address, out var threadId))
			return (new DebuggeeTask(id, "active", delegateName, threadId, InnermostLocation(threadId, frame => IsSameFunction(frame, function))), null, []);
		return (flags & TaskStartedFlag) != 0 ? (new DebuggeeTask(id, "scheduled", delegateName, null, null), null, []) : null;
	}

	/// <summary>The state machines whose MoveNext a thread runs, by the address of the state machine, with the innermost such frame</summary>
	private Dictionary<CORDB_ADDRESS, (int ThreadId, ICorDebugILFrame Frame)> RunningStateMachines()
	{
		var running = new Dictionary<CORDB_ADDRESS, (int, ICorDebugILFrame)>();
		foreach (var (threadId, threadInfo) in _threads)
		{
			try
			{
				foreach (var frame in EnumerateFramesForThread(threadInfo.Thread).OfType<ICorDebugILFrame>())
				{
					var function = frame.Function;
					if (_modules.TryGetValue(function.Module.BaseAddress, out var module) is false
					    || module.MetadataReader.GetStateMachineKickoffMethodToken((int)function.Token) is null) continue;
					if (frame.TryGetArgument(0, out var self) is Cor.S_OK && ValueAddress(self) is { } key) running.TryAdd(key, (threadId, frame));
				}
			}
			catch (Exception ex)
			{
				_logger?.Invoke($"The frames of thread {threadId} could not be read for its tasks: {ex.Message}");
			}
		}
		return running;
	}

	/// <summary>The task each thread runs (Task.t_currentTask), by the task's address</summary>
	private Dictionary<CORDB_ADDRESS, int> CurrentTasks()
	{
		var current = new Dictionary<CORDB_ADDRESS, int>();
		var coreLib = _modules.Values.FirstOrDefault(module => module.ModuleName.Equals("System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase))?.Module;
		if (coreLib is null) return current;
		var metadata = coreLib.GetMetaDataInterface<IMetaDataImport>();
		if (metadata.FindTypeDefByNameOrNull(TaskTypeName, mdToken.Nil) is not { } taskType) return current;
		var field = metadata.EnumFieldsWithName(taskType, "t_currentTask").FirstOrDefault();
		if (field.IsNil) return current;
		var taskClass = coreLib.GetClassFromToken(taskType);
		foreach (var (threadId, threadInfo) in _threads)
		{
			try
			{
				// A thread static is read through a frame of its thread
				var frame = EnumerateFramesForThread(threadInfo.Thread).FirstOrDefault();
				if (frame is null || taskClass.TryGetStaticFieldValue(field, frame, out var value) is not Cor.S_OK) continue;
				if (value is ICorDebugReferenceValue { IsNull: false } reference) current.TryAdd(reference.Value, threadId);
			}
			catch (Exception ex)
			{
				_logger?.Invoke($"The current task of thread {threadId} could not be read: {ex.Message}");
			}
		}
		return current;
	}

	private static bool DerivesFromTask(ICorDebugType type)
	{
		for (var current = type; current is not null; current = current.Base)
		{
			if (current.Type is not (CorElementType.CLASS or CorElementType.GENERICINST)) return false;
			var @class = current.Class;
			var metadata = @class.Module.GetMetaDataInterface<IMetaDataImport>();
			if (metadata.GetTypeDefProps(@class.Token).szTypeDef == TaskTypeName) return true;
		}
		return false;
	}

	/// <summary>Where a value lives: the object a reference points to, or the place of a value inside its object</summary>
	private static CORDB_ADDRESS? ValueAddress(ICorDebugValue value)
	{
		if (value is ICorDebugReferenceValue reference) return reference.IsNull ? null : reference.Value;
		return value.Address;
	}

	/// <summary>Where an async method waits: the await of its state</summary>
	private static (string, int, int)? AwaitLocation(SyntheticAsyncCallerFrame method)
	{
		var module = method.Module;
		if (module.MetadataReader.HasSymbols is false || method.StateMachine?.UnwrapDebugValueToObjectOrNull() is not { } stateMachine) return null;
		var state = ReadInt32Field(stateMachine, "<>1__state") ?? ReadInt32Field(stateMachine, "$State");
		var steppingInfo = module.MetadataReader.GetAsyncMethodSteppingInfo(method.MoveNextToken);
		if (state is null || state < 0 || steppingInfo is null || state >= steppingInfo.AwaitInfos.Count) return null;
		var source = module.MetadataReader.GetSourceLocationForOffset(method.MoveNextToken, checked((int)steppingInfo.AwaitInfos[state.Value].YieldOffset));
		return source is { } s ? (s.sourceFilePath, s.startLine, s.startColumn) : null;
	}

	private static bool IsSameFunction(ICorDebugILFrame frame, ICorDebugILFrame other) => IsSameFunction(frame, other.Function);

	private static bool IsSameFunction(ICorDebugILFrame frame, ICorDebugFunction function)
	{
		var frameFunction = frame.Function;
		return frameFunction.Token == function.Token && frameFunction.Module.BaseAddress == function.Module.BaseAddress;
	}

	/// <summary>Where an active task runs: the innermost frame of its thread that has source, down to the task's own frame</summary>
	private (string, int, int)? InnermostLocation(int threadId, Func<ICorDebugILFrame, bool> isTaskFrame)
	{
		if (TryGetThread(threadId) is not { } thread) return null;
		ICorDebugFrame? above = null;
		foreach (var physicalFrame in EnumerateFramesForThread(thread))
		{
			var called = above;
			above = physicalFrame;
			if (physicalFrame is not ICorDebugILFrame frame) continue;
			if (GetSourceInfoAtFrame(frame, false, called) is { } source) return (source.FilePath, source.StartLine, source.StartColumn);
			if (isTaskFrame(frame)) return null;
		}
		return null;
	}
}
