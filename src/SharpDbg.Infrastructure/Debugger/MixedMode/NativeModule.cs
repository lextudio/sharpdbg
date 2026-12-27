using System.Reflection.PortableExecutable;
using SharpDbg.Infrastructure.Debugger.WindowsPdb;

namespace SharpDbg.Infrastructure.Debugger.MixedMode;

/// <summary>A library or program with machine code that is loaded in the program</summary>
internal sealed class NativeModule
{
	private readonly Dictionary<string, List<(NativeProcedure Procedure, NativeLine Line)>> _linesByFile = new(StringComparer.OrdinalIgnoreCase);

	public string Path { get; }
	public ulong Base { get; }
	public uint Size { get; }
	/// <summary>By address; empty without symbols</summary>
	public IReadOnlyList<NativeProcedure> Procedures { get; } = [];
	public NativeTypes? Types { get; }
	/// <summary>Whether it has no machine code of C++, only IL, precompiled or not</summary>
	public bool IsManagedOnly { get; }

	public NativeModule(string path, ulong address, Action<string>? log = null)
	{
		Path = path;
		Base = address;
		try
		{
			using var image = new PEReader(File.OpenRead(path));
			Size = (uint)image.PEHeaders.PEHeader!.SizeOfImage;
			IsManagedOnly = image.PEHeaders.CorHeader is { } header && (header.Flags & (CorFlags.ILOnly | CorFlags.ILLibrary)) is not 0;
			if (IsManagedOnly) return;
			if (ModuleMetadataReader.TryReadWindowsPdb(image, path) is not { } pdb) return;
			Procedures = pdb.ReadNativeProcedures();
			Types = pdb.ReadNativeTypes();
			foreach (var procedure in Procedures)
			{
				foreach (var line in procedure.Lines)
				{
					if (line.IsHidden) continue;
					if (_linesByFile.TryGetValue(line.Path, out var lines) is false) _linesByFile[line.Path] = lines = [];
					lines.Add((procedure, line));
				}
			}
			log?.Invoke($"Native symbols loaded for {path}: {Procedures.Count} functions");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
		{
			log?.Invoke($"No native symbols for {path}: {ex.Message}");
		}
	}

	public bool Contains(ulong address) => address >= Base && address - Base < Size;

	public NativeProcedure? FindProcedure(ulong address)
	{
		var offset = (uint)(address - Base);
		int low = 0, high = Procedures.Count - 1;
		while (low <= high)
		{
			var middle = (low + high) / 2;
			if (offset < Procedures[middle].Start) high = middle - 1;
			else if (offset >= Procedures[middle].End) low = middle + 1;
			else return Procedures[middle];
		}
		return null;
	}

	/// <summary>The first line with code at or after the line, and every address it starts at: a template has one for each instance</summary>
	public (SourceDocumentMatch Document, string Path, int Line, IReadOnlyList<ulong> Addresses)? Resolve(string file, int line)
	{
		var requested = new RequestedSourcePath(file);
		(SourceDocumentMatch Match, string Path)? best = null;
		foreach (var path in _linesByFile.Keys)
			if (requested.Match(path) is { } match && (best is null || match.IsBetterThan(best.Value.Match))) best = (match, path);
		if (best is null) return null;
		var lines = _linesByFile[best.Value.Path];
		var found = lines.Where(entry => entry.Line.Line >= line).Select(entry => entry.Line.Line).DefaultIfEmpty(0).Min();
		if (found is 0) return null;
		// The compiler can cut a line into several parts, of which a function's first is where the line starts
		var addresses = lines.Where(entry => entry.Line.Line == found).GroupBy(entry => entry.Procedure)
			.Select(group => Base + StartOf(group.Key, group.Min(entry => entry.Line.Address))).Distinct().ToList();
		return (best.Value.Match, best.Value.Path, found, addresses);
	}

	// The opening line covers the prolog, in which the parameters are not in their places yet
	private static uint StartOf(NativeProcedure procedure, uint address) => address < procedure.BodyStart ? GetEntryOffset(procedure) : address;

	// Behind the prolog the compiler can put checks of its own (/JMC, /RTC), which have no line
	private static uint GetEntryOffset(NativeProcedure procedure)
	{
		if (procedure.LineAt(procedure.BodyStart) is { Line.IsHidden: false }) return procedure.BodyStart;
		return procedure.Lines.Where(line => line.IsHidden is false && line.Address >= procedure.BodyStart).Select(line => line.Address).DefaultIfEmpty(procedure.BodyStart).Min();
	}

	/// <summary>Where a step into the function stops: at its first line behind the prolog</summary>
	public ulong GetEntry(NativeProcedure procedure) => Base + GetEntryOffset(procedure);
}
