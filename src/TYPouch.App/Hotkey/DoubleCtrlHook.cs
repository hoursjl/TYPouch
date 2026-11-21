using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TYPouch.App.Hotkey;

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
    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycle = new();
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _disposed;

    private IntPtr _hookHandle = IntPtr.Zero;
    private sealed class TapState { internal int Down; internal long First = -1; internal bool ToggleOnRelease; }
    private readonly TapState _physical = new(), _injected = new();

    public event Action? DoubleCtrlPressed;

    public DoubleCtrlHook(int maxIntervalMs)
    {
        _maxIntervalMs = Math.Clamp(maxIntervalMs, 250, 600);
        _proc = HookCallback;
    }

    public void Start()
    {
        lock (_lifecycle)
        {
            if (_disposed) throw new InvalidOperationException("The double-Ctrl hook is disposed.");
            if (_thread is null)
            {
                // UI work must never starve a low-level keyboard hook's message pump.
                _thread = new Thread(Run) { IsBackground = true, Name = "TYPouch.DoubleCtrl" };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
            }
        }
        try { _started.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
        catch (TimeoutException e) { Dispose(); throw new InvalidOperationException("The double-Ctrl hook did not start.", e); }
    }
    private void Run()
    {
        try
        {
            Volatile.Write(ref _threadId, GetCurrentThreadId());
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            if (_disposed) return;
            using var process = Process.GetCurrentProcess();
            using var module = process.MainModule;
            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, module?.BaseAddress ?? IntPtr.Zero, 0);
            if (_hookHandle == IntPtr.Zero)
                throw new InvalidOperationException($"SetWindowsHookEx failed, Win32 error {Marshal.GetLastWin32Error()}");
            _started.TrySetResult(true);
            while (!_disposed && GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            { TranslateMessage(ref message); DispatchMessage(ref message); }
        }
        catch (Exception e) { _started.TrySetException(new InvalidOperationException("The double-Ctrl hook stopped.", e)); }
        finally
        {
            if (_hookHandle != IntPtr.Zero) UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
            Volatile.Write(ref _threadId, 0);
            _started.TrySetException(new InvalidOperationException("The double-Ctrl hook stopped before startup."));
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            var vk = Marshal.ReadInt32(lParam);
            var msg = (int)wParam;
            // Local and remote keyboards must not complete or release each other's taps.
            var state = (Marshal.ReadInt32(lParam, 8) & 0x10) == 0 ? _physical : _injected;

            if (IsControlKey(vk))
            {
                HandleTap(msg, state, vk == VK_RCONTROL ? 2 : 1);
            }
            else if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                // Any other key between taps invalidates the sequence,
                // which keeps Ctrl+C / Ctrl+V style shortcuts untouched.
                state.First = -1;
                state.ToggleOnRelease = false;
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private static bool IsControlKey(int vk) =>
        vk is VK_CONTROL or VK_LCONTROL or VK_RCONTROL;

    private void HandleCtrl(int msg) => HandleTap(msg, _physical, 1);
    private void HandleTap(int msg, TapState state, int key)
    {
        bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
        if (isUp)
        {
            state.Down &= ~key;
            if (state.Down == 0 && state.ToggleOnRelease)
            {
                state.ToggleOnRelease = false;
                DoubleCtrlPressed?.Invoke();
            }
            return;
        }

        if (msg != WM_KEYDOWN && msg != WM_SYSKEYDOWN)
        {
            return;
        }

        int held = state.Down;
        state.Down |= key;
        if (held != 0)
        {
            // Ignore auto-repeat while the key stays held.
            return;
        }

        var now = _clock.ElapsedMilliseconds;

        if (state.First >= 0 && now - state.First <= _maxIntervalMs)
        {
            state.First = -1;
            // Keep the foreground window stable until the second Ctrl is released.
            state.ToggleOnRelease = true;
        }
        else
        {
            state.First = now;
        }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            uint id = Volatile.Read(ref _threadId);
            if (id != 0) PostThreadMessage(id, 0x12, IntPtr.Zero, IntPtr.Zero);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Message
    { public IntPtr Window; public uint Id; public UIntPtr WParam; public IntPtr LParam; public uint Time; public int X, Y; public uint Private; }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, IntPtr w, IntPtr l);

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

