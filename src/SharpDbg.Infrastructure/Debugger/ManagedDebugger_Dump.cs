using System.Diagnostics.CodeAnalysis;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Breakpoints;
using SharpDbg.Infrastructure.Debugger.Models;
using SharpDbg.Infrastructure.Debugger.Models.Response;

namespace SharpDbg.Infrastructure.Debugger;

/// <param name="Process">The process of the dump, for reading only</param>
/// <param name="Owner">What <paramref name="Process"/> reads the dump through, closed with the session</param>
public sealed record DumpProcess(ICorDebugProcess Process, int ProcessId, IDisposable Owner);

// A dump has no process: nothing in it runs, so there are no continue, no steps and no evaluations that call its code. Its objects cannot
// move either, so a reference needs no handle.
public partial class ManagedDebugger
{
	private const string DumpCannotRunMessage = "The code of a dump cannot be run.";

	private DumpProcess? _dump;
	private IReadOnlyList<string> _dumpModuleDirectories = [];

	/// <summary>Whether the session is a dump, whose process cannot be resumed or changed.</summary>
	public bool IsDump => _dump is not null || _session is SessionState.DumpRequested;

	/// <summary>Store the dump to open, which happens in ConfigurationDone.</summary>
	/// <param name="moduleDirectories">Where to look for the assemblies of the dump that are not, or no longer, where the process loaded them from</param>
	public void OpenDump(string path, Func<DumpProcess> open, IReadOnlyList<string> moduleDirectories, bool justMyCode)
	{
		EnsureSessionNotStarted();
		_justMyCode = justMyCode;
		_dumpModuleDirectories = moduleDirectories;
		_entryBreakpoint = EntryBreakpointState.NotRequested.Instance;
		_session = new SessionState.DumpRequested(path, open);
	}

	private void PerformOpenDump(SessionState.DumpRequested request)
	{
		_logger?.Invoke($"Opening dump: {request.Path}");
		try
		{
			_dump = request.Open();
			_session = new SessionState.Debugging(null, _dump.Process, null, IsRemote: false);
			_attachedProcessId = _dump.ProcessId;
			OnProcessStarted?.Invoke(_dump.ProcessId, Path.GetFileName(request.Path), true);

			foreach (var module in _dump.Process.EnumerateAppDomains().SelectMany(domain => domain.EnumerateAssemblies()).SelectMany(assembly => assembly.EnumerateModules()))
			{
				AddModule(module);
			}

			int? crashedThreadId = null;
			foreach (var thread in _dump.Process.EnumerateThreads())
			{
				var id = thread.Id;
				_threads[id] = new ThreadInfo(thread);
				if (crashedThreadId is null && thread.TryGetCurrentException(out var exception) is Cor.S_OK && exception is not null)
				{
					crashedThreadId = id;
					_exceptionBreakModes[new ThreadId(id)] = SharpDbgExceptionBreakMode.Unhandled;
				}
				OnThreadStarted?.Invoke(id);
			}
			if (_threads.Count is 0) throw new InvalidOperationException("The dump has no managed threads.");
			var shownThreadId = FindThreadToShow();
			// The oldest thread on Linux and macOS, where ids grow. Windows' ids say nothing
			_mainThreadId = OperatingSystem.IsWindows() ? shownThreadId : _threads.Keys.Min();
			SendAllBreakpointEvents();
			ReportStop(crashedThreadId ?? shownThreadId, crashedThreadId is null ? "pause" : "exception");
		}
		catch (Exception ex)
		{
			// As for a failed attach: nothing else would tell the client that there is no session
			_logger?.Invoke($"Error opening dump {request.Path}: {ex}");
			OnOutput?.Invoke($"The dump {request.Path} could not be opened: {ex.Message}\n", true);
			_dump?.Owner.Dispose();
			_session = SessionState.Ended.Instance;
			OnTerminated?.Invoke();
		}
	}

	/// <summary>
	/// The thread to stop at in a dump without an exception: the one that began in the program's own code, as only the main thread
	/// does (others begin in the core library, and what .NET 11 has below Main is hidden), or else the first that runs managed code.
	/// The runtime lists its threads in no useful order, and its own, such as the finalizer's, often have nothing to show.
	/// </summary>
	private int FindThreadToShow()
	{
		int? withCode = null;
		foreach (var (id, info) in _threads.OrderBy(thread => thread.Key))
		{
			ICorDebugILFrame? outermost = null;
			try { outermost = EnumerateFramesForThread(info.Thread).OfType<ICorDebugILFrame>().LastOrDefault(frame => IsHiddenRuntimeFrame(frame) is false); }
			catch (Exception ex) { _logger?.Invoke($"The stack of thread {id} could not be read: {ex.Message}"); }
			if (outermost is null) continue;
			if (IsUserCodeFrame(outermost)) return id;
			withCode ??= id;
		}
		return withCode ?? _threads.Keys.Min();
	}

