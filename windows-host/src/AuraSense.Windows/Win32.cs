using System.Runtime.InteropServices;
using System.Text;

namespace AuraSense.Windows;

internal static class Win32
{
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool LockWorkStation();

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    /// <summary>Seconds since the last keyboard or mouse input in this session.</summary>
    public static double SecondsSinceLastInput()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return 0;
        // dwTime is a 32-bit tick count; compare in 32 bits so wrap-around after 49 days is harmless.
        var now = (uint)GetTickCount64();
        return unchecked(now - info.dwTime) / 1000.0;
    }

    // MARK: - Session lock state

    private const int WTS_CURRENT_SESSION = -1;
    private const int WTSSessionInfoEx = 25;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    /// <summary>True/false from WTS, or null if Windows didn't say.</summary>
    public static bool? IsSessionLocked()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, WTS_CURRENT_SESSION, WTSSessionInfoEx, out var buf, out _)) return null;
        try
        {
            var flags = Marshal.ReadInt32(buf, 16);
            return flags switch { 0 => true, 1 => false, _ => null };
        }
        finally { WTSFreeMemory(buf); }
    }

    // MARK: - Displays

    private const int HWND_BROADCAST = 0xFFFF;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MONITORPOWER = 0xF170;

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    public static void TurnOffDisplays() => PostMessageW(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, 2);

    [Flags]
    private enum ExecutionState : uint { SystemRequired = 0x1, DisplayRequired = 0x2, Continuous = 0x80000000 }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(ExecutionState flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public MOUSEINPUT mi; } // 40 bytes on x64, as SendInput expects

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    /// <summary>Wakes sleeping monitors (internal and external). Only works on the user's desktop; the
    /// lock-screen component wakes them when the PC is locked.</summary>
    public static void WakeDisplays()
    {
        SetThreadExecutionState(ExecutionState.DisplayRequired | ExecutionState.SystemRequired);
        const uint MOUSEEVENTF_MOVE = 0x0001;
        var inputs = new[]
        {
            new INPUT { type = 0, mi = new MOUSEINPUT { dx = 1, dwFlags = MOUSEEVENTF_MOVE } },
            new INPUT { type = 0, mi = new MOUSEINPUT { dx = -1, dwFlags = MOUSEEVENTF_MOVE } },
        };
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    // MARK: - Overlay windows

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    /// <summary>Click-through, never activates, hidden from Alt+Tab.</summary>
    public static void MakeClickThrough(IntPtr hwnd)
    {
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        ex |= WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
    }

    // MARK: - System settings

    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint action, uint param, out bool value, uint winIni);

    /// <summary>Settings › Accessibility › Visual effects › Animation effects (off = reduce motion).</summary>
    public static bool AnimationsEnabled() => !SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, out var on, 0) || on;

    // MARK: - Pipe server identity

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out int serverProcessId);

    // MARK: - Service Control Manager

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const int SC_STATUS_PROCESS_INFO = 0;
    private const uint SERVICE_RUNNING = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode,
            dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, out SERVICE_STATUS_PROCESS buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>The PID of a running service, as the SCM reports it (works without admin rights), or null.</summary>
    public static int? ServiceProcessId(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return null;
        try
        {
            var svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return null;
            try
            {
                if (!QueryServiceStatusEx(svc, SC_STATUS_PROCESS_INFO, out var st, Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _)) return null;
                return st.dwCurrentState == SERVICE_RUNNING && st.dwProcessId != 0 ? (int)st.dwProcessId : null;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }
}
