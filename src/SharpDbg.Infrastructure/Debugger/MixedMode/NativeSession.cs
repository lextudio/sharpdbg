using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger.MixedMode;

/// <summary>
/// The native side of a program whose managed side is debugged at the same time: its events, libraries, breakpoints and registers.
/// Windows allows a process one debugger, so the runtime's debugging interface, which is that one, passes the native events on.
/// </summary>
/// <remarks>
/// Most events come "out of band": nothing but reading and continuing is allowed until the callback returns. They are done with in the
/// callback, on the interface's own thread; the others are queued with the runtime's events, and the program waits until it is continued
/// </remarks>
[GeneratedComClass]
internal sealed partial class NativeSession(Action<NativeDebugEventArgs> queue, Action<string> log) : ICorDebugUnmanagedCallback
{
	private const uint ExceptionEvent = 1, LoadLibraryEvent = 6, UnloadLibraryEvent = 7;

	private readonly Lock _lock = new();
	private readonly ManualResetEventSlim _hasProcess = new();
	private readonly Dictionary<ulong, NativeModule> _modules = [];
	/// <summary>The addresses whose instruction is replaced by a breakpoint now</summary>
	private readonly HashSet<ulong> _set = [];
	private HashSet<ulong> _wanted = [];
	private IReadOnlyList<(string File, int Line)> _lines = [];
	private IReadOnlyList<ModuleMetadataReader.NativeCallee> _callees = [];
	private ICorDebugProcess _process = null!;
	private NativeUnwinder? _unwinder;

	/// <summary>The program, once the runtime's interface has it: events can come before</summary>
	public ICorDebugProcess Process
	{
		get => _process;
		set
		{
			_process = value;
			_hasProcess.Set();
		}
	}

	private NativeUnwinder Unwinder => _unwinder ??= new NativeUnwinder(TryReadMemory);

	int ICorDebugUnmanagedCallback.TryDebugEvent(nint debugEvent, bool outOfBand)
	{
		try
		{
			_hasProcess.Wait(TimeSpan.FromSeconds(10));
			OnDebugEvent(debugEvent, outOfBand);
		}
		catch (Exception ex)
		{
			log($"Error handling a native event: {ex}");
			if (outOfBand is false) queue(new NativeOtherEventArgs(0));
		}
		if (outOfBand && _process.TryContinue(true) is < 0 and var result) log($"Unable to continue from an out of band event: 0x{result:X8}");
		return Cor.S_OK;
	}

	private void OnDebugEvent(nint debugEvent, bool outOfBand)
	{
		// DEBUG_EVENT: the kind, the process, the thread, and at 16 what belongs to the kind
		var kind = (uint)Marshal.ReadInt32(debugEvent);
		var threadId = Marshal.ReadInt32(debugEvent, 8);
		var data = debugEvent + 16;
		switch (kind)
		{
			case ExceptionEvent:
				// EXCEPTION_RECORD of 152 bytes, and whether it is the first chance
				var code = (uint)Marshal.ReadInt32(data);
				var address = (ulong)Marshal.ReadInt64(data, 16);
				if (outOfBand)
				{
					if (code is NativeExceptionEventArgs.Breakpoint && IsSet(address)) PassOutOfBand(threadId, address);
					return;
				}
				queue(new NativeExceptionEventArgs(threadId, code, address, Marshal.ReadInt32(data, 152) is not 0));
				return;
			case LoadLibraryEvent:
				if (GetPath(Marshal.ReadIntPtr(data)) is { } path && AddModule(path, (ulong)Marshal.ReadInt64(data, 8)) is { Procedures.Count: > 0 } module)
				{
					SetBreakpointsAtLoad(module);
					queue(new NativeModuleEventArgs(module));
				}
				break;
			case UnloadLibraryEvent:
				if (RemoveModule((ulong)Marshal.ReadInt64(data)) is { Procedures.Count: > 0 } unloaded) queue(new NativeModuleEventArgs(unloaded, isUnloaded: true));
				break;
		}
		if (outOfBand is false) queue(new NativeOtherEventArgs(kind));
	}

	/// <summary>The thread is where the program cannot stop: it goes on, without the breakpoint until the next one that can stop</summary>
	private void PassOutOfBand(int threadId, ulong address)
	{
		log($"The native breakpoint at 0x{address:X} was hit where the program cannot stop");
		_process.TryClearCurrentException((uint)threadId);
		if (GetContext(threadId) is not { } context) return;
		context.Rip = address;
		SetContext(threadId, context);
		lock (_lock) Remove(address);
	}

	// The breakpoints have to be there before the program runs on: the call that loaded the library can be followed by one into it
	private void SetBreakpointsAtLoad(NativeModule module)
	{
		lock (_lock)
		{
			foreach (var (file, line) in _lines)
				if (module.Resolve(file, line) is { } resolved)
					foreach (var address in resolved.Addresses) Put(address);
			foreach (var callee in _callees)
				if (FindCallee(module, callee) is { } address) Put(address);
		}
	}

	/// <summary>The breakpoints that libraries loaded from now on get</summary>
	/// <param name="callees">The functions that a step into waits for</param>
	public void SetPending(IReadOnlyList<(string File, int Line)>? lines = null, IReadOnlyList<ModuleMetadataReader.NativeCallee>? callees = null)
	{
		lock (_lock)
		{
			_lines = lines ?? _lines;
			_callees = callees ?? _callees;
		}
	}

