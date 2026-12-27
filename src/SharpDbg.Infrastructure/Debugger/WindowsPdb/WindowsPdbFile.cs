using System.Buffers.Binary;
using System.Text;

namespace SharpDbg.Infrastructure.Debugger.WindowsPdb;

/// <summary>A source file of a Windows PDB.</summary>
/// <param name="HashKind">1 MD5, 2 SHA-1, 3 SHA-256, else unknown</param>
/// <param name="Language">Empty when the file does not say, as those of the C++ compiler</param>
internal sealed record WindowsPdbDocument(string Path, byte HashKind, byte[] Hash, Guid Language);

/// <summary>Lines and columns are 1 based; the columns are 0 when the compiler wrote none.</summary>
internal readonly record struct WindowsPdbLine(int Offset, WindowsPdbDocument Document, int StartLine, int StartColumn, int EndLine, int EndColumn);

internal sealed record WindowsPdbLocal(int Slot, string Name, bool IsCompilerGenerated);

internal sealed class WindowsPdbScope
{
	public int Offset { get; init; }
	public int Length { get; set; }
	public List<WindowsPdbLocal> Locals { get; } = [];
	public List<WindowsPdbScope> Scopes { get; } = [];
}

internal sealed class WindowsPdbMethod
{
	/// <summary>The mdMethodDef</summary>
	public int Token { get; set; }
	public ushort Segment { get; init; }
	public uint Address { get; init; }
	public required WindowsPdbScope Scope { get; init; }
	public List<WindowsPdbLine> Lines { get; } = [];
}

/// <summary>
/// Reads the managed methods of a Windows PDB (the MSF format): the C++ compiler writes nothing else for C++/CLI, and old
/// compilers of C# and Visual Basic wrote it too. Everything about native code is skipped. Runs on every system, unlike Microsoft's reader.
/// </summary>
internal sealed partial class WindowsPdbFile
{
	private const ushort S_END = 0x0006, S_BLOCK32 = 0x1103, S_MANSLOT = 0x1120, S_GMANPROC = 0x112a, S_LMANPROC = 0x112b;
	private const uint DEBUG_S_LINES = 0xf2, DEBUG_S_FILECHKSMS = 0xf4;
	private const int PdbStream = 1, DbiStream = 3;
	private const ushort NoStream = 0xffff;
	private static readonly Guid VisualBasicLanguage = new("3a12d0b8-c26c-11d0-b442-00a0244a1dd2");
	private static ReadOnlySpan<byte> Magic => "Microsoft C/C++ MSF 7.00\r\n\u001aDS\0\0\0"u8;

	private readonly byte[] _file;
	private readonly int _pageSize;
	private readonly (int Size, int[] Pages)[] _streams;
	private readonly Dictionary<string, int> _namedStreams = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, WindowsPdbDocument> _documents = new(StringComparer.OrdinalIgnoreCase);
	private byte[] _names = [];

	public Guid Id { get; private set; }
	/// <summary>The age that the image names: the linker's, which tools that only add a stream leave alone.</summary>
	public int Age { get; private set; }
	public List<WindowsPdbMethod> Methods { get; } = [];

	public static bool IsWindowsPdb(ReadOnlySpan<byte> start) => start.StartsWith(Magic);

