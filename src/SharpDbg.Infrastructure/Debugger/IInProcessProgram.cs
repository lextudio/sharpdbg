using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Models;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// A program in a CoreCLR runtime of its own inside the debugger's process, for a system that starts no other processes (iPadOS). A stop
/// suspends the threads of that runtime only. The runtime runs already, and the program waits for <see cref="Start"/>
/// </summary>
public interface IInProcessProgram
{
	ICorDebug CreateCorDebug();

	/// <summary>Called once the debugger is attached</summary>
	void Start();

	/// <summary>Ends the program. Its threads may be suspended until this returns, so it must not wait for them</summary>
	void Kill();

	/// <summary>
	/// A thread that runs during an evaluation beside the evaluating one, asked for at each evaluation. On Android the main thread must handle the
	/// messages of the system before the program can stay stopped
	/// </summary>
	int? ThreadBesideEvaluation => null;

	/// <summary>The exit code, after everything the program has printed</summary>
	Task<int> Exit { get; }
}

/// <param name="output">Takes what the program prints, and whether it is an error</param>
public delegate IInProcessProgram InProcessLauncher(LaunchInfo launchInfo, Action<string, bool> output);
