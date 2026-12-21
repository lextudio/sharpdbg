using System.Runtime.InteropServices;
using ICorDebugSharp;
using ZLinq;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>The machine code the JIT compiler made of a method</summary>
/// <param name="Chunks">In the order of their native offsets: the runtime can keep code that is rarely used apart from the rest</param>
/// <param name="Lines">By the native offset each starts at. An offset without source, e.g. in the prolog, has a line without a path</param>
public record NativeMethodCode(string MethodName, IReadOnlyList<NativeCodeChunk> Chunks, IReadOnlyList<NativeCodeLine> Lines);
public record NativeCodeChunk(ulong Address, int NativeOffset, byte[] Code);
public record NativeCodeLine(int NativeOffset, string? FilePath, int StartLine, int StartColumn, int EndLine, int EndColumn);

public partial class ManagedDebugger
{
	/// <summary>The code of the method that has the address, if it is on the stack of a thread</summary>
	public NativeMethodCode? GetNativeMethodCode(ulong address)
	{
		GetStoppedProcess();
		foreach (var thread in _threads.Values)
		{
			try
			{
				foreach (var frame in EnumerateFramesForThread(thread.Thread))
				{
					if (frame is not ICorDebugILFrame ilFrame || GetNativeCode(frame) is not { } code) continue;
					var chunks = code.CodeChunks;
					if (chunks.AsValueEnumerable().Any(chunk => address >= chunk.startAddr.Value && address < chunk.startAddr.Value + chunk.length) is false) continue;
					return ReadNativeMethodCode(ilFrame, code, chunks);
				}
			}
			catch (COMException ex)
			{
				_logger?.Invoke($"Error looking for the code at 0x{address:X} on thread {thread.Thread.Id}: {ex.Message}");
			}
		}
		return null;
	}

	/// <summary>The machine code a frame runs. An IL frame's own code is its IL</summary>
	private static ICorDebugCode? GetNativeCode(ICorDebugFrame frame) =>
		frame is ICorDebugNativeFrame nativeFrame && nativeFrame.TryGetCode(out var code) >= 0 && code is { IsIL: false } ? code : null;

	private ulong? GetInstructionAddress(ICorDebugFrame frame)
	{
		try
		{
			if (GetNativeCode(frame) is not { } code) return null;
			var remaining = (uint)((ICorDebugNativeFrame)frame).IP;
			foreach (var chunk in code.CodeChunks)
			{
				if (remaining < chunk.length) return chunk.startAddr.Value + remaining;
				remaining -= chunk.length;
			}
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"The frame's instruction address is not available: {ex.Message}");
		}
		return null;
	}

	private NativeMethodCode ReadNativeMethodCode(ICorDebugILFrame frame, ICorDebugCode code, CodeChunkInfo[] codeChunks)
	{
		var chunks = new List<NativeCodeChunk>();
		var nativeOffset = 0;
		foreach (var chunk in codeChunks)
		{
			// As the program has it: the runtime hides the breakpoints it has written into it
			chunks.Add(new NativeCodeChunk(chunk.startAddr.Value, nativeOffset, ReadMemory($"0x{chunk.startAddr.Value:X}", 0, chunk.length).Data));
			nativeOffset += (int)chunk.length;
		}

		var function = frame.Function;
		// The code of a dump's module without a file has a name and no lines
		var module = _modules.GetValueOrDefault(function.Module.BaseAddress);
		var points = module?.MetadataReader.GetSequencePoints(function.Token).AsValueEnumerable().OrderBy(point => point.Offset).ToList() ?? [];
		var lines = new List<NativeCodeLine>();
		foreach (var map in code.ILToNativeMapping.AsValueEnumerable().OrderBy(map => map.nativeStartOffset))
		{
			// The prolog, the epilog and code without IL have negative offsets
			var ilOffset = unchecked((int)map.ilOffset);
			var index = ilOffset < 0 ? -1 : points.FindLastIndex(point => point.Offset <= ilOffset);
			var line = index < 0 || points[index].IsHidden ? new NativeCodeLine((int)map.nativeStartOffset, null, 0, 0, 0, 0)
				: new NativeCodeLine((int)map.nativeStartOffset, points[index].DocumentPath, points[index].StartLine, points[index].StartColumn, points[index].EndLine, points[index].EndColumn);
			if (lines.Count > 0 && lines[^1].NativeOffset == line.NativeOffset) lines.RemoveAt(lines.Count - 1);
			if (lines.Count is 0 || lines[^1] with { NativeOffset = line.NativeOffset } != line) lines.Add(line);
		}
		var name = module is null ? GetMethodNameFromLoadedMetadata(function)
			: GetMethodFormattedName(module, module.MetadataReader.GetStateMachineKickoffMethodToken(function.Token) ?? function.Token, frame.TypeParameters);
		return new NativeMethodCode(name, chunks, lines);
	}
}
