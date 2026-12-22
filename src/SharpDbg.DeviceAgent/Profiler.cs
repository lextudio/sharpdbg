using System;
using System.Threading;
using Silhouette;

internal unsafe class Profiler : CorProfilerCallback2Base
{
    internal static readonly ManualResetEventSlim StartupGate = new(false);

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
        if (!Agent.Start()) return HResult.E_FAIL;
        bool ready = StartupGate.Wait(Platform.StartupTimeout);
        Platform.Log(ready ? 4 : 6, ready ? "attached; starting the app" : "no debugger connected in time; starting the app without it");
        return HResult.S_OK;
    }
}
