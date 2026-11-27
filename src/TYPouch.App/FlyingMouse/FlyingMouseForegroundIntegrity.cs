using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TYPouch.App.FlyingMouse;

internal sealed class FlyingMouseForegroundIntegrity
{
    private const int TokenIntegrityLevel = 25;
    private readonly int? _localLevel = ReadIntegrity(GetCurrentProcess());
    internal static bool IsCurrentProcessHigh => CurrentIntegrity is >= 0x3000;
    internal static int? CurrentIntegrity => ReadIntegrity(GetCurrentProcess());

    internal static int? ReadDesktopShellIntegrity()
    {
        var window = GetShellWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out uint pid) == 0) return null;
        using var process = OpenProcess(0x1000, false, pid);
        return process.IsInvalid ? null : ReadIntegrity(process.DangerousGetHandle());
    }
    private IntPtr _window;
    private uint _processId;
    private long _sampleTime;
    private bool _higher;

    // Access is serialized by the input gate. Cache repeated checks while focus is stable.
    internal bool IsHigher()
    {
        if (_localLevel is not int local) return false;
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out uint pid) == 0) return false;
        long now = Environment.TickCount64;
        if (window == _window && pid == _processId && now - _sampleTime < 250) return _higher;
        using var process = OpenProcess(0x1000, false, pid);
        _higher = !process.IsInvalid && ReadIntegrity(process.DangerousGetHandle()) is int level && level > local;
        _window = window;
        _processId = pid;
        _sampleTime = now;
        return _higher;
    }

    private static int? ReadIntegrity(IntPtr process)
    {
        if (!OpenProcessToken(process, 0x0008, out var token)) return null;
        using (token)
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int size);
            if (size <= 0 || size > 1024) return null;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _)) return null;
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero || !IsValidSid(sid)) return null;
                byte count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return count == 0 ? null : Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, IntPtr buffer, int size, out int required);
    [DllImport("advapi32.dll")] private static extern bool IsValidSid(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
