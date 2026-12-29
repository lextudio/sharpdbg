using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.WindowsPdb;
using ZLinq;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Reads module metadata and, when available, portable PDB metadata.
/// </summary>
public partial class ModuleMetadataReader : IDisposable
{
	private readonly PEReader _peReader;
	private readonly MetadataReader _peMetadataReader;
	private MetadataReaderProvider? _pdbProvider;
	private MetadataReader? _pdbMetadataReader;
	// Portable PDB deltas describe only the changed rows. Keep their providers alive and overlay their
	// MethodDebugInformation rows on the original PDB instead of replacing the baseline reader.
	private readonly List<MetadataReaderProvider> _pdbDeltaProviders = [];
	private readonly List<MetadataReader> _pdbDeltaReaders = [];
	private readonly Dictionary<int, (MetadataReader Reader, MethodDebugInformation DebugInfo)> _updatedMethodDebugInfo = [];
	// With the deltas merged in: the metadata the module has now. Its method bodies are not in the PE file, so what reads bodies uses _peMetadataReader
	private byte[]? _updatedMetadata;
	private MetadataReader? _updatedMetadataReader;
	internal MetadataReader PeMetadataReader => _updatedMetadataReader ?? _peMetadataReader;
	/// <summary>The bytes of <see cref="PeMetadataReader"/> at a fixed address, or null when no delta was applied.</summary>
	internal byte[]? UpdatedMetadata => _updatedMetadata;
	private Guid? _mvid;
	internal Guid Mvid => _mvid ??= _peMetadataReader.GetGuid(_peMetadataReader.GetModuleDefinition().Mvid);
	private static readonly Guid VisualBasicLanguage = new("3a12d0b8-c26c-11d0-b442-00a0244a1dd2");
	private static readonly Guid FSharpLanguage = new("ab4f38c9-b6e6-43ba-be3b-58080b2ccce3");
	private bool? _isVisualBasic;
	private bool? _isFSharp;
	/// <summary>Whether the module's sources are in Visual Basic, as its symbols say: without them there is no source to show and C# is assumed.</summary>
	internal bool IsVisualBasic => _pdbMetadataReader is { } pdb && (_isVisualBasic ??= HasDocumentIn(pdb, VisualBasicLanguage));
	internal bool IsFSharp => _pdbMetadataReader is { } pdb && (_isFSharp ??= HasDocumentIn(pdb, FSharpLanguage));
	private static bool HasDocumentIn(MetadataReader pdb, Guid language) => pdb.Documents.Any(document => pdb.GetGuid(pdb.GetDocument(document).Language) == language);
	public bool HasSymbols => _pdbMetadataReader is not null;
	/// <summary>Whether it is a library of C++/CLI with machine code of its own. Precompiled IL (ReadyToRun) is something else.</summary>
	public bool HasNativeCode => _peReader.PEHeaders.CorHeader is { } header && (header.Flags & (CorFlags.ILOnly | CorFlags.ILLibrary)) is 0;
	// Null for an embedded PDB
	public string? SymbolFilePath { get; private set; }

	internal (int MethodToken, int ILOffset)? ResolveManagedEntryPoint()
	{
		var corHeader = _peReader.PEHeaders.CorHeader;
		if (corHeader is null || (corHeader.Flags & CorFlags.NativeEntryPoint) != 0) return null;

		var entryPointToken = corHeader.EntryPointTokenOrRelativeVirtualAddress;
		if (entryPointToken == 0) return null;
		var entryPointHandle = MetadataTokens.Handle(entryPointToken);
		if (entryPointHandle.Kind is not HandleKind.MethodDefinition) return null;

		var entryPoint = _peMetadataReader.GetMethodDefinition((MethodDefinitionHandle)entryPointHandle);
		if (_peMetadataReader.GetString(entryPoint.Name) is "<Main>" && TryResolveAsyncMainEntryPoint(entryPoint.GetDeclaringType()) is { } asyncEntryPoint)
		{
			return asyncEntryPoint;
		}

		return (entryPointToken, ResolveBreakpointAtMethodEntry(entryPointToken)?.ILOffset ?? 0);
	}

	/// Lines and columns are 1 based
	public record ResolvedBreakpoint(
		int MethodToken,
		int ILOffset,
		int StartLine,
		int EndLine,
		int StartColumn,
		int EndColumn,
		string DocumentPath
	);