	/// <summary>
	/// Whether a path of the dump, which can come from anyone, is one of this machine. On Windows only a path from a drive is:
	/// the others can name another machine in more than one way.
	/// </summary>
	public static bool IsLocalPath(string path) => OperatingSystem.IsWindows() ? path is [>= 'A' and <= 'Z' or >= 'a' and <= 'z', ':', '/' or '\\', ..] : path is ['/', ..];

	/// The module's file, when it still is the one that was loaded: a program is often built again after it left a dump
	private (ModuleMetadataReader Reader, string Path)? TryLoadDumpModule(ICorDebugModule module, string modulePath)
	{
		var mvid = GetModuleMvid(module);
		// The path can be one of another system
		var fileName = modulePath[(modulePath.LastIndexOfAny(['/', '\\']) + 1)..];
		foreach (var path in _dumpModuleDirectories.Select(directory => Path.Combine(directory, fileName)).Prepend(modulePath))
		{
			if ((path == modulePath && IsLocalPath(path) is false) || File.Exists(path) is false || ModuleMetadataReader.TryLoad(path) is not { } reader) continue;
			if (reader.Mvid == mvid) return (reader, path);
			_logger?.Invoke($"  {path} is not the module of the dump");
			reader.Dispose();
		}
		return null;
	}

	/// <summary>'Module.dll!Namespace.Type.Method' of a module whose file there is not, from the metadata in the dump.</summary>
	private static string GetMethodNameFromLoadedMetadata(ICorDebugFunction function)
	{
		var name = function.Module.Name;
		name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
		try
		{
			var metadata = function.Module.GetMetaDataInterface<IMetaDataImport>();
			return $"{name}!{metadata.GetTypeDefProps(function.Class.Token).szTypeDef}.{metadata.GetMethodProps(function.Token).szMethod}";
		}
		catch (Exception)
		{
			return $"{name}!Unknown";
		}
	}

	/// The data an exception's property returns when nothing overrides it
	private static ICorDebugValue? GetExceptionFieldOfDump(ICorDebugValue exception, string propertyName)
	{
		var field = propertyName switch
		{
			"Message" => "_message",
			"HResult" => "_HResult",
			"Source" => "_source",
			"StackTrace" => "_stackTraceString",
			"InnerException" => "_innerException",
			_ => throw new ArgumentOutOfRangeException(nameof(propertyName))
		};
		return exception.UnwrapDebugValueToObject().GetClassFieldValue(null!, field);
	}

	internal void ThrowIfDump()
	{
		if (_dump is not null) throw new EvalException(DumpCannotRunMessage);
	}

	/// A dump's frames do not name their callers: they come after the frame in its thread's walk
	private IEnumerable<ICorDebugFrame> FindCallersInDump(ICorDebugFrame callee)
	{
		// Nor do they have a stack range; no two frames share a stack pointer
		var stackPointer = GetStackPointer(callee);
		if (stackPointer is null) return [];
		foreach (var thread in _threads.Values)
		{
			var frames = WalkStack(thread.Thread).ToList();
			var index = frames.FindIndex(frame => GetStackPointer(frame) == stackPointer);
			if (index >= 0) return frames.Skip(index + 1);
		}
		return [];

		static ulong? GetStackPointer(ICorDebugFrame frame)
		{
			var value = new ulong[1];
			// Register 1 is the stack pointer on every architecture
			return frame is ICorDebugNativeFrame native && native.RegisterSet.TryGetRegisters(1UL << 1, 1, value) is Cor.S_OK ? value[0] : null;
		}
	}

	/// The frames of a dump's thread, whose chains the runtime does not give
	private static IEnumerable<ICorDebugFrame> WalkStack(ICorDebugThread thread)
	{
		if (thread.TryCreateStackWalk(out var walk) is not Cor.S_OK) yield break;
		do
		{
			// S_FALSE at native code, which has no frame
			if (walk.TryGetFrame(out var frame) is Cor.S_OK && frame is not null) yield return frame;
		}
		while (walk.TryNext() is Cor.S_OK);
	}
}
