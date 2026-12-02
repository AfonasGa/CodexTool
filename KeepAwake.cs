using System;
using System.Runtime.InteropServices;

sealed class KeepAwake : IDisposable
{
    const uint Continuous = 0x80000000;
    const uint SystemRequired = 0x00000001;
    const uint DisplayRequired = 0x00000002;
    uint active = Continuous;

    public bool Active { get { return (active & SystemRequired) != 0; } }

    // The calling UI thread owns this request and must release it.
    public void Set(bool system, bool display)
    {
        uint requested = Continuous | (system ? SystemRequired : 0) | (display ? DisplayRequired : 0);
        if (requested != active && SetThreadExecutionState(requested) != 0)
            active = requested;
    }

    public void Dispose() { Set(false, false); }

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}
