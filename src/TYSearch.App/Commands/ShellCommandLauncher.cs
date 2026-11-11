using System.Runtime.InteropServices;
using TYSearch.Commands;

namespace TYSearch.App.Commands;

// Executes a resolved CommandPlan through ShellExecuteEx. No cmd /c wrapping is
// used, which avoids quote/escaping and command-injection problems. Lock uses the
// dedicated Win32 API instead of a command line.
internal static class ShellCommandLauncher
{
    private const int SEE_MASK_NOCLOSEPROCESS = 0x00000040;
    private const int SW_HIDE = 0, SW_NORMAL = 1, SW_SHOWMINIMIZED = 2, SW_SHOWMAXIMIZED = 3;

    public static (bool Ok, string? Error) Launch(CommandPlan plan)
    {
        if (plan.Kind == CommandKind.Special)
        {
            if (plan.Action == SpecialAction.Lock)
            {
                return LockWorkStation() ? (true, null) : (false, "LockWorkStation failed.");
            }
            if (plan.Action == SpecialAction.Sleep)
                return SuspendSystem();
            if (plan.Action == SpecialAction.Mute)
            {
                var shell = GetShellWindow();
                return shell != IntPtr.Zero && SendMessageTimeout(shell, 0x0319, shell,
                    new IntPtr(8 << 16), 2, 1000, out _) != IntPtr.Zero
                    ? (true, null) : (false, "系统音量控制不可用。");
            }
            return (false, $"Unsupported special action {plan.Action}.");
        }

        if (string.IsNullOrWhiteSpace(plan.FileName))
        {
            return (false, "Command target is empty.");
        }

        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            fMask = SEE_MASK_NOCLOSEPROCESS,
            lpVerb = plan.RequireElevation ? "runas" : null,
            lpFile = plan.FileName,
            lpParameters = plan.Arguments,
            lpDirectory = plan.WorkingDirectory,
            nShow = ToShowWindow(plan.WindowStyle)
        };

        if (!ShellExecuteEx(ref info))
        {
            int error = Marshal.GetLastWin32Error();
            return (false, $"ShellExecuteEx failed, Win32 error {error}.");
        }

        if (info.hProcess != IntPtr.Zero)
        {
            CloseHandle(info.hProcess);
        }
        return (true, null);
    }

    private static int ToShowWindow(RunWindowStyle style) => style switch
    {
        RunWindowStyle.Hidden => SW_HIDE,
        RunWindowStyle.Minimized => SW_SHOWMINIMIZED,
        RunWindowStyle.Maximized => SW_SHOWMAXIMIZED,
        _ => SW_NORMAL
    };

    // Enable shutdown privilege only for the suspend call, then restore its exact state.
    private static (bool Ok, string? Error) SuspendSystem()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x28, out var token))
            return (false, "无法取得睡眠所需的系统权限。");
        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid))
                return (false, "系统不支持睡眠权限。");
            var requested = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = 2 };
            if (!AdjustTokenPrivileges(token, false, ref requested, Marshal.SizeOf<TOKEN_PRIVILEGES>(),
                out var previous, out _) || Marshal.GetLastWin32Error() != 0)
                return (false, "当前用户没有睡眠所需的系统权限。");
            try
            {
                return SetSuspendState(false, false, false) ? (true, null) : (false, "系统未能进入睡眠。");
            }
            finally { RestoreTokenPrivileges(token, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero); }
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint Count; public LUID Luid; public uint Attributes; }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TOKEN_PRIVILEGES state, int length, out TOKEN_PRIVILEGES previous, out int required);
    [DllImport("advapi32.dll", EntryPoint = "AdjustTokenPrivileges", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RestoreTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr required);
    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWake);
    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam,
        IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public int fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }
}
