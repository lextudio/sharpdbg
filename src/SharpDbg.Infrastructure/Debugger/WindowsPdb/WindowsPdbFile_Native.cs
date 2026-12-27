namespace SharpDbg.Infrastructure.Debugger.WindowsPdb;

/// <param name="Address">Relative to the image</param>
internal readonly record struct NativeLine(uint Address, string Path, int Line, bool IsHidden);

/// <summary>Where a variable is while the program is between <paramref name="Start"/> and <paramref name="End"/> (relative to the image)</summary>
/// <param name="Register">The compiler's number of the register; 0 for a fixed address</param>
/// <param name="IsInRegister">Whether the register holds the value, rather than the address that <paramref name="Offset"/> is added to</param>
internal readonly record struct NativeLocation(ushort Register, bool IsInRegister, long Offset, uint Start, uint End);

internal sealed record NativeVariable(string Name, uint Type, List<NativeLocation> Locations);

internal sealed class NativeScope
{
	public uint Start { get; init; }
	public uint End { get; init; }
	public List<NativeVariable> Variables { get; } = [];
	public List<NativeScope> Scopes { get; } = [];
}

internal sealed class NativeProcedure
{
	public required string Name { get; init; }
	/// <summary>Relative to the image</summary>
	public uint Start { get; init; }
	public uint End { get; init; }
	/// <summary>Behind the prolog, where the variables have their places</summary>
	public uint BodyStart { get; init; }
	public required NativeScope Scope { get; init; }
	/// <summary>In the order of their addresses</summary>
	public List<NativeLine> Lines { get; } = [];
	public bool HasLines => Lines.Exists(line => line.IsHidden is false);

	/// <summary>The line of the address, and where its code ends</summary>
	public (NativeLine Line, uint Start, uint End)? LineAt(uint address)
	{
		for (var i = Lines.Count - 1; i >= 0; i--)
			if (Lines[i].Address <= address) return (Lines[i], Lines[i].Address, i + 1 < Lines.Count ? Lines[i + 1].Address : End);
		return null;
	}
}

internal sealed partial class WindowsPdbFile
{
	private const ushort S_FRAMEPROC = 0x1012, S_REGISTER = 0x1106, S_LDATA32 = 0x110c, S_GDATA32 = 0x110d, S_LPROC32 = 0x110f, S_GPROC32 = 0x1110, S_REGREL32 = 0x1111,
		S_LOCAL = 0x113e, S_DEFRANGE_REGISTER = 0x1141, S_DEFRANGE_FRAMEPOINTER_REL = 0x1142, S_DEFRANGE_FRAMEPOINTER_REL_FULL_SCOPE = 0x1144, S_DEFRANGE_REGISTER_REL = 0x1145,
		S_LPROC32_ID = 0x1146, S_GPROC32_ID = 0x1147, S_INLINESITE = 0x114d;
	private const int TypeStream = 2;

