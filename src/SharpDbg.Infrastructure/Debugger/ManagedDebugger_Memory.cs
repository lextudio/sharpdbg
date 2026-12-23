using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Models.Response;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// The debuggee's memory and a frame's registers
/// </summary>
public partial class ManagedDebugger
{
	private const int MaxMemoryCount = 1 << 20;
	private const int MemoryPageSize = 4096;

	/// <summary>What could be read from the address on: the first unreadable page ends it</summary>
	public (ulong Address, byte[] Data) ReadMemory(string memoryReference, long offset, long count)
	{
		var process = GetStoppedProcess();
		if (count is < 0 or > MaxMemoryCount) throw new ArgumentException($"The count must be between 0 and {MaxMemoryCount}");
		var address = GetMemoryAddress(memoryReference, offset);
		var data = new byte[count];
		var read = 0;
		while (read < data.Length)
		{
			var position = unchecked(address + (ulong)read);
			// The address space ends here
			if (read is not 0 && position < address) break;
			// A read that touches an unreadable page fails as a whole
			var chunk = new byte[Math.Min(data.Length - read, MemoryPageSize - (int)(position % MemoryPageSize))];
			var result = process.TryReadMemory(new CORDB_ADDRESS(position), (uint)chunk.Length, chunk, out var chunkRead);
			if (result < 0 || chunkRead == 0)
			{
				_logger?.Invoke($"The memory at 0x{position:X} ({chunk.Length} bytes) cannot be read: 0x{result:X8}, {chunkRead} read");
				break;
			}
			chunk.AsSpan(0, (int)chunkRead).CopyTo(data.AsSpan(read));
			read += (int)chunkRead;
			if ((int)chunkRead < chunk.Length) break;
		}
		return (address, data[..read]);
	}

	/// <returns>The number of bytes written, from the address on</returns>
	public int WriteMemory(string memoryReference, long offset, byte[] data, bool allowPartial)
	{
		var process = GetStoppedProcess();
		if (data.Length > MaxMemoryCount) throw new ArgumentException($"At most {MaxMemoryCount} bytes can be written at once");
		var address = GetMemoryAddress(memoryReference, offset);
		// Nothing is changed when not everything can be
		if (allowPartial is false && ReadMemory(memoryReference, offset, data.Length).Data.Length != data.Length) throw new InvalidOperationException($"The memory at 0x{address:X} cannot be written");
		var written = 0;
		while (written < data.Length)
		{
			var position = unchecked(address + (ulong)written);
			if (written is not 0 && position < address) break;
			var chunk = data.AsSpan(written, Math.Min(data.Length - written, MemoryPageSize - (int)(position % MemoryPageSize))).ToArray();
			var result = process.TryWriteMemory(new CORDB_ADDRESS(position), (uint)chunk.Length, chunk, out var chunkWritten);
			if (result < 0 || chunkWritten == 0)
			{
				if (allowPartial) break;
				throw new InvalidOperationException($"The memory at 0x{position:X} cannot be written (0x{result:X8}); {written} of {data.Length} bytes were");
			}
			written += (int)chunkWritten;
		}
		return written;
	}

	private ICorDebugProcess GetStoppedProcess()
	{
		if (_run is not RunState.Stopped || CorProcess is not { } process) throw new InvalidOperationException("The debuggee is not stopped");
		return process;
	}

