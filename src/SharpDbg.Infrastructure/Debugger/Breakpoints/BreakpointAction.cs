namespace SharpDbg.Infrastructure.Debugger.Breakpoints;

/// <summary>
/// What a hit does once it passes the breakpoint's condition and hit condition
/// </summary>
public closed record BreakpointAction
{
	/// <summary>Stops the debuggee</summary>
	public sealed record Stop : BreakpointAction
	{
		public static Stop Instance { get; } = new();
	}

	/// <summary>A logpoint: logs the message and continues. Expressions in braces are evaluated, e.g. "x is {x}"</summary>
	public sealed record Log(string Message) : BreakpointAction;

	/// <summary>Reports the call stack and the variables, writes the message if there is one, and continues</summary>
	/// <param name="Limit">How many to take in a session; null for no limit</param>
	/// <param name="Expressions">Evaluated in the first frame for the snapshot</param>
	public sealed record Snapshot(string? Message, int? Limit = null, IReadOnlyList<string>? Expressions = null) : BreakpointAction;
}
