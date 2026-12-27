using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace SharpDbg.Infrastructure.Debugger;

// 🤖
public partial class ModuleMetadataReader
{
	private sealed record MethodCandidate(
	int Token,
	SequencePoint FirstSp,      // smallest End where EndLine >= line (next-line snapping)
	SequencePoint LastSp,       // largest End where EndLine >= line
	SequencePoint? CoveringSp)  // latest Start where the requested source position is covered
	{
		public bool CoversLine => CoveringSp.HasValue;
	}

	/// The document a breakpoint path names, see <see cref="SourceDocumentMatch"/>. Null when no document has the file's name,
	/// a relative path's folders do not all match, or an absolute path names a different file that exists on disk
	public SourceDocumentMatch? FindDocument(string sourceFilePath)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		var requested = new RequestedSourcePath(sourceFilePath);
		SourceDocumentMatch? best = null;
		foreach (var handle in reader.Documents)
		{
			if (requested.Match(reader.GetString(reader.GetDocument(handle).Name), handle) is not { } match) continue;
			if (best is null || match.IsBetterThan(best.Value)) best = match;
		}
		return best;
	}

	public ResolvedBreakpoint? ResolveBreakpoint(SourceDocumentMatch document, int line, int? column = null)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		var docPath = reader.GetString(reader.GetDocument(document.Handle).Name);
		// Methods replaced by Edit and Continue take their sequence points from the delta PDB, the others from the baseline
		var baseline = GetSequencePointsByDocument(reader).TryGetValue(document.Handle, out var sequencePoints)
			? sequencePoints.Where(entry => _updatedMethodDebugInfo.ContainsKey(entry.MethodToken) is false).ToList()
			: [];
		var candidates = CollectCandidates(baseline, line, column);
		foreach (var (methodToken, updated) in _updatedMethodDebugInfo)
			candidates.AddRange(CollectCandidates(UpdatedSequencePoints(updated.Reader, methodToken, updated.DebugInfo, docPath), line, column));
		if (candidates.Count == 0) return null;

		var covering = candidates.Where(c => c.CoversLine).ToList();

		if (covering.Count == 0)
			return candidates
				.OrderBy(c => c.FirstSp.Start())
				.Select(c => NewResolvedBreakpoint(c.Token, c.FirstSp, docPath))
				.FirstOrDefault();

		if (covering.Count == 1) return NewResolvedBreakpoint(covering[0].Token, covering[0].CoveringSp!.Value, docPath);

		// Keep only the candidates whose covering SP starts latest — i.e. whose SP most
		// specifically matches the target line from above or at.  This naturally picks the
		// innermost lambda when the enclosing method only covers the line via a large
		// spanning SP (e.g. a delegate-assignment SP that spans the whole lambda body),
		// without needing explicit case analysis.
		//
		// A line breakpoint (no column) is different when a covering SP starts on the requested line itself: the line then
		// holds the start of a statement, and a lambda written inside that statement starts later on the same line
		// (var doubled = numbers.Select(n => n * 2).ToArray();). The author of a line breakpoint means the statement, which
		// runs once, not the lambda body, which runs per element; the lambda is reached with a column. So among the SPs
		// starting on the line the earliest wins, and the spanning-SP rule above applies only when none starts there.
		var startingOnLine = column is null ? covering.Where(c => c.CoveringSp!.Value.StartLine == line).ToList() : [];
		List<MethodCandidate> primary;
		if (startingOnLine.Count > 0)
		{
			var minCoverStart = startingOnLine.Min(c => c.CoveringSp!.Value.Start());
			primary = startingOnLine.Where(c => c.CoveringSp!.Value.Start() == minCoverStart).ToList();
		}
		else
		{
			var maxCoverStart = covering.Max(c => c.CoveringSp!.Value.Start());
			primary = covering.Where(c => c.CoveringSp!.Value.Start() == maxCoverStart).ToList();
		}

		if (primary.Count == 1) return NewResolvedBreakpoint(primary[0].Token, primary[0].CoveringSp!.Value, docPath);

		// https://github.com/Samsung/netcoredbg/blob/8b8b22200fecdb1aec5f47af63215462d8c79a4b/src/managed/SymbolReader.cs#L801-L817

		// Only reach here when multiple methods have a covering SP starting at the exact
		// same source position — the same-line lambda case (e.g. items.Select(i => i * 2)).
		// Apply netcoredbg's two-case containment check for that narrow scenario.
		var sorted = primary.OrderBy(c => c.FirstSp.Start()).ToList();
		var outer = sorted[^2];
		var nested = sorted[^1];

		// Case 1: lambda range fully inside outer's first SP → BP is on the call-site line
		if (nested.FirstSp.Start() > outer.FirstSp.Start() &&
			nested.LastSp.End() < outer.FirstSp.End())
			return NewResolvedBreakpoint(outer.Token, outer.CoveringSp!.Value, docPath);

		// Case 2: outer's first SP ends after nested's -> BP is closer to the lambda body
		if (outer.FirstSp.End() > nested.FirstSp.End())
			return NewResolvedBreakpoint(nested.Token, nested.CoveringSp!.Value, docPath);

		return NewResolvedBreakpoint(outer.Token, outer.CoveringSp!.Value, docPath);
	}

	/// <summary>
	/// The location in every OTHER method whose sequence points cover the requested position, for a document that is not the language of the compiled
	/// code (XAML, Razor: the code reaches the PDB through <c>#line</c>). <see cref="ResolveBreakpoint"/> picks one method per line, a rule made for a lambda
	/// on the same line as its enclosing call; such a document maps one source line onto several generated methods (the element's own statements, the
	/// bodies generated for its expressions) and the author means all of them. Empty for an ordinary source file.
	/// </summary>
	public ImmutableArray<ResolvedBreakpoint> ResolveAdditionalBreakpoints(SourceDocumentMatch document, int line, int? column, ResolvedBreakpoint primary)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return ImmutableArray<ResolvedBreakpoint>.Empty;
		var docPath = reader.GetString(reader.GetDocument(document.Handle).Name);
		if (IsCompiledLanguageDocument(docPath) || GetSequencePointsByDocument(reader).TryGetValue(document.Handle, out var sequencePoints) is false)
			return ImmutableArray<ResolvedBreakpoint>.Empty;
		var others = sequencePoints.Where(entry => entry.MethodToken != primary.MethodToken && _updatedMethodDebugInfo.ContainsKey(entry.MethodToken) is false).ToList();
		return [.. CollectCandidates(others, line, column).Where(c => c.CoversLine).Select(c => NewResolvedBreakpoint(c.Token, c.CoveringSp!.Value, docPath))];
	}

	private static bool IsCompiledLanguageDocument(string documentPath) =>
		Path.GetExtension(documentPath).ToLowerInvariant() is ".cs" or ".vb" or ".fs" or ".fsi" or ".fsx";

	private static List<MethodCandidate> CollectCandidates(List<(int MethodToken, SequencePoint SequencePoint)> sequencePoints, int line, int? column)
	{
		var candidates = new List<MethodCandidate>();
		int currentToken = 0;
		SequencePoint? firstSp = null;
		SequencePoint? lastSp = null;
		SequencePoint? coveringSp = null;

		foreach (var (token, sp) in sequencePoints)
		{
			if (token != currentToken)
			{
				if (firstSp is not null) candidates.Add(new MethodCandidate(currentToken, firstSp.Value, lastSp!.Value, coveringSp));
				currentToken = token;
				firstSp = null;
				lastSp = null;
				coveringSp = null;
			}

			if (sp.IsBeforeRequestedPosition(line, column)) continue;

			if (firstSp is null || sp.End() < firstSp.Value.End()) firstSp = sp;
			if (lastSp is null || sp.End() > lastSp.Value.End()) lastSp = sp;

			if (sp.CoversRequestedPosition(line, column) && sp.ShouldReplaceCoveringSequencePoint(coveringSp, column))
				coveringSp = sp;
		}

		if (firstSp is not null) candidates.Add(new MethodCandidate(currentToken, firstSp.Value, lastSp!.Value, coveringSp));
		return candidates;
	}
	private static List<(int MethodToken, SequencePoint SequencePoint)> UpdatedSequencePoints(MetadataReader reader, int methodToken, MethodDebugInformation info, string documentPath)
	{
		if (info.SequencePointsBlob.IsNil) return [];
		var result = new List<(int MethodToken, SequencePoint SequencePoint)>();
		foreach (var sp in info.GetSequencePoints())
		{
			if (sp.IsHidden) continue;
			var spDoc = sp.Document.IsNil ? info.Document : sp.Document;
			if (SameDocumentPath(reader.GetString(reader.GetDocument(spDoc).Name), documentPath)) result.Add((methodToken, sp));
		}
		return result;
	}

	private static bool SameDocumentPath(string left, string right) =>
		string.Equals(left, right, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

	private static ResolvedBreakpoint NewResolvedBreakpoint(int token, SequencePoint sp, string docPath) =>
		new(token, sp.Offset, sp.StartLine, sp.EndLine, sp.StartColumn, sp.EndColumn, docPath);
}

