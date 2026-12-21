using System.Text.Json.Serialization;
using SharpDbg.DapProtocol;

namespace SharpDbg.Application.Protocol;

/// <summary>
/// SharpDbg-specific request that freezes threads, which stay suspended while the debuggee runs, or thaws them. Only while the debuggee
/// is stopped. Announced by the capability <c>supportsFreezeThreads</c>.
/// </summary>
public sealed record SetThreadsFrozenArguments : IDapRequest<SetThreadsFrozenResponse>, IDapNamedMessage
{
	public const string CommandName = "setThreadsFrozen";
	static string IDapNamedMessage.MessageName => CommandName;
	string IDapRequest.Command => CommandName;

	[JsonPropertyName("threadIds")]
	public required IReadOnlyList<int> ThreadIds { get; init; }

	[JsonPropertyName("frozen")]
	public required bool Frozen { get; init; }
}

public sealed record SetThreadsFrozenResponse
{
	/// <summary>Every thread that is now frozen</summary>
	[JsonPropertyName("frozenThreadIds")]
	public IReadOnlyList<int> FrozenThreadIds { get; init; } = [];
}
