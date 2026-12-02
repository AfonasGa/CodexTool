using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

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

    public static bool UserIdle()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
        return GetLastInputInfo(ref info) && unchecked((uint)Environment.TickCount - info.Tick) >= 60000;
    }

    public static bool Sleep()
    {
        IntPtr token;
        using (var process = Process.GetCurrentProcess())
            if (!OpenProcessToken(process.Handle, 0x28, out token)) return false;
        try
        {
            long privilege;
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out privilege)) return false;
            var requested = new TokenPrivilege { Count = 1, Low = unchecked((uint)privilege),
                High = (int)(privilege >> 32), Attributes = 2 };
            TokenPrivilege previous;
            int length;
            int size = Marshal.SizeOf(typeof(TokenPrivilege));
            if (!AdjustTokenPrivileges(token, false, ref requested, size, out previous, out length) ||
                Marshal.GetLastWin32Error() != 0) return false;
            try { return Application.SetSuspendState(PowerState.Suspend, false, false); }
            finally
            {
                if (previous.Count > 0) AdjustTokenPrivileges(token, false, ref previous, size, out requested, out length);
            }
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TokenPrivilege { public uint Count, Low; public int High; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LookupPrivilegeValue(string system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivilege state,
        int size, out TokenPrivilege previous, out int returned);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint Size, Tick; }

    [DllImport("user32.dll")]
    static extern bool GetLastInputInfo(ref LastInput info);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}
