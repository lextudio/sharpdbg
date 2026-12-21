using System.Diagnostics;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Breakpoints;
using SharpDbg.Infrastructure.Debugger.Models.Response;

namespace SharpDbg.Infrastructure.Debugger;

public record SnapshotInfo(int BreakpointId, int HitCount, int ThreadId, string? ThreadName, IReadOnlyList<StackFrameInfo> Frames, IReadOnlyList<SnapshotVariableInfo> Variables);

/// <param name="Members">null when the value has none</param>
/// <param name="IsIncomplete">Whether members were left out</param>
public record SnapshotVariableInfo(VariableInfo Variable, IReadOnlyList<SnapshotVariableInfo>? Members, bool IsIncomplete);

public partial class ManagedDebugger
{
	private const int SnapshotFrames = 20;
	private const int SnapshotMembers = 50;
	private const int SnapshotDepth = 2;
	// The debuggee waits meanwhile
	private static readonly TimeSpan SnapshotTime = TimeSpan.FromSeconds(1);

	/// <summary>A breakpoint with a snapshot was hit; the debuggee is about to continue</summary>
	public event Action<SnapshotInfo>? OnSnapshotTaken;

	private async Task TakeSnapshot(ICorDebugThread corThread, BreakpointInfo breakpoint)
	{
		try
		{
			var watch = Stopwatch.StartNew();
			var threadId = corThread.Id;
			var threadName = corThread.GetThreadNameOrNull();
			var frames = GetStackTrace(threadId, levels: SnapshotFrames);
			var variables = new List<SnapshotVariableInfo>();
			// Not the registers or the last step's return values
			var scope = frames.Count is 0 ? null : GetScopes(frames[0].Id).FirstOrDefault(scope => scope.IsReturnValue is false);
			if (scope is not null)
			{
				foreach (var variable in await GetVariables(scope.VariablesReference)) variables.Add(await TakeVariable(variable, SnapshotDepth, watch));
			}
			OnSnapshotTaken?.Invoke(new SnapshotInfo(breakpoint.Id, breakpoint.HitCount, threadId, threadName, frames, variables));
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Failed to take a snapshot: {ex}");
			OnImportantOutput?.Invoke($"Unable to take a snapshot: {ex.Message}\n");
		}
	}

	private async Task<SnapshotVariableInfo> TakeVariable(VariableInfo variable, int depth, Stopwatch watch)
	{
		if (variable.VariablesReference is 0) return new SnapshotVariableInfo(variable, null, false);
		// The results of an enumerable are only there once the debuggee has enumerated it, which the user has to ask for
		var isUnenumerated = _variableManager.GetReference(variable.VariablesReference) is { ReferenceKind: StoredReferenceKind.EnumerableResults };
		if (depth is 0 || isUnenumerated || watch.Elapsed > SnapshotTime) return new SnapshotVariableInfo(variable, null, true);
		List<VariableInfo> members;
		try
		{
			members = await GetVariables(variable.VariablesReference);
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Failed to take the members of '{variable.Name}': {ex.Message}");
			return new SnapshotVariableInfo(variable, null, true);
		}
		var taken = new List<SnapshotVariableInfo>();
		foreach (var member in members.Take(SnapshotMembers)) taken.Add(await TakeVariable(member, depth - 1, watch));
		return new SnapshotVariableInfo(variable, taken, members.Count > SnapshotMembers);
	}
}
