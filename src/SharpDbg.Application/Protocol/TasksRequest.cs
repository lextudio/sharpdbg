using System.Text.Json.Serialization;
using SharpDbg.DapProtocol;

namespace SharpDbg.Application.Protocol;

/// <summary>
/// SharpDbg-specific request for the program's tasks that have not finished, for a Tasks window. Only while the debuggee is stopped.
/// Announced by the capability <c>supportsTasks</c>.
/// </summary>
public sealed record TasksArguments : IDapRequest<TasksResponse>, IDapNamedMessage
{
	public const string CommandName = "tasks";
	static string IDapNamedMessage.MessageName => CommandName;
	string IDapRequest.Command => CommandName;
}

public sealed record TasksResponse
{
	[JsonPropertyName("tasks")]
	public IReadOnlyList<TaskItem> Tasks { get; init; } = [];
}

public sealed record TaskItem
{
	/// <summary>The task's Task.Id; absent while the program has not asked for it</summary>
	[JsonPropertyName("id")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? Id { get; init; }

	/// <summary>active, awaiting or scheduled</summary>
	[JsonPropertyName("status")]
	public required string Status { get; init; }

	/// <summary>The async method, or the method of the task's delegate</summary>
	[JsonPropertyName("name")]
	public required string Name { get; init; }

	/// <summary>The thread that runs an active task</summary>
	[JsonPropertyName("threadId")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? ThreadId { get; init; }

	/// <summary>Where an active task runs, or where an async method waits</summary>
	[JsonPropertyName("source")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public Source? Source { get; init; }

	[JsonPropertyName("line")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? Line { get; init; }

	[JsonPropertyName("column")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? Column { get; init; }
	/// <summary>An awaiting async method's logical stack, the innermost first: the method at its await, then the async methods that wait for it</summary>
	[JsonPropertyName("frames")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public IReadOnlyList<TaskFrame>? Frames { get; init; }

	/// <summary>Another listed task's stack already holds this task's method, as one of the async methods that wait for it</summary>
	[JsonPropertyName("awaited")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool Awaited { get; init; }
}

public sealed record TaskFrame
{
	/// <summary>The method, as a stack frame names it</summary>
	[JsonPropertyName("name")]
	public required string Name { get; init; }

	[JsonPropertyName("source")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public Source? Source { get; init; }

	[JsonPropertyName("line")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? Line { get; init; }

	[JsonPropertyName("column")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? Column { get; init; }
}