	/// <exception cref="BadImageFormatException">The file is not a Windows PDB, or is damaged</exception>
	public static WindowsPdbFile Read(byte[] file)
	{
		try
		{
			return new WindowsPdbFile(file);
		}
		catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or KeyNotFoundException or OverflowException)
		{
			throw new BadImageFormatException("The Windows PDB is damaged.", ex);
		}
	}

	private WindowsPdbFile(byte[] file)
	{
		if (IsWindowsPdb(file) is false) throw new BadImageFormatException("Not a Windows PDB.");
		_file = file;
		_pageSize = Int32(file, 32);
		if (_pageSize is < 512 or > 0x10000) throw new BadImageFormatException("The page size of the Windows PDB is not supported.");
		var directorySize = Int32(file, 44);
		var directoryPages = ReadInts(file, Int32(file, 52) * _pageSize, PageCount(directorySize));
		var directory = ReadPages(directorySize, directoryPages);
		_streams = ReadDirectory(directory);

		ReadNamedStreams(ReadStream(PdbStream));
		if (_namedStreams.TryGetValue("/names", out var names))
		{
			var stream = ReadStream(names);
			_names = stream.AsSpan(12, Int32(stream, 8)).ToArray();
		}
		ReadModules(ReadStream(DbiStream));
	}

	private int PageCount(int size) => (int)(((long)size + _pageSize - 1) / _pageSize);

	private (int, int[])[] ReadDirectory(byte[] directory)
	{
		var streams = new (int Size, int[] Pages)[ReadInts(directory, 4, Int32(directory, 0)).Length];
		var position = 4 + 4 * streams.Length;
		for (var i = 0; i < streams.Length; i++)
		{
			var size = Int32(directory, 4 + 4 * i);
			// -1 is a stream that was deleted
			if (size < 0) size = 0;
			var pages = ReadInts(directory, position, PageCount(size));
			position += 4 * pages.Length;
			streams[i] = (size, pages);
		}
		return streams;
	}

	private byte[] ReadPages(int size, int[] pages)
	{
		if (size < 0 || size > _file.Length) throw new BadImageFormatException("A stream of the Windows PDB is larger than the file.");
		var result = new byte[size];
		for (int i = 0, written = 0; written < size; i++)
		{
			var length = Math.Min(_pageSize, size - written);
			_file.AsSpan(checked(pages[i] * _pageSize), length).CopyTo(result.AsSpan(written));
			written += length;
		}
		return result;
	}

	private byte[] ReadStream(int index)
	{
		if (index < 0 || index >= _streams.Length) throw new BadImageFormatException("The Windows PDB lacks a stream.");
		return ReadPages(_streams[index].Size, _streams[index].Pages);
	}

	private void ReadNamedStreams(byte[] stream)
	{
		// Version, signature, age, GUID, then the names and a hash table of (offset of the name, stream)
		Id = new Guid(stream.AsSpan(12, 16));
		var names = 32;
		var position = names + Int32(stream, 28);
		var capacity = Int32(stream, position + 4);
		position += 8;
		var present = ReadInts(stream, position + 4, Int32(stream, position));
		position += 4 + 4 * present.Length;
		position += 4 + 4 * Int32(stream, position);
		for (var i = 0; i < capacity; i++)
		{
			if (i / 32 >= present.Length || (present[i / 32] & (1 << (i % 32))) is 0) continue;
			_namedStreams[ReadName(stream, names + Int32(stream, position))] = Int32(stream, position + 4);
			position += 8;
		}
	}

	private void ReadModules(byte[] dbi)
	{
		if (dbi.Length < 64) return;
		Age = Int32(dbi, 8);
		var modulesSize = Int32(dbi, 24);
		// Section contributions, section map, files, type servers, edit and continue: all before the optional header
		var debugHeader = 64 + modulesSize + Int32(dbi, 28) + Int32(dbi, 32) + Int32(dbi, 36) + Int32(dbi, 40) + Int32(dbi, 52);
		var debugHeaderSize = Int32(dbi, 48);

		foreach (var (stream, symbolsSize, oldLinesSize, linesSize) in EnumerateModules(dbi, modulesSize))
			if (stream is not NoStream && symbolsSize > 4) ReadModule(ReadStream(stream), symbolsSize, symbolsSize + oldLinesSize, linesSize);

		// The linker numbers the methods anew and leaves the numbers of the object files in the symbols
		const int TokenMap = 6;
		if (debugHeaderSize < 2 * (TokenMap + 1)) return;
		var tokenMapStream = UInt16(dbi, debugHeader + 2 * TokenMap);
		if (tokenMapStream is 0 or NoStream) return;
		var tokenMap = ReadStream(tokenMapStream);
		foreach (var method in Methods)
		{
			var row = method.Token & 0xffffff;
			if (4 * row + 4 <= tokenMap.Length) method.Token = 0x06000000 | Int32(tokenMap, 4 * row);
		}
	}

	private static IEnumerable<(ushort Stream, int SymbolsSize, int OldLinesSize, int LinesSize)> EnumerateModules(byte[] dbi, int modulesSize)
	{
		for (var position = 64; position < 64 + modulesSize;)
		{
			var module = position;
			position = Align(EndOfName(dbi, EndOfName(dbi, position + 64)));
			yield return (UInt16(dbi, module + 34), Int32(dbi, module + 36), Int32(dbi, module + 40), Int32(dbi, module + 44));
		}
	}

	private void ReadModule(byte[] stream, int symbolsEnd, int linesStart, int linesSize)
	{
		var methods = new Dictionary<(ushort, uint), List<WindowsPdbMethod>>();
		for (var position = 4; position + 4 <= symbolsEnd;)
		{
			var next = position + 2 + UInt16(stream, position);
			if (UInt16(stream, position + 2) is S_GMANPROC or S_LMANPROC)
			{
				var record = position + 4;
				var end = Int32(stream, record + 4);
				if (end < next || end > symbolsEnd) throw new BadImageFormatException("A method of the Windows PDB has no end.");
				var scope = new WindowsPdbScope { Offset = 0, Length = Int32(stream, record + 12) };
				var method = new WindowsPdbMethod
				{
					Token = Int32(stream, record + 24),
					Address = UInt32(stream, record + 28),
					Segment = UInt16(stream, record + 32),
					Scope = scope,
				};
				ReadScope(stream, next, end, method, scope);
				Methods.Add(method);
				if (methods.TryGetValue((method.Segment, method.Address), out var same) is false) methods[(method.Segment, method.Address)] = same = [];
				same.Add(method);
				next = end;
			}
			position = next;
		}
		if (methods.Count > 0) ReadLines(stream, linesStart, linesStart + linesSize, methods);
	}

	private static void ReadScope(byte[] stream, int position, int end, WindowsPdbMethod method, WindowsPdbScope scope)
	{
		while (position + 4 <= end)
		{
			var record = position + 4;
			var next = position + 2 + UInt16(stream, position);
			switch (UInt16(stream, position + 2))
			{
				case S_BLOCK32:
					var blockEnd = Int32(stream, record + 4);
					if (blockEnd < next || blockEnd > end) throw new BadImageFormatException("A block of the Windows PDB has no end.");
					var block = new WindowsPdbScope { Offset = checked((int)(UInt32(stream, record + 12) - method.Address)), Length = Int32(stream, record + 8) };
					scope.Scopes.Add(block);
					ReadScope(stream, next, blockEnd, method, block);
					next = blockEnd;
					break;
				case S_MANSLOT:
					const ushort IsParameter = 1, IsCompilerGenerated = 4;
					var flags = UInt16(stream, record + 14);
					if ((flags & IsParameter) is 0)
						scope.Locals.Add(new WindowsPdbLocal(Int32(stream, record), ReadName(stream, record + 16), (flags & IsCompilerGenerated) is not 0));
					break;
				case S_END:
					break;
			}
			position = next;
		}
	}

	private void ReadLines(byte[] stream, int start, int end, Dictionary<(ushort, uint), List<WindowsPdbMethod>> methods)
	{
		var files = ReadFiles(stream, start, end);
		foreach (var (kind, position, size) in Subsections(stream, start, end))
		{
			if (kind is not DEBUG_S_LINES) continue;
			if (methods.TryGetValue((UInt16(stream, position + 4), UInt32(stream, position)), out var candidates) is false) continue;
			// Methods with one address have a section each, in the order of the methods
			var method = candidates.Find(candidate => candidate.Lines.Count is 0) ?? candidates[^1];
			foreach (var (offset, file, line, columns) in ReadLineEntries(stream, position, size))
			{
				var startLine = (int)(line & 0xffffff);
				method.Lines.Add(new WindowsPdbLine(offset, files[file], startLine, (int)(columns & 0xffff), startLine + (int)((line >> 24) & 0x7f), (int)(columns >> 16)));
			}
			// Visual Basic's compiler gave a block's last instruction, the others the one after it
			if (method.Lines is [var first, ..] && first.Document.Language == VisualBasicLanguage) IncludeEnds(method.Scope);
		}
	}

	private Dictionary<int, WindowsPdbDocument> ReadFiles(byte[] stream, int start, int end)
	{
		var files = new Dictionary<int, WindowsPdbDocument>();
		foreach (var (kind, position, size) in Subsections(stream, start, end))
		{
			if (kind is not DEBUG_S_FILECHKSMS) continue;
			for (var entry = position; entry + 6 <= position + size;)
			{
				var length = stream[entry + 4];
				files[entry - position] = GetDocument(ReadName(_names, Int32(stream, entry)), stream[entry + 5], stream.AsSpan(entry + 6, length).ToArray());
				entry = position + Align(entry - position + 6 + length);
			}
		}
		return files;
	}

	/// <returns>The columns hold the start in their lower half and the end in the upper one, 0 when the compiler wrote none</returns>
	private static IEnumerable<(int Offset, int File, uint Line, uint Columns)> ReadLineEntries(byte[] stream, int position, int size)
	{
		var hasColumns = (UInt16(stream, position + 6) & 1) is not 0;
		for (var block = position + 12; block + 12 <= position + size;)
		{
			var file = Int32(stream, block);
			var count = Int32(stream, block + 4);
			if (count < 0 || count > size / 8) throw new BadImageFormatException("The lines of the Windows PDB are damaged.");
			var lines = block + 12;
			var columns = lines + 8 * count;
			for (var i = 0; i < count; i++)
				yield return (Int32(stream, lines + 8 * i), file, UInt32(stream, lines + 8 * i + 4), hasColumns ? UInt32(stream, columns + 4 * i) : 0);
			block = columns + (hasColumns ? 4 * count : 0);
		}
	}

	private static void IncludeEnds(WindowsPdbScope scope)
	{
		foreach (var inner in scope.Scopes)
		{
			inner.Length++;
			IncludeEnds(inner);
		}
	}

	private WindowsPdbDocument GetDocument(string path, byte hashKind, byte[] hash)
	{
		if (_documents.TryGetValue(path, out var document)) return document;
		var language = Guid.Empty;
		// Written by the compilers of C# and Visual Basic: language, vendor, document type, hash algorithm, hash
		if (_namedStreams.TryGetValue("/src/files/" + path, out var stream) && ReadStream(stream) is { Length: >= 72 } info)
		{
			language = new Guid(info.AsSpan(0, 16));
			if (hash.Length is 0)
			{
				hash = info.AsSpan(72, Int32(info, 64)).ToArray();
				hashKind = hash.Length switch { 16 => 1, 20 => 2, 32 => 3, _ => 0 };
			}
		}
		return _documents[path] = new WindowsPdbDocument(path, hashKind, hash, language);
	}

	private static IEnumerable<(uint Kind, int Position, int Size)> Subsections(byte[] stream, int start, int end)
	{
		for (var position = start; position + 8 <= end;)
		{
			var size = Int32(stream, position + 4);
			if (size < 0 || position + 8 + size > end) throw new BadImageFormatException("The lines of the Windows PDB are damaged.");
			yield return (UInt32(stream, position), position + 8, size);
			position = Align(position + 8 + size);
		}
	}

	private static int Align(int position) => (position + 3) & ~3;
	private static int Int32(byte[] data, int position) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));
	private static uint UInt32(byte[] data, int position) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position));
	private static ushort UInt16(byte[] data, int position) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position));
	private static int EndOfName(byte[] data, int position) => position + data.AsSpan(position).IndexOf((byte)0) + 1;
	private static string ReadName(byte[] data, int position) => Encoding.UTF8.GetString(data.AsSpan(position)[..data.AsSpan(position).IndexOf((byte)0)]);

	private static int[] ReadInts(byte[] data, int position, int count)
	{
		if (count < 0 || count > (data.Length - position) / 4) throw new BadImageFormatException("The Windows PDB is damaged.");
		var result = new int[count];
		for (var i = 0; i < count; i++) result[i] = Int32(data, position + 4 * i);
		return result;
	}
}