	/// <summary>The functions compiled to machine code, by address.</summary>
	/// <exception cref="BadImageFormatException">The file is damaged</exception>
	public List<NativeProcedure> ReadNativeProcedures()
	{
		try
		{
			return ReadNativeProceduresCore();
		}
		catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or KeyNotFoundException or OverflowException)
		{
			throw new BadImageFormatException("The Windows PDB is damaged.", ex);
		}
	}

	public NativeTypes ReadNativeTypes() => new(ReadStream(TypeStream));

	private List<NativeProcedure> ReadNativeProceduresCore()
	{
		var result = new List<NativeProcedure>();
		var dbi = ReadStream(DbiStream);
		if (dbi.Length < 64) return result;
		var modulesSize = Int32(dbi, 24);
		var debugHeader = 64 + modulesSize + Int32(dbi, 28) + Int32(dbi, 32) + Int32(dbi, 36) + Int32(dbi, 40) + Int32(dbi, 52);
		const int SectionHeaders = 5, SectionHeaderSize = 40;
		if (Int32(dbi, 48) < 2 * (SectionHeaders + 1) || UInt16(dbi, debugHeader + 2 * SectionHeaders) is var sectionStream && sectionStream is NoStream) return result;
		var headers = ReadStream(sectionStream);
		var sections = new uint[headers.Length / SectionHeaderSize];
		for (var i = 0; i < sections.Length; i++) sections[i] = UInt32(headers, i * SectionHeaderSize + 12);

		foreach (var (stream, symbolsSize, oldLinesSize, linesSize) in EnumerateModules(dbi, modulesSize))
		{
			if (stream is NoStream || symbolsSize <= 4) continue;
			ReadNativeModule(ReadStream(stream), symbolsSize, symbolsSize + oldLinesSize, linesSize, sections, result);
		}
		result.Sort((x, y) => x.Start.CompareTo(y.Start));
		return result;
	}

	private void ReadNativeModule(byte[] stream, int symbolsEnd, int linesStart, int linesSize, uint[] sections, List<NativeProcedure> result)
	{
		var procedures = new Dictionary<uint, NativeProcedure>();
		for (var position = 4; position + 4 <= symbolsEnd;)
		{
			var next = position + 2 + UInt16(stream, position);
			var kind = UInt16(stream, position + 2);
			if (kind is S_GMANPROC or S_LMANPROC) next = EndOfRecordGroup(stream, position, next, symbolsEnd);
			else if (kind is S_GPROC32 or S_LPROC32 or S_GPROC32_ID or S_LPROC32_ID)
			{
				var record = position + 4;
				var end = EndOfRecordGroup(stream, position, next, symbolsEnd);
				// A function that the linker dropped has no section
				if (ToImage(sections, UInt16(stream, record + 32), UInt32(stream, record + 28)) is { } start)
				{
					var length = UInt32(stream, record + 12);
					var procedure = new NativeProcedure
					{
						Name = ReadName(stream, record + 35),
						Start = start,
						End = start + length,
						BodyStart = start + UInt32(stream, record + 16),
						Scope = new NativeScope { Start = start, End = start + length },
					};
					ReadNativeScope(stream, next, end, sections, procedure.Scope, FrameRegister(stream, next, end));
					// Identical functions that the linker folded into one have the same address
					if (procedures.TryAdd(start, procedure)) result.Add(procedure);
				}
				next = end;
			}
			position = next;
		}
		if (procedures.Count is 0) return;

		var files = ReadFiles(stream, linesStart, linesStart + linesSize);
		foreach (var (kind, position, size) in Subsections(stream, linesStart, linesStart + linesSize))
		{
			if (kind is not DEBUG_S_LINES || ToImage(sections, UInt16(stream, position + 4), UInt32(stream, position)) is not { } start) continue;
			if (procedures.TryGetValue(start, out var procedure) is false || procedure.Lines.Count > 0) continue;
			foreach (var (offset, file, line, _) in ReadLineEntries(stream, position, size))
			{
				var first = (int)(line & 0xffffff);
				procedure.Lines.Add(new NativeLine(start + (uint)offset, files[file].Path, first, first is 0xfeefee or 0xf00f00));
			}
			procedure.Lines.Sort((x, y) => x.Address.CompareTo(y.Address));
		}
	}

	private static int EndOfRecordGroup(byte[] stream, int position, int next, int symbolsEnd)
	{
		var end = Int32(stream, position + 8);
		if (end < next || end > symbolsEnd) throw new BadImageFormatException("A function of the Windows PDB has no end.");
		return end;
	}

	private static uint? ToImage(uint[] sections, ushort section, uint offset) => section is 0 || section > sections.Length ? null : sections[section - 1] + offset;

	/// <summary>The register that the places of the variables count from; the flags of the frame name it</summary>
	private static ushort FrameRegister(byte[] stream, int position, int end)
	{
		for (; position + 4 <= end; position += 2 + UInt16(stream, position))
		{
			if (UInt16(stream, position + 2) is S_FRAMEPROC)
				return ((UInt32(stream, position + 4 + 22) >> 14) & 3) switch { 2 => NativeRegisters.Rbp, 3 => NativeRegisters.R13, _ => NativeRegisters.Rsp };
		}
		return NativeRegisters.Rsp;
	}

	private static void ReadNativeScope(byte[] stream, int position, int end, uint[] sections, NativeScope scope, ushort frameRegister)
	{
		NativeVariable? local = null;
		while (position + 4 <= end)
		{
			var record = position + 4;
			var next = position + 2 + UInt16(stream, position);
			var kind = UInt16(stream, position + 2);
			switch (kind)
			{
				case S_BLOCK32:
					var blockEnd = EndOfRecordGroup(stream, position, next, end);
					if (ToImage(sections, UInt16(stream, record + 16), UInt32(stream, record + 12)) is { } start)
					{
						var block = new NativeScope { Start = start, End = start + UInt32(stream, record + 8) };
						scope.Scopes.Add(block);
						ReadNativeScope(stream, next, blockEnd, sections, block, frameRegister);
					}
					next = blockEnd;
					break;
				case S_INLINESITE:
					next = EndOfRecordGroup(stream, position, next, end);
					break;
				case S_REGREL32:
					Add(ReadName(stream, record + 10), UInt32(stream, record + 4), new NativeLocation(UInt16(stream, record + 8), false, Int32(stream, record), 0, uint.MaxValue));
					break;
				case S_REGISTER:
					Add(ReadName(stream, record + 6), UInt32(stream, record), new NativeLocation(UInt16(stream, record + 4), true, 0, 0, uint.MaxValue));
					break;
				case S_LDATA32 or S_GDATA32:
					if (ToImage(sections, UInt16(stream, record + 8), UInt32(stream, record + 4)) is { } address)
						Add(ReadName(stream, record + 10), UInt32(stream, record), new NativeLocation(0, false, address, 0, uint.MaxValue));
					break;
				case S_LOCAL:
					// Its places follow; without any it was optimized away
					local = new NativeVariable(ReadName(stream, record + 6), UInt32(stream, record), []);
					scope.Variables.Add(local);
					break;
				case S_DEFRANGE_REGISTER:
					AddRange(UInt16(stream, record), true, 0, record + 4);
					break;
				case S_DEFRANGE_FRAMEPOINTER_REL:
					AddRange(frameRegister, false, Int32(stream, record), record + 4);
					break;
				case S_DEFRANGE_FRAMEPOINTER_REL_FULL_SCOPE:
					local?.Locations.Add(new NativeLocation(frameRegister, false, Int32(stream, record), 0, uint.MaxValue));
					break;
				case S_DEFRANGE_REGISTER_REL:
					// A part of a variable (the offset in its upper bits is not 0) is not shown for the whole
					if ((UInt16(stream, record + 2) >> 4) is 0) AddRange(UInt16(stream, record), false, Int32(stream, record + 4), record + 8);
					break;
			}
			position = next;
		}

		void Add(string name, uint type, NativeLocation location) => scope.Variables.Add(new NativeVariable(name, type, [location]));

		void AddRange(ushort register, bool isInRegister, long offset, int range)
		{
			if (local is null || ToImage(sections, UInt16(stream, range + 4), UInt32(stream, range)) is not { } start) return;
			local.Locations.Add(new NativeLocation(register, isInRegister, offset, start, start + UInt16(stream, range + 6)));
		}
	}
}