/// How well a PDB document matches the path a breakpoint was set with. The exact path wins; otherwise the document whose
/// path ends in the most of the requested path's components, e.g. a PDB built elsewhere ('/_/src/Program.cs') still matches
/// 'C:/repo/src/Program.cs', and over '/_/src/folder/Program.cs'. Equally good matches go to the shortest path.
public readonly record struct SourceDocumentMatch(DocumentHandle Handle, bool IsExact, int MatchingComponents, int PathLength)
{
	private static readonly StringComparison PathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

	public bool IsBetterThan(SourceDocumentMatch other)
	{
		if (IsExact != other.IsExact) return IsExact;
		if (MatchingComponents != other.MatchingComponents) return MatchingComponents > other.MatchingComponents;
		return PathLength < other.PathLength;
	}

	/// The path's folder and file names, with '.' and '..' applied. A leading '..' has no folder to remove and is dropped.
	internal static List<string> GetPathComponents(string path)
	{
		var result = new List<string>();
		foreach (var component in path.Split('/', '\\'))
		{
			if (component is "" or ".") continue;
			if (component is "..")
			{
				if (result.Count > 0) result.RemoveAt(result.Count - 1);
				continue;
			}
			result.Add(component);
		}
		return result;
	}

	internal static bool IsRelativePath(string path)
	{
		if (path.StartsWith('/') || path.StartsWith('\\')) return false;
		return path is not [_, ':', ..]; // e.g. 'C:'
	}

	internal static bool SamePath(List<string> left, List<string> right) =>
		left.Count == right.Count && CountMatchingTrailingComponents(left, right) == left.Count;

	internal static int CountMatchingTrailingComponents(List<string> left, List<string> right)
	{
		var count = 0;
		while (count < left.Count && count < right.Count && string.Equals(left[^(count + 1)], right[^(count + 1)], PathComparison))
		{
			count++;
		}
		return count;
	}
}

