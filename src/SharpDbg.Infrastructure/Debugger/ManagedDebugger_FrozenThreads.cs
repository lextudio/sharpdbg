using Ardalis.GuardClauses;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Threads the user has frozen: they stay suspended while the others run, until they are thawed
/// </summary>
public partial class ManagedDebugger
{
	private readonly SortedSet<int> _frozenThreads = [];
	// The runtime's thread states are set on the next continue, as evaluations in this stop set their own
	private bool _frozenThreadsChanged;

	/// <returns>Every frozen thread</returns>
	public IReadOnlyList<int> SetThreadsFrozen(IReadOnlyCollection<int> threadIds, bool frozen)
	{
		if (_run is not RunState.Stopped) throw new InvalidOperationException("Threads can only be frozen and thawed while the debuggee is stopped");
		foreach (var threadId in threadIds)
		{
			if (_threads.ContainsKey(threadId) is false) throw new ArgumentException($"Thread {threadId} does not exist");
		}
		foreach (var threadId in threadIds) _frozenThreadsChanged |= frozen ? _frozenThreads.Add(threadId) : _frozenThreads.Remove(threadId);
		return _frozenThreads.ToList();
	}

	private void ThrowIfFrozen(int threadId)
	{
		if (_frozenThreads.Contains(threadId)) throw new InvalidOperationException($"Thread {threadId} is frozen: thaw it to run it");
	}

	/// <summary>Let every thread run that is not frozen</summary>
	private void RunAllThreads()
	{
		Guard.Against.Null(CorProcess);
		var result = CorProcess.TrySetAllThreadsDebugState(CorDebugThreadState.THREAD_RUN, null!);
		if (result is not Cor.S_OK) _logger?.Invoke($"Unable to let the threads run: {result}");
		foreach (var threadId in _frozenThreads)
		{
			result = TryGetThread(threadId)?.TrySetDebugState(CorDebugThreadState.THREAD_SUSPEND) ?? Cor.S_OK;
			if (result is not Cor.S_OK) _logger?.Invoke($"Unable to keep thread {threadId} frozen: {result}");
		}
		_frozenThreadsChanged = false;
	}
}
