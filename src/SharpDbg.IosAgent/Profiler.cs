using System;
using System.Runtime.InteropServices;
using System.Threading;
using Silhouette;

internal unsafe class Profiler : CorProfilerCallback2Base
{
    internal static readonly ManualResetEventSlim StartupGate = new(false);
    static readonly bool verbose = Environment.GetEnvironmentVariable("OD_IOS_DEBUG_LOG") == "1";

    /// <summary>Writes to standard error, which the tool that launched the app shows: only errors, unless OD_IOS_DEBUG_LOG is 1.</summary>
    internal static int Log(int priority, string tag, string message)
    {
        if (priority >= 6 || verbose) Console.Error.WriteLine($"[{tag}] {message}");
        return 0;
    }

    protected override HResult QueryInterface(in Guid guid, out nint ptr)
    {
        if (guid == new Guid("00000000-0000-0000-C000-000000000046")) {
            ptr = ICorProfilerCallback;
            nint* table = *(nint**)ptr;
            ((delegate* unmanaged<nint, uint>)table[1])(ptr);
            return HResult.S_OK;
        }
        var status = base.QueryInterface(guid, out ptr);
        if (status.IsOK && ptr != 0) {
            nint* table = *(nint**)ptr;
            ((delegate* unmanaged<nint, uint>)table[1])(ptr);
        }
        return status;
    }

    protected override HResult Initialize(int version)
    {
        if (Exports.StartCore() != 0) return HResult.E_FAIL;
        // The app's main thread waits here, and iOS ends an app that takes too long to launch
        bool ready = StartupGate.Wait(TimeSpan.FromSeconds(15));
        Log(ready ? 4 : 6, "SharpDbg", ready ? "attached; starting the app" : "no debugger connected in time; starting the app without it");
        return HResult.S_OK;
    }
}