	private static ulong GetMemoryAddress(string memoryReference, long offset)
	{
		var text = memoryReference.AsSpan().Trim();
		var isHex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
		if ((isHex ? ulong.TryParse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var address) : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out address)) is false)
		{
			throw new ArgumentException($"'{memoryReference}' is not a memory address");
		}
		return unchecked(address + (ulong)offset);
	}

	// By CorDebugRegister, whose numbers mean another register on each architecture. ICorDebugSharp does not name those of ARM64
	private static readonly string[] RegisterNames = RuntimeInformation.ProcessArchitecture switch
	{
		Architecture.X64 => ["RIP", "RSP", "RBP", "RAX", "RCX", "RDX", "RBX", "RSI", "RDI", "R8", "R9", "R10", "R11", "R12", "R13", "R14", "R15"],
		Architecture.X86 => ["EIP", "ESP", "EBP", "EAX", "ECX", "EDX", "EBX", "ESI", "EDI"],
		Architecture.Arm64 => ["PC", "SP", "FP", .. Enumerable.Range(0, 29).Select(i => "X" + i), "LR"],
		Architecture.Arm => ["PC", "SP", .. Enumerable.Range(0, 13).Select(i => "R" + i), "LR"],
		_ => []
	};

	/// <summary>
	/// The registers as they are in the frame: the general-purpose ones, and for the top frame the floating point and vector ones.
	/// The runtime knows fewer for a caller than for the top frame
	/// </summary>
	private void AddRegisters(List<VariableInfo> result, ThreadId threadId, FrameStackDepth stackDepth)
	{
		if (GetFrameForThreadIdAndStackDepth(threadId, stackDepth) is not ICorDebugNativeFrame frame) return;
		var registers = frame.RegisterSet;
		var mask = registers.RegistersAvailable & ((1UL << RegisterNames.Length) - 1);
		var values = new ulong[BitOperations.PopCount(mask)];
		if (values.Length is 0) return;
		Marshal.ThrowExceptionForHR(registers.TryGetRegisters(mask, (uint)values.Length, values));
		var next = 0;
		for (var register = 0; register < RegisterNames.Length; register++)
		{
			if ((mask & (1UL << register)) is 0) continue;
			var value = values[next++];
			result.Add(new VariableInfo
			{
				Name = RegisterNames[register],
				Value = "0x" + value.ToString(IntPtr.Size is 8 ? "X16" : "X8", CultureInfo.InvariantCulture),
				Type = null,
				VariablesReference = 0,
				MemoryReference = value is 0 ? null : "0x" + value.ToString("X", CultureInfo.InvariantCulture)
			});
		}
		// The instruction and the stack pointer are the first two on every architecture
		if (stackDepth.Value is 0 && (mask & 0b11) is 0b11) AddVectorRegisters(result, GetThread(threadId), values[1]);
	}

	/// <summary>
	/// A register set has no more than 64 bits of a register, so these come from the context of the walk's first frame. A walk that
	/// starts elsewhere, in native code, has the values of that code and not those of <paramref name="stackPointer"/>'s frame
	/// </summary>
	private static void AddVectorRegisters(List<VariableInfo> result, ICorDebugThread thread, ulong stackPointer)
	{
		// Where the registers are in the context that these flags (control, integer and floating point) ask for
		var (flags, prefix, count, vectors, controls) = RuntimeInformation.ProcessArchitecture switch
		{
			Architecture.X64 => (0x0010000Bu, "XMM", 16, 0x1A0, new[] { ("MXCSR", 0x34) }),
			Architecture.Arm64 => (0x00400007u, "V", 32, 0x110, [("FPCR", 0x310), ("FPSR", 0x314)]),
			_ => default
		};
		if (count is 0 || thread.TryCreateStackWalk(out var walk) is not Cor.S_OK) return;
		var top = new ulong[1];
		if (walk.TryGetFrame(out var frame) is not Cor.S_OK || frame is not ICorDebugNativeFrame native
			|| native.RegisterSet.TryGetRegisters(1UL << 1, 1, top) is not Cor.S_OK || top[0] != stackPointer) return;
		// Larger than any context: the runtime fills what the flags ask for
		var context = new byte[4096];
		if (walk.TryGetContext(flags, (uint)context.Length, out _, context) is not Cor.S_OK) return;
		for (var register = 0; register < count; register++)
		{
			Add(prefix + register, BinaryPrimitives.ReadUInt128LittleEndian(context.AsSpan(vectors + register * 16)).ToString("X32", CultureInfo.InvariantCulture));
		}
		foreach (var (name, offset) in controls)
		{
			Add(name, BinaryPrimitives.ReadUInt32LittleEndian(context.AsSpan(offset)).ToString("X8", CultureInfo.InvariantCulture));
		}

		void Add(string name, string digits) => result.Add(new VariableInfo { Name = name, Value = "0x" + digits, Type = null, VariablesReference = 0 });
	}
}
