using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TYSearch.App.Hotkey;

// WH_KEYBOARD_LL based double-Ctrl detector, matching design section 5.5.
// Rules: two independent Ctrl presses, key fully released between taps,
// interval <= MaxIntervalMs, and no other key pressed between the taps.
// The hook never blocks input (CallNextHookEx always runs).
public sealed class DoubleCtrlHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int VK_CONTROL = 0x11;
    // LL hooks report the side-specific Ctrl codes instead of the generic one.
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;

    private readonly LowLevelKeyboardProc _proc;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly int _maxIntervalMs;

    private IntPtr _hookHandle = IntPtr.Zero;
    private bool _ctrlDown;
    private long _firstTapTimestamp = -1;

    public event Action? DoubleCtrlPressed;

    public DoubleCtrlHook(int maxIntervalMs)
    {
        _maxIntervalMs = Math.Clamp(maxIntervalMs, 250, 600);
        _proc = HookCallback;
    }

    public void Start()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            return;
        }

        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule;
        _hookHandle = SetWindowsHookEx(
            WH_KEYBOARD_LL, _proc,
            module?.BaseAddress ?? IntPtr.Zero, 0);

        if (_hookHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"SetWindowsHookEx failed, Win32 error {Marshal.GetLastWin32Error()}");
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var vk = Marshal.ReadInt32(lParam);
            var msg = (int)wParam;

            if (IsControlKey(vk))
            {
                HandleCtrl(msg);
            }
            else if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                // Any other key between taps invalidates the sequence,
                // which keeps Ctrl+C / Ctrl+V style shortcuts untouched.
                _firstTapTimestamp = -1;
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private static bool IsControlKey(int vk) =>
        vk is VK_CONTROL or VK_LCONTROL or VK_RCONTROL;

    private void HandleCtrl(int msg)
    {
        bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
        if (isUp)
        {
            _ctrlDown = false;
            return;
        }

        if (msg != WM_KEYDOWN && msg != WM_SYSKEYDOWN)
        {
            return;
        }

        if (_ctrlDown)
        {
            // Ignore auto-repeat while the key stays held.
            return;
        }

        _ctrlDown = true;
        var now = _clock.ElapsedMilliseconds;

        if (_firstTapTimestamp >= 0 && now - _firstTapTimestamp <= _maxIntervalMs)
        {
            _firstTapTimestamp = -1;
            DoubleCtrlPressed?.Invoke();
        }
        else
        {
            _firstTapTimestamp = now;
        }
    }

    public void Dispose()
    {
        if (_hookHandle == IntPtr.Zero)
        {
            return;
        }

        UnhookWindowsHookEx(_hookHandle);
        _hookHandle = IntPtr.Zero;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(
        IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
}

