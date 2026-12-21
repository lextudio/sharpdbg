using System.Text.Json.Serialization;
using SharpDbg.DapProtocol;

namespace SharpDbg.Application.Protocol;

/// <summary>
/// SharpDbg-specific event: a source breakpoint set with <c>snapshot: true</c> was hit. The debuggee runs on, so the event holds what
/// the client would otherwise have to ask for. None of it can be asked about again.
/// </summary>
public sealed record SnapshotTakenEvent : IDapEvent, IDapNamedMessage
{
	public const string EventName = "snapshotTaken";
	static string IDapNamedMessage.MessageName => EventName;
	string IDapEvent.Event => EventName;

	[JsonPropertyName("breakpointId")]
	public int BreakpointId { get; init; }

	[JsonPropertyName("hitCount")]
	public int HitCount { get; init; }

	[JsonPropertyName("threadId")]
	public int ThreadId { get; init; }

	[JsonPropertyName("threadName")]
	public string? ThreadName { get; init; }

	/// <summary>The top frames of the thread. The first is the breakpoint's.</summary>
	[JsonPropertyName("stackFrames")]
	public IReadOnlyList<SnapshotFrame> StackFrames { get; init; } = [];

	/// <summary>The locals and arguments of the first frame.</summary>
	[JsonPropertyName("variables")]
	public IReadOnlyList<SnapshotVariable> Variables { get; init; } = [];

	/// <summary>The results of the breakpoint's <c>snapshotExpressions</c>, each named by its expression.</summary>
	[JsonPropertyName("expressions")]
	public IReadOnlyList<SnapshotVariable> Expressions { get; init; } = [];
}

public sealed record SnapshotFrame
{
	[JsonPropertyName("name")]
	public string Name { get; init; } = "";

	[JsonPropertyName("path")]
	public string? Path { get; init; }

	[JsonPropertyName("line")]
	public int Line { get; init; }
}

public sealed record SnapshotVariable
{
	[JsonPropertyName("name")]
	public string Name { get; init; } = "";

	[JsonPropertyName("value")]
	public string Value { get; init; } = "";

	[JsonPropertyName("type")]
	public string? Type { get; init; }

	/// <summary>The members, as far as they were taken; null when the value has none.</summary>
	[JsonPropertyName("variables")]
	public IReadOnlyList<SnapshotVariable>? Variables { get; init; }

	/// <summary>Not all members were taken: there are too many, they are too deep, or the snapshot took too long.</summary>
	[JsonPropertyName("incomplete")]
	public bool Incomplete { get; init; }
}
