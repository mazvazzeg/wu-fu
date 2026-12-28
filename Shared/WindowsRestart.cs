using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WuFu;

internal static class WindowsRestart
{
    internal const int ShutdownInProgress = 1115;
    internal static bool InProgress(string? error) =>
        error?.Contains("0x8007045B", StringComparison.OrdinalIgnoreCase) == true;

    internal static void ScheduleLocal(Action<string> report)
    {
        try { Schedule(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ShutdownInProgress)
        {
            report("Windows shutdown in progress (0x8007045B). Keeping the existing restart.");
        }
    }

    // Local to the machine doing the WUA work. No remote shutdown privilege.
    [StructLayout(LayoutKind.Sequential)]
    private struct Privileges { public uint Count, Low, High, Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref Privileges privileges, int size, out Privileges previous, out int returned);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool InitiateSystemShutdownEx(string? machine, string message, uint timeout,
        bool forceAppsClosed, bool reboot, uint reason);

    internal static void Schedule()
    {
        if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out long luid) ||
            !OpenProcessToken(new IntPtr(-1), 0x20 | 0x08, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            var enable = new Privileges { Count = 1, Low = (uint)luid, High = (uint)(luid >> 32), Attributes = 2 };
            int size = Marshal.SizeOf<Privileges>();
            if (!AdjustTokenPrivileges(token, false, ref enable, size, out var previous, out _) ||
                Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                const uint plannedOsHotfix = 0x80020011;
                if (!InitiateSystemShutdownEx(null, "wu-fu is restarting Windows for updates. Save your work.",
                    60, false, true, plannedOsHotfix))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                AdjustTokenPrivileges(token, false, ref previous, size, out _, out _);
            }
        }
    }
}
