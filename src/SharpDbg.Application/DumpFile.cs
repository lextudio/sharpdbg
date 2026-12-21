using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ICorDebugSharp;
using Microsoft.Diagnostics.Runtime;
using SharpDbg.Infrastructure;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Application;

/// <summary>Opens a dump for the debugger: ClrMD reads the file, and the runtime's own mscordbi makes a process of it.</summary>
internal static partial class DumpFile
{
	private static readonly Guid CLSID_CLRDebugging = new("BACC578D-FBDD-48A4-969F-02D932B74634");
	private static readonly Guid IID_ICLRDebugging = new("D28F3C5A-9634-4206-A509-477552EEFB10");

	[LibraryImport("dbgshim")]
	private static partial int CLRCreateInstance(in Guid clsid, in Guid riid, out IntPtr result);

	/// <param name="debuggerLibraryDirectory">Where mscordbi and the DAC of the dump's runtime are; null for that runtime's own directory</param>
	public static DumpProcess Open(string path, string? debuggerLibraryDirectory)
	{
		var target = DataTarget.LoadDump(path);
		try
		{
			var reader = target.DataReader;
			if (RuntimeInformation.IsOSPlatform(reader.TargetPlatform) is false || reader.Architecture != RuntimeInformation.ProcessArchitecture)
			{
				throw new InvalidOperationException($"It is from {reader.TargetPlatform} on {reader.Architecture}, and a dump can only be opened on the system and architecture it is from.");
			}
			var runtime = target.ClrVersions.FirstOrDefault(clr => clr.Flavor is ClrFlavor.Core)
				?? throw new InvalidOperationException(target.ClrVersions.Length is 0 ? "It has no .NET runtime." : "It is of a .NET Framework process.");
			var directory = debuggerLibraryDirectory ?? FindRuntimeDirectory(runtime.ModuleInfo.FileName)
				?? throw new InvalidOperationException($"Its runtime, {runtime.ModuleInfo.FileName}, is not installed here.");

			Marshal.ThrowExceptionForHR(CLRCreateInstance(CLSID_CLRDebugging, IID_ICLRDebugging, out var debuggingPointer));
			var debugging = Take<ICLRDebugging>(debuggingPointer);
			var data = new DumpDataTarget(target);
			var version = new CLR_DEBUGGING_VERSION { wMajor = 4 };
			CLR_DEBUGGING_VERSION actualVersion = default;
			var processId = typeof(ICorDebugProcess).GUID;
			var wrappers = new StrategyBasedComWrappers();
			var dataPointer = wrappers.GetOrCreateComInterfaceForObject(data, CreateComInterfaceFlags.None);
			try
			{
				Marshal.ThrowExceptionForHR(Marshal.QueryInterface(dataPointer, typeof(ICorDebugDataTarget).GUID, out var dataTargetPointer));
				try
				{
					var result = debugging.TryOpenVirtualProcess(runtime.ModuleInfo.ImageBase, dataTargetPointer, new DirectoryLibraryProvider(directory),
						ref version, ref processId, out var process, ref actualVersion, out _);
					if (result < 0) throw new InvalidOperationException($"The debugger of the runtime in {directory} does not accept it (0x{result:X8}).");
					return new DumpProcess((ICorDebugProcess)process, data.ProcessId, data);
				}
				finally { Marshal.Release(dataTargetPointer); }
			}
			finally { Marshal.Release(dataPointer); }
		}
		catch
		{
			target.Dispose();
			throw;
		}

		static T Take<T>(IntPtr pointer)
		{
			try { return (T)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.None); }
			finally { Marshal.Release(pointer); }
		}
	}

	/// The directory of the same version in this machine's installation, or the one the process had, such as a self-contained app's.
	/// Code is loaded from it, so a dump of unknown origin must not name one on another machine
	private static string? FindRuntimeDirectory(string runtimePath)
	{
		var directory = Path.GetDirectoryName(runtimePath);
		if (string.IsNullOrEmpty(directory)) return null;
		// ".../shared/Microsoft.NETCore.App/11.0.1"
		var installed = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()))!, Path.GetFileName(directory));
		if (File.Exists(Path.Combine(installed, Path.GetFileName(runtimePath)))) return installed;
		return ManagedDebugger.IsLocalPath(runtimePath) && File.Exists(runtimePath) ? directory : null;
	}
}

