using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Breakpoints;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	// The keys of the breakpoints hit in this session. By key, as the client sends a file's breakpoints anew with every change
	private readonly HashSet<string> _hitBreakpointKeys = [];

	/// <returns>Whether the breakpoint is active: the one it waits for was hit, and it is for this thread and process</returns>
	private bool IsActiveFor(ICorDebugThread corThread, BreakpointInfo breakpoint) => IsActiveFor(corThread.Id, corThread, breakpoint);

	/// <param name="corThread">Null for a thread that never ran managed code</param>
	private bool IsActiveFor(int threadId, ICorDebugThread? corThread, BreakpointInfo breakpoint)
	{
		if (breakpoint.WaitFor is { } key && _hitBreakpointKeys.Contains(key) is false) return false;
		return breakpoint.Filter is not { } filter || filter.Matches(name => name switch
		{
			"ThreadId" => threadId.ToString(),
			"ThreadName" => corThread?.GetThreadNameOrNull(),
			"ProcessId" => CorProcess!.Id.ToString(),
			"ProcessName" => Path.GetFileName(_debuggeeProcessPath ??= GetDebuggeeProcessPath()),
			"MachineName" => Environment.MachineName,
			_ => null
		});
	}

	/// <summary>A breakpoint the client sent again unchanged goes on counting</summary>
	private static void KeepCounts(IEnumerable<SourceBreakpoint> previous, SourceBreakpoint breakpoint)
	{
		if (breakpoint.Key is null || previous.FirstOrDefault(old => old.Key == breakpoint.Key) is not { } same) return;
		breakpoint.SnapshotCount = same.SnapshotCount;
		if (same.Condition == breakpoint.Condition && same.HitCondition == breakpoint.HitCondition && same.Filter?.Text == breakpoint.Filter?.Text && same.WaitFor == breakpoint.WaitFor)
			breakpoint.HitCount = same.HitCount;
	}

	private string? GetModuleName(ICorDebugFrame? frame)
	{
		try
		{
			return frame is not null && _modules.TryGetValue(frame.Function.Module.BaseAddress, out var module) ? module.ModuleName : null;
		}
		catch
		{
			return null;
		}
	}

	private bool IsExceptionDispatch(ICorDebugILFrame frame)
		=> GetModuleName(frame) is "System.Private.CoreLib.dll" && GetLogpointMethodName(frame, MethodNameStyle.Qualified).StartsWith("System.Runtime.EH.", StringComparison.Ordinal);

	/// <summary>The file name of the module that throws the exception, whose frame is still on the stack. The frame of the runtime's event
	/// is no help: an exception of external code is first reported where it reaches the user's code</summary>
	/// <returns>null when it is unknown, or no exception breakpoint asks for it</returns>
	private string? GetThrowingModule(ICorDebugThread corThread)
	{
		if (_exceptionBreakpoints.All(breakpoint => breakpoint.Modules is null)) return null;
		try
		{
			// Since .NET 9 the runtime's managed exception handling runs above the code that threw
			return GetModuleName(EnumerateFramesForThread(corThread).OfType<ICorDebugILFrame>().FirstOrDefault(frame => IsExceptionDispatch(frame) is false));
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Failed to get the module that throws: {ex.Message}");
			return null;
		}
	}
}
