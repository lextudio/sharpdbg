using System.Runtime.InteropServices;
using Gee.External.Capstone;
using Gee.External.Capstone.Arm64;
using Gee.External.Capstone.X86;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Application;

/// <summary>
/// Machine code as text, for the disassemble request. The debuggee has the architecture of the adapter.
/// </summary>
internal static class Disassembler
{
	private const int MaxInstructions = 100_000;

	internal readonly record struct Instruction(ulong Address, byte[] Bytes, string? Text, int NativeOffset);

	/// <summary>
	/// The instructions around an address. In a method on the stack they are those of the method, with its source lines, and what is
	/// asked for beyond the method's ends is filled up as invalid; elsewhere they can only be read forward from the address.
	/// </summary>
	public static List<DisassembledInstruction> Disassemble(ManagedDebugger debugger, string memoryReference, long offset, long instructionOffset, int count, Func<int, int> convertLine, Func<int, int> convertColumn)
	{
		if (count is < 0 or > MaxInstructions) throw new ArgumentException($"The instruction count must be between 0 and {MaxInstructions}");
		var address = debugger.ReadMemory(memoryReference, offset, 0).Address;
		var method = debugger.GetNativeMethodCode(address);
		var instructions = new List<Instruction>();
		using (var disassembler = Create())
		{
			if (method is not null)
			{
				foreach (var chunk in method.Chunks) Decode(disassembler, chunk.Address, chunk.Code, chunk.NativeOffset, instructions);
			}
			else
			{
				var needed = Math.Max(0, instructionOffset + count) * MaxInstructionLength;
				Decode(disassembler, address, debugger.ReadMemory(memoryReference, offset, Math.Min(needed, 1 << 20)).Data, 0, instructions);
			}
		}

		// The instruction the address is in, which is none when nothing could be read there
		var start = instructions.FindIndex(instruction => address >= instruction.Address && address < instruction.Address + (ulong)instruction.Bytes.Length);
		if (start < 0) start = instructions.Count;
		var result = new List<DisassembledInstruction>(count);
		var line = -1;
		string? lastPath = null;
		for (var i = 0; i < count; i++)
		{
			var index = start + instructionOffset + i;
			if (index < 0 || index >= instructions.Count)
			{
				var isBefore = index < 0;
				var distance = isBefore ? index : index - instructions.Count;
				var edge = instructions.Count is 0 ? address : isBefore ? instructions[0].Address : instructions[^1].Address + (ulong)instructions[^1].Bytes.Length;
				result.Add(new DisassembledInstruction { Address = $"0x{unchecked(edge + (ulong)(distance * MinInstructionLength)):X}", Instruction = "", PresentationHint = DisassembledInstruction.PresentationHintValue.Invalid });
				continue;
			}
			var instruction = instructions[(int)index];
			var currentLine = method is null ? -1 : FindLine(method, instruction.NativeOffset);
			var source = currentLine >= 0 && method!.Lines[currentLine] is { FilePath: not null } found && (currentLine != line || i is 0) ? found : null;
			result.Add(new DisassembledInstruction
			{
				Address = $"0x{instruction.Address:X}",
				InstructionBytes = Convert.ToHexString(instruction.Bytes),
				Instruction = instruction.Text ?? "",
				Symbol = instruction.NativeOffset is 0 ? method?.MethodName : null,
				// Only where another source line begins, and its file only where it is another
				Location = source is not null && source.FilePath != lastPath ? new Source { Path = source.FilePath, Name = Path.GetFileName(source.FilePath) } : null,
				Line = source is null ? null : convertLine(source.StartLine),
				Column = source is null ? null : convertColumn(source.StartColumn),
				EndLine = source is null ? null : convertLine(source.EndLine),
				EndColumn = source is null ? null : convertColumn(source.EndColumn),
				PresentationHint = instruction.Text is null ? DisassembledInstruction.PresentationHintValue.Invalid : null
			});
			line = currentLine;
			lastPath = source?.FilePath ?? lastPath;
		}
		return result;
	}

	/// <summary>Whether an instruction of the method starts at the address</summary>
	public static bool IsInstructionStart(NativeMethodCode method, ulong address)
	{
		var instructions = new List<Instruction>();
		using var disassembler = Create();
		foreach (var chunk in method.Chunks)
		{
			if (address >= chunk.Address && address < chunk.Address + (ulong)chunk.Code.Length) Decode(disassembler, chunk.Address, chunk.Code, chunk.NativeOffset, instructions);
		}
		return instructions.Exists(instruction => instruction.Address == address && instruction.Text is not null);
	}

	private static int FindLine(NativeMethodCode method, int nativeOffset)
	{
		for (var i = method.Lines.Count - 1; i >= 0; i--)
		{
			if (method.Lines[i].NativeOffset <= nativeOffset) return i;
		}
		return -1;
	}

	private static bool IsArm64 => RuntimeInformation.ProcessArchitecture is Architecture.Arm64;
	private static int MaxInstructionLength => IsArm64 ? 4 : 15;
	private static int MinInstructionLength => IsArm64 ? 4 : 1;

	private static CapstoneDisassembler Create()
	{
		try
		{
			return RuntimeInformation.ProcessArchitecture switch
			{
				Architecture.Arm64 => CapstoneDisassembler.CreateArm64Disassembler(Arm64DisassembleMode.LittleEndian),
				Architecture.X64 => CapstoneDisassembler.CreateX86Disassembler(X86DisassembleMode.LittleEndian | X86DisassembleMode.Bit64),
				Architecture.X86 => CapstoneDisassembler.CreateX86Disassembler(X86DisassembleMode.LittleEndian | X86DisassembleMode.Bit32),
				var other => throw new NotSupportedException($"There is no disassembler for {other}")
			};
		}
		catch (DllNotFoundException ex)
		{
			throw new NotSupportedException("There is no disassembler for this platform", ex);
		}
	}

	private const int WindowLength = 4096;

	/// Decoding stops at data, and what is behind it is decoded anew: in windows, so that a method full of data does not take quadratic time
	internal static void Decode(CapstoneDisassembler disassembler, ulong address, byte[] code, int nativeOffset, List<Instruction> result)
	{
		var position = 0;
		while (position < code.Length)
		{
			var windowEnd = Math.Min(code.Length, position + WindowLength);
			var decoded = Decode(disassembler, code[position..windowEnd], unchecked((long)(address + (ulong)position)));
			foreach (var (bytes, text) in decoded)
			{
				result.Add(new Instruction(address + (ulong)position, bytes, text, nativeOffset + position));
				position += bytes.Length;
			}
			if (position >= code.Length) break;
			// The window's end may have cut an instruction, of at most 15 bytes: decode it in the next one
			if (windowEnd < code.Length && windowEnd - position < 15) continue;
			// Data between the instructions, or a cut off one: go on behind it
			var skipped = code[position..Math.Min(code.Length, position + (disassembler is CapstoneArm64Disassembler ? 4 : 1))];
			result.Add(new Instruction(address + (ulong)position, skipped, null, nativeOffset + position));
			position += skipped.Length;
		}
	}

	private static List<(byte[] Bytes, string Text)> Decode(CapstoneDisassembler disassembler, byte[] code, long address) => disassembler switch
	{
		CapstoneArm64Disassembler arm64 => arm64.Disassemble(code, address).Select(i => (i.Bytes, $"{i.Mnemonic} {i.Operand}".Trim())).ToList(),
		CapstoneX86Disassembler x86 => x86.Disassemble(code, address).Select(i => (i.Bytes, $"{i.Mnemonic} {i.Operand}".Trim())).ToList(),
		_ => []
	};
}