internal readonly record struct LineCol(int Line, int Column) : IComparable<LineCol>
{
	public int CompareTo(LineCol other)
	{
		var c = Line.CompareTo(other.Line);
		return c != 0 ? c : Column.CompareTo(other.Column);
	}
	public static bool operator <(LineCol a, LineCol b) => a.CompareTo(b) < 0;
	public static bool operator >(LineCol a, LineCol b) => a.CompareTo(b) > 0;
	public static bool operator <=(LineCol a, LineCol b) => a.CompareTo(b) <= 0;
	public static bool operator >=(LineCol a, LineCol b) => a.CompareTo(b) >= 0;
}

file static class LineColExtensions
{
	public static LineCol Start(this SequencePoint sp) => new(sp.StartLine, sp.StartColumn);
	public static LineCol End(this SequencePoint sp) => new(sp.EndLine, sp.EndColumn);
}
file static class SequencePointExtensions
{
	public static bool IsBeforeRequestedPosition(this SequencePoint sp, int requestedLine, int? requestedColumn)
	{
		return requestedColumn is null
			? sp.EndLine < requestedLine
			: sp.End() < new LineCol(requestedLine, requestedColumn.Value);
	}

	public static bool CoversRequestedPosition(this SequencePoint sp, int requestedLine, int? requestedColumn)
	{
		return requestedColumn is null
			? sp.StartLine <= requestedLine
			: new LineCol(requestedLine, requestedColumn.Value) is var requestedPosition && sp.Start() <= requestedPosition && requestedPosition <= sp.End();
	}

	public static bool ShouldReplaceCoveringSequencePoint(this SequencePoint sp, SequencePoint? coveringSp, int? requestedColumn)
	{
		if (coveringSp is null) return true;

		return requestedColumn is null
			? sp.StartLine > coveringSp.Value.StartLine ||
			  (sp.StartLine == coveringSp.Value.StartLine && sp.StartColumn < coveringSp.Value.StartColumn)
			: sp.Start() > coveringSp.Value.Start();
	}
}

