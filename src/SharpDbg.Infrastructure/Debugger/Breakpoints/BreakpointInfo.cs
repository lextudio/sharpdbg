using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger.Breakpoints;

/// <summary>
/// A user breakpoint: a <see cref="SourceBreakpoint"/> on a line, a <see cref="FunctionBreakpoint"/> on every method matching a name,
/// or an <see cref="AddressBreakpoint"/> on a machine instruction
/// </summary>
public closed class BreakpointInfo
{
	public const string NotProcessedMessage = "Breakpoint has not been processed by the debugger.";

	public required int Id { get; init; }

	public BreakpointBinding Binding
	{
		get;
		set
		{
			if (field is BreakpointBinding.Rejected) throw new InvalidOperationException($"Breakpoint {Id} was rejected, so it cannot change state");
			if (value is BreakpointBinding.SourceBound or BreakpointBinding.NativeBound && this is not SourceBreakpoint || value is BreakpointBinding.FunctionBound && this is not FunctionBreakpoint
			    || value is BreakpointBinding.AddressBound && this is not AddressBreakpoint)
				throw new InvalidOperationException($"Breakpoint {Id}, a {GetType().Name}, cannot be bound as {value.GetType().Name}");
			field = value;
		}
	} = new BreakpointBinding.Unbound(NotProcessedMessage);

	public bool Verified => Binding is BreakpointBinding.SourceBound or BreakpointBinding.NativeBound or BreakpointBinding.FunctionBound or BreakpointBinding.AddressBound;

	public string? Message => Binding switch
	{
		BreakpointBinding.Unbound unbound => unbound.Message,
		BreakpointBinding.Rejected rejected => rejected.Message,
		BreakpointBinding.SourceBound or BreakpointBinding.NativeBound or BreakpointBinding.FunctionBound or BreakpointBinding.AddressBound => null
	};

	public IEnumerable<ICorDebugFunctionBreakpoint> CorBreakpoints => Binding switch
	{
		BreakpointBinding.SourceBound bound => [bound.CorBreakpoint, .. bound.AlsoBound.Select(also => also.CorBreakpoint)],
		BreakpointBinding.FunctionBound bound => bound.Bindings.Select(binding => binding.CorBreakpoint),
		BreakpointBinding.AddressBound bound => [bound.CorBreakpoint],
		BreakpointBinding.Unbound or BreakpointBinding.Rejected or BreakpointBinding.NativeBound => []
	};

	/// <summary>Conditional expression to evaluate when breakpoint is hit</summary>
	public string? Condition { get; init; }

	public HitCondition? HitCondition { get; init; }

	/// <summary>The threads and processes it is for</summary>
	public BreakpointFilter? Filter { get; init; }

	/// <summary>The client's name for the breakpoint, which stays the same when it sends the breakpoint again</summary>
	public string? Key { get; init; }

	/// <summary>The <see cref="Key"/> of the breakpoint that has to be hit before this one is active</summary>
	public string? WaitFor { get; init; }

	/// <summary>How many snapshots it has taken</summary>
	public int SnapshotCount { get; set; }

	public BreakpointAction Action { get; init; } = BreakpointAction.Stop.Instance;

	/// <summary>Current hit count for this breakpoint</summary>
	public int HitCount { get; set; }
}

/// <summary>A breakpoint on a line (and optionally column) in a source file</summary>
public sealed class SourceBreakpoint : BreakpointInfo
{
	public required string FilePath { get; init; }
	/// <summary>The line the client asked for, which binding resolves to the nearest line with code</summary>
	public required int RequestedLine { get; init; }
	public int? RequestedColumn { get; init; }

	// The resolved location once bound, otherwise the requested one
	public int Line => Binding switch
	{
		BreakpointBinding.SourceBound bound => bound.Resolved.StartLine,
		BreakpointBinding.NativeBound native => native.Line,
		_ => RequestedLine
	};
	public int? Column => Binding is BreakpointBinding.SourceBound bound ? bound.Resolved.StartColumn : RequestedColumn;
	public int? EndLine => Binding is BreakpointBinding.SourceBound bound ? bound.Resolved.EndLine : null;
	public int? EndColumn => Binding is BreakpointBinding.SourceBound bound ? bound.Resolved.EndColumn : null;
}

/// <summary>A breakpoint on every method matching a function name pattern</summary>
public sealed class FunctionBreakpoint : BreakpointInfo
{
	public required string FunctionName { get; init; }
}

/// <summary>A breakpoint on one machine instruction. The address is only valid for the code the runtime has there now</summary>
public sealed class AddressBreakpoint : BreakpointInfo
{
	public required ulong Address { get; init; }
	/// <summary>As the client sent it: a breakpoint it sends again unchanged is kept, with its hit count</summary>
	public required SharpDbgInstructionBreakpointRequest Request { get; init; }
}
