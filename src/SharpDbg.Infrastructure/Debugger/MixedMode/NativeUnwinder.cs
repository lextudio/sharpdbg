using System.Buffers.Binary;

namespace SharpDbg.Infrastructure.Debugger.MixedMode;

/// <summary>Reads the program's memory; false when a part of it cannot be read</summary>
internal delegate bool ReadNativeMemory(ulong address, Span<byte> data);

/// <summary>Finds the caller of an x64 function from the tables that every image has for it, as Windows does for exceptions.</summary>
internal sealed class NativeUnwinder(ReadNativeMemory read)
{
	private const int EntrySize = 12;
	private readonly Dictionary<ulong, byte[]> _tables = [];

	public void Forget(ulong image) => _tables.Remove(image);

	/// <summary>Changes the registers to those of the caller, right after its call.</summary>
	/// <param name="image">Where the image with the context's code is loaded</param>
	/// <returns>False when the stack cannot be read</returns>
	public bool TryUnwind(NativeContext context, ulong image)
	{
		// A function without an entry changes neither the stack nor a register that it has to keep
		if (FindEntry(image, (uint)(context.Rip - image)) is not { } entry) return TryReturn(context);
		return TrySkipEpilog(context) || TryUnwind(context, image, entry);
	}

	private (uint Start, uint Info)? FindEntry(ulong image, uint address)
	{
		var table = GetTable(image);
		int low = 0, high = table.Length / EntrySize - 1;
		while (low <= high)
		{
			var middle = (low + high) / 2;
			var entry = table.AsSpan(middle * EntrySize);
			if (address < UInt32(entry)) high = middle - 1;
			else if (address >= UInt32(entry[4..])) low = middle + 1;
			else return (UInt32(entry), UInt32(entry[8..]));
		}
		return null;
	}

	private byte[] GetTable(ulong image)
	{
		if (_tables.TryGetValue(image, out var table)) return table;
		table = [];
		Span<byte> header = stackalloc byte[4];
		Span<byte> directory = stackalloc byte[8];
		// The offset of the PE header; in it, behind signature and file header, the optional header with the exception directory
		if (read(image + 0x3c, header) && read(image + UInt32(header) + 24 + 112 + 3 * 8, directory) && UInt32(directory[4..]) is > 0 and < 1 << 26 and var size)
		{
			table = new byte[size / EntrySize * EntrySize];
			if (read(image + UInt32(directory), table) is false) table = [];
		}
		return _tables[image] = table;
	}

	private bool TryUnwind(NativeContext context, ulong image, (uint Start, uint Info) entry)
	{
		Span<byte> header = stackalloc byte[4];
		Span<byte> chained = stackalloc byte[EntrySize];
		for (var chain = 0; chain < 32; chain++)
		{
			// An entry can stand for another one
			if ((entry.Info & 1) is not 0)
			{
				if (read(image + (entry.Info & ~1u), chained) is false) return false;
				entry = (UInt32(chained), UInt32(chained[8..]));
				continue;
			}
			if (read(image + entry.Info, header) is false) return false;
			var isChained = (header[0] >> 3 & 4) is not 0;
			var codes = new byte[2 * header[2]];
			if (read(image + entry.Info + 4, codes) is false) return false;
			// A chained part has no prolog of its own that could still be running
			var offset = context.Rip - image - entry.Start;
			var done = chain > 0 || offset >= header[1] ? int.MaxValue : (int)offset;
			if (Apply(context, codes, header[3], done) is not { } isMachineFrame) return false;
			if (isMachineFrame) return true;
			if (isChained is false) return TryReturn(context);
			if (read(image + entry.Info + 4 + 2 * (((ulong)header[2] + 1) & ~1ul), chained) is false) return false;
			entry = (UInt32(chained), UInt32(chained[8..]));
		}
		return false;
	}

