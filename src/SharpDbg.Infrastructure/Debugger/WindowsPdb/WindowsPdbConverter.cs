using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpDbg.Infrastructure.Debugger.WindowsPdb;

/// <summary>Makes a portable PDB in memory of the methods, lines and locals of a Windows PDB.</summary>
internal static class WindowsPdbConverter
{
	/// <summary>The end of a line whose columns the compiler did not write, as that of C++ does not; clients cut it off at the line's end.</summary>
	internal const int EndOfLine = 0xfffe;
	// The line of code without source, and that of code a debugger steps through
	private const int HiddenLine = 0xfeefee, StepThroughLine = 0xf00f00;

	private static readonly Guid CPlusPlusLanguage = new("3a12d0b7-c26c-11d0-b442-00a0244a1dd2");
	private static readonly Guid Md5 = new("406ea660-64cf-4c82-b6f0-42d48172a799");
	private static readonly Guid Sha1 = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");
	private static readonly Guid Sha256 = new("8829d00f-11b8-4213-878b-770e8597ac16");

	public static MetadataReaderProvider Convert(WindowsPdbFile pdb, MetadataReader module)
	{
		var metadata = new MetadataBuilder();
		// Row 0 is no method, and one that several object files have, such as an inline method, is in the PDB several times
		var methods = new WindowsPdbMethod?[module.MethodDefinitions.Count + 1];
		foreach (var method in pdb.Methods)
		{
			var row = method.Token & 0xffffff;
			if (method.Token >>> 24 is not 0x06 || row is 0 || row >= methods.Length) continue;
			if (methods[row] is null || (methods[row]!.Lines.Count is 0 && method.Lines.Count > 0)) methods[row] = method;
		}

		var documents = new Dictionary<WindowsPdbDocument, DocumentHandle>();
		var importScope = metadata.AddImportScope(default, default);
		for (var row = 1; row < methods.Length; row++)
		{
			var handle = MetadataTokens.MethodDefinitionHandle(row);
			if (methods[row] is not { } method)
			{
				metadata.AddMethodDebugInformation(default, default);
				continue;
			}
			AddSequencePoints(metadata, documents, method);
			AddScopes(metadata, handle, importScope, method.Scope);
		}

		var builder = new BlobBuilder();
		new PortablePdbBuilder(metadata, module.GetTableRowCounts(), entryPoint: default, _ => new BlobContentId(pdb.Id, 1)).Serialize(builder);
		return MetadataReaderProvider.FromPortablePdbImage(builder.ToImmutableArray());
	}

	private static ImmutableArray<int> GetTableRowCounts(this MetadataReader module)
	{
		var counts = ImmutableArray.CreateBuilder<int>(MetadataTokens.TableCount);
		for (var table = 0; table < MetadataTokens.TableCount; table++) counts.Add(table <= (int)TableIndex.GenericParamConstraint ? module.GetTableRowCount((TableIndex)table) : 0);
		return counts.MoveToImmutable();
	}

	private static void AddSequencePoints(MetadataBuilder metadata, Dictionary<WindowsPdbDocument, DocumentHandle> documents, WindowsPdbMethod method)
	{
		var points = method.Lines.Where(line => line.Offset >= 0).OrderBy(line => line.Offset).DistinctBy(line => line.Offset).ToList();
		if (points.Count is 0)
		{
			metadata.AddMethodDebugInformation(default, default);
			return;
		}

		var blob = new BlobBuilder();
		blob.WriteCompressedInteger(0); // The signature of the locals is in the method's body
		var document = points[0].Document;
		var oneDocument = points.TrueForAll(point => point.Document == document);
		if (oneDocument is false) blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(GetDocument(metadata, documents, document)));
		var current = document;
		var previousOffset = 0;
		(int Line, int Column)? previousStart = null;
		for (var i = 0; i < points.Count; i++)
		{
			var point = points[i];
			if (point.Document != current)
			{
				current = point.Document;
				blob.WriteCompressedInteger(0);
				blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(GetDocument(metadata, documents, current)));
			}
			// 0 after the first point means another document, but no two points have one offset here
			blob.WriteCompressedInteger(i is 0 ? point.Offset : point.Offset - previousOffset);
			previousOffset = point.Offset;

			if (point.StartLine is 0 or HiddenLine or StepThroughLine)
			{
				blob.WriteCompressedInteger(0);
				blob.WriteCompressedInteger(0);
				continue;
			}
			var startColumn = Math.Max(1, point.StartColumn);
			var endColumn = point.EndColumn;
			var endLine = point.EndLine;
			if (point.StartColumn is 0 || endLine < point.StartLine || (endLine == point.StartLine && endColumn <= startColumn))
			{
				endLine = Math.Max(endLine, point.StartLine);
				endColumn = EndOfLine;
			}
			blob.WriteCompressedInteger(endLine - point.StartLine);
			if (endLine == point.StartLine) blob.WriteCompressedInteger(endColumn - startColumn);
			else blob.WriteCompressedSignedInteger(endColumn - startColumn);
			if (previousStart is { } start)
			{
				blob.WriteCompressedSignedInteger(point.StartLine - start.Line);
				blob.WriteCompressedSignedInteger(startColumn - start.Column);
			}
			else
			{
				blob.WriteCompressedInteger(point.StartLine);
				blob.WriteCompressedInteger(startColumn);
			}
			previousStart = (point.StartLine, startColumn);
		}
		metadata.AddMethodDebugInformation(oneDocument ? GetDocument(metadata, documents, document) : default, metadata.GetOrAddBlob(blob));
	}

	private static DocumentHandle GetDocument(MetadataBuilder metadata, Dictionary<WindowsPdbDocument, DocumentHandle> documents, WindowsPdbDocument document)
	{
		if (documents.TryGetValue(document, out var handle)) return handle;
		var algorithm = document.HashKind switch { 1 => Md5, 2 => Sha1, 3 => Sha256, _ => Guid.Empty };
		return documents[document] = metadata.AddDocument(
			metadata.GetOrAddDocumentName(document.Path),
			algorithm == Guid.Empty ? default : metadata.GetOrAddGuid(algorithm),
			algorithm == Guid.Empty ? default : metadata.GetOrAddBlob(document.Hash),
			metadata.GetOrAddGuid(document.Language == Guid.Empty ? CPlusPlusLanguage : document.Language));
	}

	private static void AddScopes(MetadataBuilder metadata, MethodDefinitionHandle method, ImportScopeHandle importScope, WindowsPdbScope root)
	{
		// The format wants an outer scope before its inner ones, and those in the order of their code
		foreach (var scope in Flatten(root).OrderBy(scope => scope.Offset).ThenByDescending(scope => scope.Length))
		{
			if (scope.Length <= 0 || (scope.Locals.Count is 0 && scope != root)) continue;
			var firstVariable = MetadataTokens.LocalVariableHandle(metadata.GetRowCount(TableIndex.LocalVariable) + 1);
			foreach (var local in scope.Locals)
			{
				if (local.Slot is < 0 or > ushort.MaxValue) continue;
				metadata.AddLocalVariable(local.IsCompilerGenerated ? LocalVariableAttributes.DebuggerHidden : LocalVariableAttributes.None, local.Slot, metadata.GetOrAddString(local.Name));
			}
			metadata.AddLocalScope(method, importScope, firstVariable, MetadataTokens.LocalConstantHandle(1), scope.Offset, scope.Length);
		}

		static IEnumerable<WindowsPdbScope> Flatten(WindowsPdbScope scope) => scope.Scopes.SelectMany(Flatten).Prepend(scope);
	}
}