	/// <summary>
	/// Information about an await block in an async method
	/// </summary>
	public record AsyncAwaitInfo(uint YieldOffset, uint ResumeOffset);

	/// <summary>
	/// Complete async method stepping information
	/// </summary>
	public class AsyncMethodSteppingInfo
	{
		public List<AsyncAwaitInfo> AwaitInfos { get; set; } = new();
		public int LastUserCodeIlOffset { get; set; }
		// The method the user wrote, which creates the state machine and starts it through its builder; nil if not recorded
		public int KickoffMethodToken { get; set; }
	}

	private ModuleMetadataReader(PEReader peReader)
	{
		_peReader = peReader;
		_peMetadataReader = peReader.GetMetadataReader(MetadataReaderOptions.None);
	}

	/// <summary>
	/// Try to load module metadata and any matching portable PDB.
	/// </summary>
	/// <param name="assemblyPath">Path to the assembly (.dll)</param>
	/// <returns>A reader for a valid managed PE, whether or not symbols were found.</returns>
	public static ModuleMetadataReader? TryLoad(string assemblyPath)
	{
		if (!File.Exists(assemblyPath)) return null;
		try
		{
			using var stream = File.OpenRead(assemblyPath);
			return TryLoadInternal(stream, assemblyPath);
		}
		catch { return null; }
	}