	/// <summary>Where a step into the function stops; null when it is not in the library or has no lines</summary>
	public static ulong? FindCallee(NativeModule module, ModuleMetadataReader.NativeCallee callee)
	{
		if (callee.Library is not { } library) return null;
		var name = Path.GetFileName(library);
		var file = Path.GetFileName(module.Path);
		if (string.Equals(name, file, StringComparison.OrdinalIgnoreCase) is false && string.Equals(name, Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase) is false) return null;
		return module.Procedures.FirstOrDefault(procedure => procedure.Name == callee.Name && procedure.HasLines) is { } found ? module.GetEntry(found) : null;
	}

	public NativeModule AddModule(string path, ulong address)
	{
		lock (_lock)
			if (_modules.TryGetValue(address, out var known)) return known;
		var module = new NativeModule(path, address, log);
		lock (_lock) return _modules.TryAdd(address, module) ? module : _modules[address];
	}

	private NativeModule? RemoveModule(ulong address)
	{
		lock (_lock)
		{
			if (_modules.Remove(address, out var module) is false) return null;
			Unwinder.Forget(address);
			// The memory is gone, and with it what was written there
			_set.RemoveWhere(module.Contains);
			_wanted.RemoveWhere(module.Contains);
			return module;
		}
	}

	public IReadOnlyList<NativeModule> Modules
	{
		get { lock (_lock) return [.. _modules.Values]; }
	}

	public NativeModule? FindModule(ulong address)
	{
		lock (_lock) return _modules.Values.FirstOrDefault(module => module.Contains(address));
	}

	/// <summary>Makes these the breakpoints of the program</summary>
	public void SetBreakpoints(IEnumerable<ulong> addresses)
	{
		lock (_lock)
		{
			_wanted = [.. addresses];
			foreach (var address in _set.Except(_wanted).ToList()) Remove(address);
			foreach (var address in _wanted.Except(_set).ToList()) Put(address);
		}
	}

	public bool IsSet(ulong address)
	{
		lock (_lock) return _set.Contains(address);
	}

	/// <summary>Takes a breakpoint away until <see cref="Restore"/> puts it back, so that a thread can run the instruction under it</summary>
	public void Lift(ulong address)
	{
		lock (_lock) Remove(address);
	}

	/// <param name="except">Those a thread is passing now</param>
	public void Restore(IEnumerable<ulong> except)
	{
		lock (_lock)
			foreach (var address in _wanted.Except(_set).Except(except).ToList()) Put(address);
	}

	private void Put(ulong address)
	{
		if (_set.Contains(address)) return;
		var result = ((ICorDebugProcess2)_process).TrySetUnmanagedBreakpoint(new CORDB_ADDRESS(address), 1, new byte[1], out _);
		if (result < 0) log($"Unable to set the native breakpoint at 0x{address:X}: 0x{result:X8}");
		else _set.Add(address);
	}

	private void Remove(ulong address)
	{
		if (_set.Remove(address) is false) return;
		var result = ((ICorDebugProcess2)_process).TryClearUnmanagedBreakpoint(new CORDB_ADDRESS(address));
		if (result < 0) log($"Unable to clear the native breakpoint at 0x{address:X}: 0x{result:X8}");
	}

	public NativeContext? GetContext(int threadId)
	{
		var context = new NativeContext();
		var result = _process.TryGetThreadContext((uint)threadId, NativeContext.Size, context.Bytes);
		if (result >= 0) return context;
		log($"The registers of thread {threadId} cannot be read: 0x{result:X8}");
		return null;
	}

	public void SetContext(int threadId, NativeContext context)
	{
		var result = _process.TrySetThreadContext((uint)threadId, NativeContext.Size, context.Bytes);
		if (result < 0) log($"The registers of thread {threadId} cannot be set: 0x{result:X8}");
	}

	public bool TryReadMemory(ulong address, Span<byte> data)
	{
		var buffer = new byte[data.Length];
		if (_process.TryReadMemory(new CORDB_ADDRESS(address), (uint)buffer.Length, buffer, out var read) < 0 || (int)read != buffer.Length) return false;
		buffer.CopyTo(data);
		return true;
	}

	/// <summary>The native functions from the registers on, until code that is not of a native library: the runtime's, or compiled IL</summary>
	/// <param name="stackEnd">Where the managed callers start</param>
	public IEnumerable<NativeFrame> Walk(NativeContext context, bool isTop, ulong stackEnd = ulong.MaxValue)
	{
		const int maxFrames = 1000;
		for (var i = 0; i < maxFrames; i++)
		{
			if (FindModule(context.Rip) is not { IsManagedOnly: false } module) yield break;
			yield return new NativeFrame(module, module.FindProcedure(isTop ? context.Rip : context.Rip - 1), context, isTop);
			var caller = context.Clone();
			if (Unwinder.TryUnwind(caller, module.Base) is false || caller.Rsp <= context.Rsp || caller.Rsp >= stackEnd) yield break;
			context = caller;
			isTop = false;
		}
	}

	private static unsafe string? GetPath(nint file)
	{
		if (file is 0) return null;
		const int size = 32768;
		var buffer = new char[size];
		uint length;
		fixed (char* start = buffer) length = GetFinalPathNameByHandle(file, start, size, 0);
		if (length is 0 or >= size) return null;
		var path = new string(buffer, 0, (int)length);
		return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
	}

	[LibraryImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW")]
	private static unsafe partial uint GetFinalPathNameByHandle(nint file, char* path, uint size, uint flags);
}
