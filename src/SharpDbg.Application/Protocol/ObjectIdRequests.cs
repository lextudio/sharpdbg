using System.Text.Json.Serialization;
using SharpDbg.DapProtocol;

namespace SharpDbg.Application.Protocol;

/// <summary>
/// SharpDbg-specific request that gives an object a name, <c>$1</c>, <c>$2</c> and so on, which expressions can use wherever the
/// debuggee stops, for as long as the object lives. The object's value shows it as <c>{$1}</c>. Sent for an object that has one, it
/// answers with that one. Announced by the capability <c>supportsObjectIds</c>.
/// </summary>
public sealed record CreateObjectIdArguments : IDapRequest<ObjectIdResponse>, IDapNamedMessage
{
	public const string CommandName = "createObjectId";
	static string IDapNamedMessage.MessageName => CommandName;
	string IDapRequest.Command => CommandName;

	[JsonPropertyName("variablesReference")]
	public required int VariablesReference { get; init; }
}

/// <summary>SharpDbg-specific request that takes an object's name away again</summary>
public sealed record DeleteObjectIdArguments : IDapRequest<ObjectIdResponse>, IDapNamedMessage
{
	public const string CommandName = "deleteObjectId";
	static string IDapNamedMessage.MessageName => CommandName;
	string IDapRequest.Command => CommandName;

	[JsonPropertyName("variablesReference")]
	public required int VariablesReference { get; init; }
}

public sealed record ObjectIdResponse
{
	/// <summary>The object's name, including the dollar sign, or null when there was none to delete</summary>
	[JsonPropertyName("name")]
	public string? Name { get; init; }
}