	/// <summary>Takes back what the prolog did, up to the offset it has reached</summary>
	/// <returns>Whether the processor pushed the frame, which then has the caller's registers; null when memory cannot be read</returns>
	private bool? Apply(NativeContext context, byte[] codes, byte frame, int done)
	{
		var frameRegister = frame & 15;
		var frameBase = context.Rsp;
		// Once set, the frame register tells where the fixed part of the frame is, also when the function has moved rsp since
		for (var i = 0; frameRegister is not 0 && i < codes.Length; i += 2 * SlotsOf(codes, i))
			if ((codes[i + 1] & 15) is 3 && codes[i] <= done) frameBase = context[frameRegister] - (ulong)(frame >> 4) * 16;
		for (var i = 0; i < codes.Length; i += 2 * SlotsOf(codes, i))
		{
			if (codes[i] > done) continue;
			var info = codes[i + 1] >> 4;
			var next = i + 2 < codes.Length ? UInt16(codes.AsSpan(i + 2)) : 0u;
			var far = i + 6 <= codes.Length ? UInt32(codes.AsSpan(i + 2)) : 0u;
			switch (codes[i + 1] & 15)
			{
				case 0: // push of a register
					if (TryRead(context.Rsp, out var pushed) is false) return null;
					context[info] = pushed;
					context.Rsp += 8;
					break;
				case 1: // a large allocation
					context.Rsp += info is 0 ? next * 8 : far;
					break;
				case 2: // a small one
					context.Rsp += (ulong)info * 8 + 8;
					break;
				case 3: // the frame register is set
					context.Rsp = frameBase;
					break;
				case 4 or 5: // a register is stored in the frame
					if (TryRead(frameBase + ((codes[i + 1] & 15) is 4 ? next * 8 : far), out var saved) is false) return null;
					context[info] = saved;
					break;
				case 8 or 9:
					if (read(frameBase + ((codes[i + 1] & 15) is 8 ? next * 16 : far), context.Xmm(info)) is false) return null;
					break;
				case 10: // an interrupt, with an error code or without
					var at = context.Rsp + (info is 0 ? 0u : 8u);
					if (TryRead(at, out var rip) is false || TryRead(at + 24, out var rsp) is false) return null;
					context.Rip = rip;
					context.Rsp = rsp;
					return true;
			}
		}
		return false;
	}

	private static int SlotsOf(byte[] codes, int index) => (codes[index + 1] & 15) switch
	{
		1 => codes[index + 1] >> 4 is 0 ? 2 : 3,
		4 or 6 or 8 => 2,
		5 or 9 => 3,
		7 => 3,
		_ => 1
	};

	/// <summary>
	/// In an epilog the frame is already partly gone, which the tables do not tell: one consists of an addition to rsp, pops and a
	/// return only, so the rest of it is carried out here.
	/// </summary>
	private bool TrySkipEpilog(NativeContext context)
	{
		Span<byte> buffer = stackalloc byte[32];
		if (read(context.Rip, buffer) is false) return false;
		ReadOnlySpan<byte> code = buffer;
		var rsp = context.Rsp;
		if (code is [0x48, 0x83, 0xc4, var small, ..]) { rsp += small; code = code[4..]; }
		else if (code is [0x48, 0x81, 0xc4, ..]) { rsp += UInt32(code[3..]); code = code[7..]; }
		var popped = new List<(int Register, ulong Value)>();
		while (code.Length > 2)
		{
			var register = code[0] switch { >= 0x58 and <= 0x5f => code[0] - 0x58, 0x41 when code[1] is >= 0x58 and <= 0x5f => code[1] - 0x58 + 8, _ => -1 };
			if (register < 0) break;
			if (TryRead(rsp, out var value) is false) return false;
			popped.Add((register, value));
			rsp += 8;
			code = code[(register < 8 ? 1 : 2)..];
		}
		if (code is not ([0xc3, ..] or [0xf3, 0xc3, ..] or [0xc2, ..])) return false;
		if (TryRead(rsp, out var rip) is false) return false;
		foreach (var (register, value) in popped) context[register] = value;
		context.Rsp = rsp + 8;
		context.Rip = rip;
		return true;
	}

	private bool TryReturn(NativeContext context)
	{
		if (TryRead(context.Rsp, out var rip) is false) return false;
		context.Rip = rip;
		context.Rsp += 8;
		return true;
	}

	private bool TryRead(ulong address, out ulong value)
	{
		Span<byte> data = stackalloc byte[8];
		var result = read(address, data);
		value = BinaryPrimitives.ReadUInt64LittleEndian(data);
		return result;
	}

	private static uint UInt32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32LittleEndian(data);
	private static uint UInt16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16LittleEndian(data);
}
