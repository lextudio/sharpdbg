namespace SharpDbg.Infrastructure.Debugger.Models.Response;

public class StackFrameInfo
{
	public required int Id { get; set; }
	public required string Name { get; set; }
	public required int Line { get; set; }
	public required int? EndLine { get; set; }
	public required int Column { get; set; }
	public required int? EndColumn { get; set; }
	public required string? Source { get; set; }
	/// <summary>The address of the machine instruction the frame is at, for the DAP stack frame's instructionPointerReference.</summary>
	public ulong? InstructionAddress { get; set; }
	/// <summary>The method and the IL offset in it, 0 and -1 without IL.</summary>
	public int MethodToken { get; set; }
	public int IlOffset { get; set; } = -1;
	/// <summary>The method and the IL offset as text, which the Android agent sends as the instructionPointerReference.</summary>
	public string? InstructionPointerReference { get; set; }
	/// <summary>The sourceReference the source request must use for an embedded source, or 0.</summary>
	public int SourceReference { get; set; }
	public required bool IsUserCode { get; set; }
	public required bool IsResolved { get; set; }
	public required DecompiledSourceInfo? DecompiledSourceInfo { get; set; }
}
