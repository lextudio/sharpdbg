using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger.MixedMode;

/// <summary>An event of the program's native side, which comes between those of the runtime</summary>
internal abstract class NativeDebugEventArgs : CorDebugManagedCallbackEventArgs;

/// <summary>The program waits until it is continued.</summary>
internal sealed class NativeExceptionEventArgs(int threadId, uint code, ulong address, bool isFirstChance) : NativeDebugEventArgs
{
	public const uint Breakpoint = 0x80000003, SingleStep = 0x80000004;

	public int ThreadId => threadId;
	public uint Code => code;
	public ulong Address => address;
	/// <summary>False when nothing in the program handles it, so that it ends the program</summary>
	public bool IsFirstChance => isFirstChance;
}

/// <summary>Something that needs no handling, but the program waits until it is continued.</summary>
internal sealed class NativeOtherEventArgs(uint kind) : NativeDebugEventArgs
{
	public uint Kind => kind;
}

/// <summary>A library with symbols was loaded, with its breakpoints set, or unloaded. The program does not wait.</summary>
internal sealed class NativeModuleEventArgs(NativeModule module, bool isUnloaded = false) : NativeDebugEventArgs
{
	public NativeModule Module => module;
	public bool IsUnloaded => isUnloaded;
}