/// <summary>The compiler's numbers of the x64 registers</summary>
internal static class NativeRegisters
{
	public const ushort Rsp = 335, Rbp = 334, R13 = 341;

	// In the order of a CONTEXT: rax rcx rdx rbx rsp rbp rsi rdi r8 to r15
	private static ReadOnlySpan<ushort> General64 => [328, 330, 331, 329, 335, 334, 332, 333, 336, 337, 338, 339, 340, 341, 342, 343];
	private static ReadOnlySpan<ushort> General32 => [17, 18, 19, 20, 21, 22, 23, 24, 360, 361, 362, 363, 364, 365, 366, 367];
	private static ReadOnlySpan<ushort> General16 => [9, 10, 11, 12, 13, 14, 15, 16, 352, 353, 354, 355, 356, 357, 358, 359];
	private static ReadOnlySpan<ushort> General8 => [1, 2, 3, 4, 0, 327, 324, 325, 344, 345, 346, 347, 348, 349, 350, 351];

	/// <summary>Where a CONTEXT of Windows holds the register; null for one it is not known of</summary>
	public static int? GetContextOffset(ushort register)
	{
		if (register is 0) return null;
		var index = General64.IndexOf(register);
		if (index < 0) index = General32.IndexOf(register);
		if (index < 0) index = General16.IndexOf(register);
		if (index < 0) index = General8.IndexOf(register);
		if (index >= 0) return 0x78 + 8 * index;
		return register switch { >= 154 and <= 161 => 0x1a0 + 16 * (register - 154), >= 252 and <= 259 => 0x1a0 + 16 * (register - 252 + 8), _ => null };
	}
}