/// <summary>The path of a breakpoint, to be compared with the paths that compilers recorded</summary>
internal sealed class RequestedSourcePath
{
	private readonly List<string> _components;
	private readonly bool _isRelative;
	// The compiler may have recorded the file under another spelling of its path than the client uses, when one of them goes through
	// a symbolic link: macOS's /var is /private/var
	private readonly List<string>? _fileComponents;

	public RequestedSourcePath(string path)
	{
		_components = SourceDocumentMatch.GetPathComponents(path);
		_isRelative = SourceDocumentMatch.IsRelativePath(path);
		_fileComponents = _isRelative || File.Exists(path) is false ? null : SourceDocumentMatch.GetPathComponents(LinkResolver.ResolveLinks(path));
	}

	/// <returns>Null when the document is another file</returns>
	public SourceDocumentMatch? Match(string documentPath, DocumentHandle handle = default)
	{
		if (_components.Count is 0) return null;
		var documentComponents = SourceDocumentMatch.GetPathComponents(documentPath);
		var matchingComponents = SourceDocumentMatch.CountMatchingTrailingComponents(_components, documentComponents);
		if (matchingComponents is 0 && _fileComponents is not null)
			matchingComponents = SourceDocumentMatch.CountMatchingTrailingComponents(_fileComponents, documentComponents); // the file itself is a link
		if (matchingComponents is 0) return null; // not even the file name
		var isExact = _isRelative is false && matchingComponents == _components.Count && matchingComponents == documentComponents.Count;
		// A relative path names its folders, all of which must match: '../wrong_folder/Program.cs' is not 'folder/Program.cs'
		if (_isRelative && matchingComponents < _components.Count) return null;
		// An absolute path that is not the document's path only matches a document whose path is not on this machine, e.g. a PDB built
		// elsewhere or with a path map ('/_/src/Program.cs'). A document that exists on disk is a different file:
		// 'C:/repo/AppB/Program.cs' must not bind to 'C:/repo/AppA/Program.cs'
		if (_isRelative is false && isExact is false && File.Exists(documentPath))
		{
			if (_fileComponents is null) return null;
			var documentFileComponents = SourceDocumentMatch.GetPathComponents(LinkResolver.ResolveLinks(documentPath));
			if (SourceDocumentMatch.SamePath(_fileComponents, documentFileComponents) is false) return null;
			isExact = true;
		}
		return new SourceDocumentMatch(handle, isExact, matchingComponents, documentPath.Length);
	}
}