	/// <summary>
	/// Load the copy a directory has of a module, if it is the same build as the one the debuggee loaded
	/// </summary>
	/// <param name="reportedName">The runtime's name for the module, on Android without a folder and the .dll extension</param>
	/// <param name="getLoadedMvid">The MVID of the loaded module, only read when there is a file to compare it with</param>
	public static (ModuleMetadataReader Reader, string Path)? TryLoadMatchingModuleFile(string directory, string reportedName, Func<Guid?> getLoadedMvid)
	{
		var name = Path.GetFileName(reportedName);
		if (string.IsNullOrEmpty(name)) return null;
		var path = Path.Combine(directory, name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll");
		if (TryLoad(path) is not { } reader) return null;
		if (getLoadedMvid() == reader.Mvid) return (reader, path);
		reader.Dispose();
		return null;
	}

	public bool TryLoadSymbols(string pdbPath)
	{
		if (!File.Exists(pdbPath)) return false;
		MetadataReaderProvider? provider = null;
		try
		{
			provider = ReadWindowsPdb(pdbPath) is { } windowsPdb
				? WindowsPdbConverter.Convert(windowsPdb, _peMetadataReader)
				: MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdbPath), MetadataStreamOptions.PrefetchMetadata);
			SetPdbProvider(provider, pdbPath);
			return true;
		}
		catch
		{
			provider?.Dispose();
			return false;
		}
	}

	/// <summary>
	/// Load a module from the debuggee's memory, where it is laid out as in its file, or by section when the runtime mapped it to run its precompiled code
	/// </summary>
	public static ModuleMetadataReader? TryLoadFromBytes(byte[] inMemoryModuleBytes)
	{
		try
		{
			using var file = new MemoryStream(inMemoryModuleBytes, writable: false);
			if (TryLoadInternal(file) is { } reader) return reader;
			using var image = new MemoryStream(inMemoryModuleBytes, writable: false);
			return TryLoadInternal(image, options: PEStreamOptions.IsLoadedImage);
		}
		catch
		{
			return null;
		}
	}

	private static ModuleMetadataReader? TryLoadInternal(Stream assemblyStream, string? assemblyPath = null, PEStreamOptions options = PEStreamOptions.Default)
	{
		PEReader? peReader = null;
		try
		{
			peReader = new PEReader(assemblyStream, options | PEStreamOptions.PrefetchEntireImage);
			var result = new ModuleMetadataReader(peReader);

			// Look for debug directory entries
			DebugDirectoryEntry codeViewEntry = default;
			DebugDirectoryEntry embeddedPdbEntry = default;

			foreach (var entry in peReader.ReadDebugDirectory())
			{
				if (entry.Type == DebugDirectoryEntryType.CodeView)
				{
					// Check for Portable PDB magic number
					const ushort PortableCodeViewVersionMagic = 0x504d;
					if (entry.MinorVersion == PortableCodeViewVersionMagic)
					{
						codeViewEntry = entry;
					}
				}
				else if (entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
				{
					embeddedPdbEntry = entry;
				}
			}

			// Try CodeView (external PDB file) first
			if (codeViewEntry.DataSize != 0)
			{
				result.TryLoadFromCodeView(codeViewEntry, assemblyPath);
			}

			// Try embedded PDB
			if (embeddedPdbEntry.DataSize != 0)
			{
				result.TryLoadEmbeddedPdb(embeddedPdbEntry);
			}

			if (result.HasSymbols is false)
			{
				result.TryLoadWindowsPdb(assemblyPath);
			}

			return result;
		}
		catch
		{
			peReader?.Dispose();
			return null;
		}
	}

	private bool TryLoadFromCodeView(DebugDirectoryEntry codeViewEntry, string? assemblyPath)
	{
		MetadataReaderProvider? provider = null;
		try
		{
			var codeViewData = _peReader.ReadCodeViewDebugDirectoryData(codeViewEntry);
			var pdbPath = codeViewData.Path;

			// Try PDB in same directory as assembly
			var assemblyDir = Path.GetDirectoryName(assemblyPath);
			if (assemblyDir is not null)
			{
				var pdbFileName = Path.GetFileName(pdbPath);
				pdbPath = Path.Combine(assemblyDir, pdbFileName);
			}

			if (!File.Exists(pdbPath))
				return false;

			// Don't need to dispose stream, FromPortablePdbStream disposes of it internally
			var pdbStream = File.OpenRead(pdbPath);
			provider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
			var reader = provider.GetMetadataReader();

			// Validate PDB matches assembly
			var pdbId = new BlobContentId(reader.DebugMetadataHeader!.Id);
			var expectedId = new BlobContentId(codeViewData.Guid, codeViewEntry.Stamp);

			if (codeViewData.Age == 1 && pdbId == expectedId)
			{
				SetPdbProvider(provider, pdbPath);
				return true;
			}

			// PDB doesn't match, dispose and return null
			provider.Dispose();
			return false;
		}
		catch
		{
			provider?.Dispose();
			return false;
		}
	}

	/// <summary>
	/// Loads the Windows PDB that the image names, which the C++ compiler writes for C++/CLI. It is converted to a portable
	/// one in memory, so that everything else reads one format only.
	/// </summary>
	private bool TryLoadWindowsPdb(string? assemblyPath)
	{
		try
		{
			if (FindWindowsPdb(_peReader, assemblyPath) is not var (pdb, path)) return false;
			SetPdbProvider(WindowsPdbConverter.Convert(pdb, _peMetadataReader), path);
			return true;
		}
		catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	/// <summary>The Windows PDB of an image, managed or not; null when there is none that belongs to it</summary>
	internal static WindowsPdbFile? TryReadWindowsPdb(PEReader image, string imagePath) => FindWindowsPdb(image, imagePath)?.Pdb;

	private static (WindowsPdbFile Pdb, string Path)? FindWindowsPdb(PEReader image, string? imagePath)
	{
		// A portable PDB has a mark in the version of its entry
		foreach (var entry in image.ReadDebugDirectory().Where(entry => entry is { Type: DebugDirectoryEntryType.CodeView, IsPortableCodeView: false }))
		{
			var codeViewData = image.ReadCodeViewDebugDirectoryData(entry);
			var besideImage = Path.GetDirectoryName(imagePath) is { } directory
				? Path.Combine(directory, codeViewData.Path[(codeViewData.Path.LastIndexOfAny(['/', '\\']) + 1)..])
				: null;
			// The linker leaves the PDB where it built the library, which may have been copied without it
			foreach (var pdbPath in new[] { besideImage, codeViewData.Path })
			{
				// Not one on another machine: a file does not decide which servers a debugger talks to
				if (pdbPath is null || (pdbPath != besideImage && IsNetworkPath(pdbPath)) || File.Exists(pdbPath) is false || ReadWindowsPdb(pdbPath) is not { } pdb) continue;
				if (pdb.Id == codeViewData.Guid && pdb.Age == codeViewData.Age) return (pdb, pdbPath);
			}
		}
		return null;
	}

	/// <summary>Whether Windows may ask another machine for the path: it starts with two separators of either kind.</summary>
	public static bool IsNetworkPath(string path) => path is ['/' or '\\', '/' or '\\', ..];

	/// <returns>Null when the file is not a Windows PDB</returns>
	private static WindowsPdbFile? ReadWindowsPdb(string path)
	{
		Span<byte> start = stackalloc byte[32];
		using (var stream = File.OpenRead(path))
		{
			if (WindowsPdbFile.IsWindowsPdb(start[..stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)]) is false) return null;
		}
		return WindowsPdbFile.Read(File.ReadAllBytes(path));
	}

	private bool TryLoadEmbeddedPdb(DebugDirectoryEntry embeddedPdbEntry)
	{
		try
		{
			SetPdbProvider(_peReader.ReadEmbeddedPortablePdbDebugDirectoryData(embeddedPdbEntry), null);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private void SetPdbProvider(MetadataReaderProvider provider, string? pdbPath)
	{
		var reader = provider.GetMetadataReader();
		_pdbProvider?.Dispose();
		_pdbProvider = provider;
		_pdbMetadataReader = reader;
		SymbolFilePath = pdbPath;
		_sequencePointsByDocument = null;
	}

	/// <summary>
	/// Adds a portable-PDB EnC delta to the symbol view. A portable-PDB delta's EncMap names aggregate
	/// <see cref="HandleKind.MethodDebugInformation"/> rows, while the delta table itself is dense; map
	/// each EncMap entry to its ordinal in that table before replacing the corresponding method view.
	/// </summary>
	public bool TryApplyPdbDelta(byte[] pdbDelta, IReadOnlyList<int> updatedMethodTokens, out string? error)
	{
		error = null;
		if (pdbDelta.Length == 0 || updatedMethodTokens.Count == 0) return true;
		if (_pdbMetadataReader is null)
		{
			error = "The module has no baseline portable PDB.";
			return false;
		}

		MetadataReaderProvider? provider = null;
		try
		{
			provider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(pdbDelta));
			var deltaReader = provider.GetMetadataReader();
			var methodDebugInformationRows = 0;
			var mappedMethods = new Dictionary<int, MethodDebugInformation>();
			foreach (var mappedHandle in deltaReader.GetEditAndContinueMapEntries())
			{
				if (mappedHandle.Kind is not HandleKind.MethodDebugInformation) continue;
				methodDebugInformationRows++;
				var methodToken = unchecked((int)0x06000000) | MetadataTokens.GetRowNumber(mappedHandle);
				var deltaHandle = MetadataTokens.MethodDebugInformationHandle(methodDebugInformationRows);
				mappedMethods[methodToken] = deltaReader.GetMethodDebugInformation(deltaHandle);
			}
			var replacements = new Dictionary<int, (MetadataReader Reader, MethodDebugInformation DebugInfo)>();
			foreach (var methodToken in updatedMethodTokens.Distinct())
			{
				if (!mappedMethods.TryGetValue(methodToken, out var debugInfo))
					throw new BadImageFormatException($"The PDB delta does not contain method 0x{methodToken:X8}.");
				replacements[methodToken] = (deltaReader, debugInfo);
			}

			_pdbDeltaProviders.Add(provider);
			_pdbDeltaReaders.Add(deltaReader);
			foreach (var (methodToken, debugInfo) in replacements) _updatedMethodDebugInfo[methodToken] = debugInfo;
			provider = null;
			return true;
		}
		catch (Exception ex) when (ex is BadImageFormatException or ArgumentException)
		{
			error = ex.Message;
			return false;
		}
		finally
		{
			provider?.Dispose();
		}
	}

	/// <param name="metadata">The module's whole metadata after a delta, in a pinned array</param>
	internal unsafe void SetUpdatedMetadata(byte[] metadata)
	{
		_updatedMetadataReader = new MetadataReader((byte*)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(metadata, 0), metadata.Length);
		_updatedMetadata = metadata;
	}

	/// <summary>The reader with the scopes, locals and constants of a method: of the last delta that updated it, else the baseline's.</summary>
	internal MetadataReader? GetPdbReaderOfMethod(int methodToken) =>
		_updatedMethodDebugInfo.TryGetValue(methodToken, out var updated) ? updated.Reader : _pdbMetadataReader;

	private bool TryGetMethodDebugInformation(int methodToken, out MetadataReader reader, out MethodDebugInformation debugInfo)
	{
		if (_updatedMethodDebugInfo.TryGetValue(methodToken, out var updated))
		{
			reader = updated.Reader;
			debugInfo = updated.DebugInfo;
			return true;
		}
		if (_pdbMetadataReader is null)
		{
			reader = null!;
			debugInfo = default;
			return false;
		}
		reader = _pdbMetadataReader;
		debugInfo = reader.GetMethodDebugInformation(MetadataTokens.MethodDefinitionHandle(methodToken));
		return true;
	}

	/// <summary>A method's sequence point with its document resolved, as the current symbol view (baseline plus deltas) has it.</summary>
	public readonly record struct SequencePointInfo(int Offset, string DocumentPath, int StartLine, int StartColumn, int EndLine, int EndColumn, bool IsHidden);

	/// <summary>
	/// Every sequence point of <paramref name="methodToken"/> in IL order, from the current symbol view. Taken before and
	/// after a PDB delta, the two lists describe one method version each, which is what an active-frame remap maps between.
	/// </summary>
	public IReadOnlyList<SequencePointInfo> GetSequencePoints(int methodToken)
	{
		if (!TryGetMethodDebugInformation(methodToken, out var reader, out var methodDebugInfo) || methodDebugInfo.SequencePointsBlob.IsNil)
			return [];
		var points = new List<SequencePointInfo>();
		foreach (var sp in methodDebugInfo.GetSequencePoints())
		{
			var documentHandle = sp.Document.IsNil ? methodDebugInfo.Document : sp.Document;
			var path = documentHandle.IsNil ? "" : reader.GetString(reader.GetDocument(documentHandle).Name);
			points.Add(new SequencePointInfo(sp.Offset, path, sp.StartLine, sp.StartColumn, sp.EndLine, sp.EndColumn, sp.IsHidden));
		}
		return points;
	}

	public (string sourceFilePath, int startLine, int endLine, int startColumn, int endColumn)? GetSourceLocationForOffset(int methodToken, int ilOffset)
	{
		if (!TryGetMethodDebugInformation(methodToken, out var reader, out var methodDebugInfo)) return null;

		var sequencePoint = GetSequencePointForOffset(methodToken, ilOffset, skipHidden: true);

		if (sequencePoint is null) return null;
		var sp = sequencePoint.Value;

		var spDocument = sp.Document.IsNil ? methodDebugInfo.Document : sp.Document;
		var document = reader.GetDocument(spDocument);
		var documentFilePath = reader.GetString(document.Name);
		return (documentFilePath, sp.StartLine, sp.EndLine, sp.StartColumn, sp.EndColumn);
	}

	/// <summary>
	/// Returns whether the sequence point containing <paramref name="ilOffset"/> is hidden.
	/// Unlike source-location lookup, this must retain hidden points so stepping does not
	/// incorrectly map a compiler-generated async continuation back to prior user code.
	/// </summary>
	public bool IsCurrentSequencePointHidden(int methodToken, int ilOffset) => GetSequencePointForOffset(methodToken, ilOffset)?.IsHidden is true;

	private SequencePoint? GetSequencePointForOffset(int methodToken, int ilOffset, bool skipHidden = false)
	{
		if (!TryGetMethodDebugInformation(methodToken, out _, out var methodDebugInfo)) return null;
		if (methodDebugInfo.SequencePointsBlob.IsNil) return null;

		// PDB sequence points are ordered by offset; retain the last eligible point at or before the IP.
		SequencePoint? currentPoint = null;
		foreach (var sequencePoint in methodDebugInfo.GetSequencePoints())
		{
			if (sequencePoint.Offset > ilOffset) break;
			if (skipHidden && sequencePoint.IsHidden) continue;
			currentPoint = sequencePoint;
		}

		return currentPoint;
	}

	internal ResolvedBreakpoint? ResolveBreakpointAtMethodEntry(int methodToken)
	{
		if (!TryGetMethodDebugInformation(methodToken, out var reader, out var methodDebugInfo)) return null;
		if (methodDebugInfo.SequencePointsBlob.IsNil) return null;
		SequencePoint? sequencePoint = null;
		foreach (var candidate in methodDebugInfo.GetSequencePoints())
		{
			if (candidate.IsHidden) continue;
			sequencePoint = candidate;
			break;
		}
		if (sequencePoint is null) return null;
		var documentHandle = sequencePoint.Value.Document.IsNil ? methodDebugInfo.Document : sequencePoint.Value.Document;
		if (documentHandle.IsNil) return null;
		var document = reader.GetDocument(documentHandle);
		return new ResolvedBreakpoint(methodToken, sequencePoint.Value.Offset, sequencePoint.Value.StartLine, sequencePoint.Value.EndLine,
			sequencePoint.Value.StartColumn, sequencePoint.Value.EndColumn, reader.GetString(document.Name));
	}

	public ImmutableArray<string> GetImportedNamespaces(int methodToken)
	{
		var handle = MetadataTokens.Handle(methodToken);
		if (handle.Kind is not HandleKind.MethodDefinition) throw new ArgumentException("methodToken is not a valid MethodDefinition token");
		var methodHandle = (MethodDefinitionHandle)handle;
		var methodDebugHandle = methodHandle.ToDebugInformationHandle();
		var namespaces = ImmutableArray.CreateBuilder<string>();

		var reader = _pdbMetadataReader;
		if (reader is not null)
		{
			foreach (var scopeHandle in reader.GetLocalScopes(methodDebugHandle))
			{
				var scope = reader.GetLocalScope(scopeHandle);
				var importScope = reader.GetImportScope(scope.ImportScope);
				foreach (var import in importScope.GetImports())
				{
					if (import.Kind == ImportDefinitionKind.ImportNamespace)
					{
						var blobReader = reader.GetBlobReader(import.TargetNamespace);
						var namespaceName = blobReader.ReadUTF8(blobReader.Length);
						namespaces.Add(namespaceName);
					}
				}
			}
		}
		// TODO: I wonder if it is faster to pass a class token of the containing class from the metadata side rather than looking it up here
		var methodDef = _peMetadataReader.GetMethodDefinition(methodHandle);
		var typeDef = methodDef.GetDeclaringType();
		var typeDefObj = _peMetadataReader.GetTypeDefinition(typeDef);
		//var typeNamespace = _peMetadataReader.GetNamespaceDefinition(typeDefObj.NamespaceDefinition);
		var typeNamespaceName = _peMetadataReader.GetString(typeDefObj.Namespace);
		if (string.IsNullOrEmpty(typeNamespaceName) is false && namespaces.Contains(typeNamespaceName) is false)
		{
			namespaces.Add(typeNamespaceName);
		}
		namespaces.Add(""); // global namespace

		return namespaces.ToImmutable();
	}

	public string? GetLocalVariableName(int methodToken, int localIndex, int currentIlOffset)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		var methodHandle = MetadataTokens.MethodDefinitionHandle(methodToken);

		var localScopes = reader.GetLocalScopes(methodHandle);
		foreach (var scopeHandle in localScopes)
		{
			var scope = reader.GetLocalScope(scopeHandle);

			// Only consider scopes that are active at the current IL offset
			if (currentIlOffset < scope.StartOffset || currentIlOffset >= scope.StartOffset + scope.Length)
				continue;

			foreach (var variableHandle in scope.GetLocalVariables())
			{
				var variable = reader.GetLocalVariable(variableHandle);

				if (variable.Index == localIndex)
				{
					if (variable.Attributes is LocalVariableAttributes.DebuggerHidden) return "HIDDEN";
					if (variable.Name.IsNil) return "NIL";
					return reader.GetString(variable.Name);
				}
			}
		}

		return null;
	}

	public string? GetArgumentName(int methodToken, int paramIndex)
	{
		var methodHandle = MetadataTokens.MethodDefinitionHandle(methodToken);
		var methodDef = _peMetadataReader.GetMethodDefinition(methodHandle);

		var parameters = methodDef.GetParameters();

		int currentIndex = 0;
		foreach (var paramHandle in parameters)
		{
			if (currentIndex == paramIndex)
			{
				var param = _peMetadataReader.GetParameter(paramHandle);

				if (param.Name.IsNil) return null;
				return _peMetadataReader.GetString(param.Name);
			}
			currentIndex++;
		}

		return null;
	}

	public (int ilStartOffset, int ilEndOffset)? GetStartAndEndSequencePointIlOffsetsForIlOffset(int methodToken, int ip)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		var methodHandle = MetadataTokens.MethodDefinitionHandle(methodToken);
		var debugInfo = reader.GetMethodDebugInformation(methodHandle);

		if (debugInfo.SequencePointsBlob.IsNil) return null;

		// Get valid, ordered sequence points
		var points = debugInfo
			.GetSequencePoints()
			.Where(sp => sp.StartLine != 0 && sp.IsHidden is false)
			.OrderBy(sp => sp.Offset)
			.Cast<SequencePoint?>()
			.ToList();

		if (points.Count is 0) return null;

		// Find the last point at or before the IP
		var startPoint = points.LastOrDefault(sp => sp!.Value.Offset <= ip); // e.g. ip = 0, it is possible that there is no matching sequence point

		// Find the first point after the IP
		var endPoint = points.FirstOrDefault(sp => sp!.Value.Offset > ip);

		var ilStartOffset = startPoint?.Offset ?? ip;
		var ilEndOffset = endPoint?.Offset ?? ilStartOffset;

		// Calling method will handle when ilEndOffset == ilStartOffset, and change it to method size
		return (ilStartOffset, ilEndOffset);
	}

	public (int currentIlOffset, int? nextUserCodeIlOffset) GetFrameCurrentIlOffsetAndNextUserCodeIlOffset(ICorDebugILFrame ilFrame)
	{
		var method = ilFrame.Function;
		var code = method.ILCode;
		var methodToken = method.Token;
		var ipResult = ilFrame.IP;
		if (ipResult.pMappingResult is CorDebugMappingResult.MAPPING_UNMAPPED_ADDRESS or CorDebugMappingResult.MAPPING_NO_INFO)
		{
			throw new InvalidOperationException("IL Frame IP is unmapped or has no info");
		}
		var nextUserCodeIlOffset = GetNextUserCodeIlOffset(methodToken, ipResult.pnOffset);
		return (ipResult.pnOffset, nextUserCodeIlOffset);
	}

	public int? GetNextUserCodeIlOffset(int methodToken, int currentIlOffset)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		var methodHandle = MetadataTokens.MethodDefinitionHandle(methodToken);
		var debugInfo = reader.GetMethodDebugInformation(methodHandle);
		foreach (var sequencePoint in debugInfo.GetSequencePoints())
		{
			if (sequencePoint.StartLine is 0 or SequencePoint.HiddenLine)
				continue;

			if (sequencePoint.Offset >= currentIlOffset)
			{
				var nextUserCodeIlOffset = sequencePoint.Offset;
				return nextUserCodeIlOffset;
			}
		}
		return null;
	}

	// Guid for async method stepping information from Roslyn
	// https://github.com/dotnet/roslyn/blob/afd10305a37c0ffb2cfb2c2d8446154c68cfa87a/src/Dependencies/CodeAnalysis.Debugging/PortableCustomDebugInfoKinds.cs#L13
	private static readonly Guid _asyncMethodSteppingInformationBlob = new("54FD2AC5-E925-401A-9C2A-F94F171072F8");

	/// <summary>
	/// Get async method stepping information for a method.
	/// This includes await block yield/resume offsets and last user code IL offset.
	/// </summary>
	/// <param name="methodToken">Method token</param>
	/// <returns>Async method stepping info if method has await blocks, null otherwise</returns>
	/// <summary>
	/// The MoveNext of the state machine that an async kick-off method starts, from the method's [AsyncStateMachine(typeof(...))] attribute
	/// </summary>
	/// <remarks>
	/// Plain metadata, so it needs no PDB. Null for any other method, iterators included: their attribute is IteratorStateMachine
	/// </remarks>
	public int? GetAsyncStateMachineMoveNextMethod(int kickoffMethodToken)
	{
		var reader = _peMetadataReader;
		var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(kickoffMethodToken));
		foreach (var attributeHandle in method.GetCustomAttributes())
		{
			var attribute = reader.GetCustomAttribute(attributeHandle);
			if (GetAttributeTypeFullName(reader, attribute) != "System.Runtime.CompilerServices.AsyncStateMachineAttribute") continue;

			// Fixed argument: the state machine type, serialized by name ("Namespace.Outer+<M>d__0")
			var blobReader = reader.GetBlobReader(attribute.Value);
			if (blobReader.ReadUInt16() is not 1) return null;
			var stateMachineTypeName = blobReader.ReadSerializedString();
			if (stateMachineTypeName is null) return null;
			if (stateMachineTypeName.IndexOf(',') is var assemblySeparator and >= 0) stateMachineTypeName = stateMachineTypeName[..assemblySeparator];
			var stateMachineName = stateMachineTypeName[(stateMachineTypeName.LastIndexOf('+') + 1)..];

			// The compiler nests the state machine in the kick-off method's type
			foreach (var nestedTypeHandle in reader.GetTypeDefinition(method.GetDeclaringType()).GetNestedTypes())
			{
				var nestedType = reader.GetTypeDefinition(nestedTypeHandle);
				if (reader.GetString(nestedType.Name) != stateMachineName) continue;
				foreach (var methodHandle in nestedType.GetMethods())
				{
					if (reader.GetString(reader.GetMethodDefinition(methodHandle).Name) is "MoveNext") return MetadataTokens.GetToken(methodHandle);
				}
			}
			return null;
		}
		return null;
	}

	private static string? GetAttributeTypeFullName(MetadataReader reader, CustomAttribute attribute)
	{
		var attributeType = attribute.Constructor.Kind switch
		{
			HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
			HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
			_ => default
		};
		return attributeType.Kind switch
		{
			HandleKind.TypeReference when reader.GetTypeReference((TypeReferenceHandle)attributeType) is var typeReference =>
				$"{reader.GetString(typeReference.Namespace)}.{reader.GetString(typeReference.Name)}",
			HandleKind.TypeDefinition when reader.GetTypeDefinition((TypeDefinitionHandle)attributeType) is var typeDefinition =>
				$"{reader.GetString(typeDefinition.Namespace)}.{reader.GetString(typeDefinition.Name)}",
			_ => null
		};
	}

	public AsyncMethodSteppingInfo? GetAsyncMethodSteppingInfo(int methodToken)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		var methodHandle = MetadataTokens.MethodDefinitionHandle(methodToken);
		//var methodDebugInfoHandle = methodHandle.ToDebugInformationHandle();
		var entityHandle = MetadataTokens.EntityHandle(methodToken);

		var result = new AsyncMethodSteppingInfo();
		bool foundOffset = false;
		foreach (var cdiHandle in reader.GetCustomDebugInformation(entityHandle))
		{
			var cdi = reader.GetCustomDebugInformation(cdiHandle);

			if (reader.GetGuid(cdi.Kind) == _asyncMethodSteppingInformationBlob)
			{
				var blobReader = reader.GetBlobReader(cdi.Value);

				// Skip catch_handler_offset
				blobReader.ReadUInt32();

				// Read yield_offset, resume_offset, compressed_token tuples
				while (blobReader.Offset < blobReader.Length)
				{
					var yieldOffset = blobReader.ReadUInt32();
					var resumeOffset = blobReader.ReadUInt32();
					var token = (uint)blobReader.ReadCompressedInteger();

					result.AwaitInfos.Add(new AsyncAwaitInfo(yieldOffset, resumeOffset));
				}
			}
		}

		if (result.AwaitInfos.Count == 0)
			return null;

		// Find last IL offset for user code in this method
		var debugInfo = reader.GetMethodDebugInformation(methodHandle);
		var kickoffMethod = debugInfo.GetStateMachineKickoffMethod();
		if (kickoffMethod.IsNil is false) result.KickoffMethodToken = MetadataTokens.GetToken(kickoffMethod);

		if (!debugInfo.SequencePointsBlob.IsNil)
		{
			foreach (var sp in debugInfo.GetSequencePoints())
			{
				// Skip hidden sequence points and invalid lines
				if (sp.StartLine == 0 || sp.IsHidden || sp.Offset < 0)
					continue;

				result.LastUserCodeIlOffset = sp.Offset;
				foundOffset = true;
			}
		}

		if (!foundOffset)
			return null;

		return result;
	}

	/// <summary>
	/// Get all source files referenced in the PDB
	/// </summary>
	public IEnumerable<string> GetSourceFiles()
	{
		var reader = _pdbMetadataReader;
		if (reader is null) yield break;
		foreach (var handle in reader.Documents)
		{
			var document = reader.GetDocument(handle);
			yield return reader.GetString(document.Name);
		}
	}

	public void Dispose()
	{
		foreach (var provider in _pdbDeltaProviders) provider.Dispose();
		_pdbProvider?.Dispose();
		_peReader.Dispose();
	}
}
