using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpDbg.Infrastructure.Debugger.WindowsPdb;

namespace SharpDbg.Infrastructure.Debugger.MixedMode;

/// <summary>The registers of an x64 thread, as Windows' CONTEXT has them</summary>
internal sealed class NativeContext
{
	public const int Size = 1232;
	private const int FlagsOffset = 0x30, EFlagsOffset = 0x44, GeneralOffset = 0x78, RipOffset = 0xf8, XmmOffset = 0x1a0;
	private const uint TrapFlag = 0x100;
	// CONTEXT_AMD64 with control, integer and floating point registers
	private const uint Flags = 0x10000b;

	public byte[] Bytes { get; }

	public NativeContext()
	{
		// Windows wants it aligned to 16 bytes, and an array is aligned to 8
		do Bytes = GC.AllocateArray<byte>(Size, pinned: true);
		while (Marshal.UnsafeAddrOfPinnedArrayElement(Bytes, 0) % 16 is not 0);
		BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan(FlagsOffset), Flags);
	}

	public NativeContext Clone()
	{
		var copy = new NativeContext();
		Bytes.CopyTo(copy.Bytes.AsSpan());
		return copy;
	}

	public ulong Rip { get => Read(RipOffset); set => Write(RipOffset, value); }
	public ulong Rsp { get => this[4]; set => this[4] = value; }

	/// <param name="register">The number that the processor's instructions use: rax rcx rdx rbx rsp rbp rsi rdi r8 to r15</param>
	public ulong this[int register] { get => Read(GeneralOffset + 8 * register); set => Write(GeneralOffset + 8 * register, value); }

	public Span<byte> Xmm(int register) => Bytes.AsSpan(XmmOffset + 16 * register, 16);

	/// <summary>Whether the thread stops after its next instruction</summary>
	public bool StepsOneInstruction
	{
		set
		{
			var flags = BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(EFlagsOffset));
			BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan(EFlagsOffset), value ? flags | TrapFlag : flags & ~TrapFlag);
		}
	}

	/// <param name="register">The compiler's number, <see cref="NativeRegisters"/></param>
	public ReadOnlySpan<byte> GetRegister(ushort register) => NativeRegisters.GetContextOffset(register) is { } offset ? Bytes.AsSpan(offset, offset >= XmmOffset ? 16 : 8) : [];

	private ulong Read(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(offset));
	private void Write(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Bytes.AsSpan(offset), value);
}