/// <summary>What mscordbi reads of a dump. It owns the opened file, which mscordbi may still ask for after the session.</summary>
[GeneratedComClass]
internal sealed partial class DumpDataTarget : ICorDebugDataTarget, IDisposable
{
	private const int E_FAIL = unchecked((int)0x80004005);
	private const int CORDBG_E_READVIRTUAL_FAILURE = unchecked((int)0x80131C49);

	private readonly Lock _lock = new();
	private readonly DataTarget _target;
	private readonly IDataReader _reader;
	private bool _isClosed;
	/// The index of each thread in the file, which is all that a macOS core file and so ClrMD knows a thread by
	private readonly Dictionary<uint, uint>? _threadIndexes;

	public int ProcessId { get; }

	public DumpDataTarget(DataTarget target)
	{
		_target = target;
		var reader = _reader = target.DataReader;
		ProcessId = reader.ProcessId;
		if (reader.TargetPlatform != OSPlatform.OSX) return;

		// createdump adds a table with their ids at an address no process has: x64's and arm64's
		// https://github.com/dotnet/runtime/blob/main/src/coreclr/debug/createdump/specialthreadinfo.h
		foreach (var address in (ReadOnlySpan<ulong>)[0x7fffffff00000000, 0x7ffffff00000])
		{
			Span<byte> header = stackalloc byte[24];
			if (reader.Read(address, header) != header.Length || header.StartsWith("THREADINFO"u8) is false) continue;
			ProcessId = BitConverter.ToInt32(header[16..]);
			_threadIndexes = [];
			var count = BitConverter.ToUInt32(header[20..]);
			Span<byte> entry = stackalloc byte[16];
			for (uint i = 0; i < count && reader.Read(address + 24 + 16 * i, entry) == entry.Length; i++) _threadIndexes[BitConverter.ToUInt32(entry)] = i;
			return;
		}
	}

	public int TryGetPlatform(out CorDebugPlatform platform)
	{
		// CorDebugPlatform of cordebug.idl; ICorDebugSharp does not name them all
		var isWindows = _reader.TargetPlatform == OSPlatform.Windows;
		platform = (CorDebugPlatform)(_reader.Architecture switch
		{
			Architecture.X86 => isWindows ? 0 : 9,
			Architecture.X64 => isWindows ? 1 : 8,
			Architecture.Arm64 => isWindows ? 7 : 11,
			_ => isWindows ? 5 : 10
		});
		return 0;
	}

	public int TryReadVirtual(CORDB_ADDRESS address, byte[] buffer, uint requested, out uint read)
	{
		read = 0;
		lock (_lock)
		{
			if (_isClosed) return CORDBG_E_READVIRTUAL_FAILURE;
			try { read = (uint)Math.Max(0, _reader.Read(address.Value, buffer.AsSpan(0, checked((int)requested)))); }
			catch (Exception) { read = 0; }
		}
		return read > 0 ? 0 : CORDBG_E_READVIRTUAL_FAILURE;
	}

	public int TryGetThreadContext(uint threadId, uint contextFlags, uint contextSize, byte[] context)
	{
		if (_threadIndexes is not null && _threadIndexes.TryGetValue(threadId, out threadId) is false) return E_FAIL;
		lock (_lock)
		{
			return _isClosed is false && _reader.GetThreadContext(threadId, contextFlags, context.AsSpan(0, checked((int)contextSize))) ? 0 : E_FAIL;
		}
	}

	public void Dispose()
	{
		lock (_lock)
		{
			if (_isClosed) return;
			_isClosed = true;
			_target.Dispose();
		}
	}
}
