using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TYSearch.App.Hotkey;

/// <summary>
/// Create, TryStart and Dispose on the WPF STA dispatcher thread.
/// Modifiers use Win32 MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8.
/// Subscribe before TryStart; show/activate the search window only in TextCaptured.
/// No selection is reported when Ctrl+C leaves the clipboard unchanged.
/// </summary>
public sealed class SelectionTranslationHotkey : IDisposable
{
    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;
    private const uint NoRepeat = 0x4000;
    private const uint UnicodeText = 13;
    private const int ClipboardBudgetMs = 600;
    private const int MaxClipboardBytes = 16 * 1024 * 1024;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _enabled;
    private readonly uint _modifiers;
    private readonly int _virtualKey;
    private HwndSource? _source;
    private bool _registered;
    private bool _capturing;
    private bool _disposed;

    // Capture events run on the dispatcher after cleanup; registration errors use the caller thread.
    public event Action<string>? TextCaptured;
    public event Action<string>? Error;

    public SelectionTranslationHotkey(bool enabled = true, uint modifiers = 6, int virtualKey = 0x44)
    {
        _enabled = enabled;
        _modifiers = modifiers;
        _virtualKey = virtualKey;
    }

    public bool TryStart()
    {
        if (_disposed || !_enabled) return false;
        if (!_dispatcher.CheckAccess() || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            ReportError("请在界面线程注册划词翻译快捷键。");
            return false;
        }
        if (_registered) return true;
        if ((_modifiers & ~(0xFu | NoRepeat)) != 0 || _virtualKey is < 1 or > 254)
        {
            ReportError("划词翻译快捷键配置无效。");
            return false;
        }
        try
        {
            _source = new HwndSource(new HwndSourceParameters("TYSearch.SelectionTranslation")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE never takes foreground focus.
                WindowStyle = 0
            });
            _source.AddHook(WindowProc);
            _registered = RegisterHotKey(_source.Handle, HotkeyId, _modifiers | NoRepeat, (uint)_virtualKey);
            if (_registered) return true;
            CloseSource();
            ReportError("划词翻译快捷键注册失败，可能已被其他程序占用。");
        }
        catch (Exception)
        {
            CloseSource();
            ReportError("无法启动划词翻译快捷键。");
        }
        return false;
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == HotkeyId && _registered && !_disposed)
        {
            handled = true;
            if (!_capturing) _ = CaptureAsync(GetForegroundWindow());
        }
        return IntPtr.Zero;
    }

    private async Task CaptureAsync(IntPtr foreground)
    {
        _capturing = true;
        string? text = null;
        string? error = null;
        try
        {
            var token = _lifetime.Token;
            if (foreground == IntPtr.Zero) return;
            GetWindowThreadProcessId(foreground, out uint ownerProcess);
            if (ownerProcess == 0) return;

            // Wait for real releases; never synthesize key-up for the user's held keys.
            var releaseWatch = Stopwatch.StartNew();
            while (KeysHeld())
            {
                if (releaseWatch.ElapsedMilliseconds >= 1500) return;
                await Task.Delay(10, token);
                if (GetForegroundWindow() != foreground) return;
            }
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != foreground) return;

            // Eagerly snapshot movable-memory formats. Unsupported handles are left intact.
            if (!TrySnapshot(out var snapshot, out uint before))
            {
                error = "暂时无法安全保存剪贴板，请稍后重试。";
            }
            else if (GetClipboardSequenceNumber() == before && GetForegroundWindow() == foreground && !KeysHeld())
            {
                bool sent = SendCopy();
                var copyWatch = Stopwatch.StartNew();
                while (copyWatch.ElapsedMilliseconds < ClipboardBudgetMs)
                {
                    // Even a partial SendInput can cause a copy; still attempt safe cleanup.
                    uint observed = GetClipboardSequenceNumber();
                    if (observed != before)
                    {
                        if (TryReadAndRestore(snapshot, observed, ownerProcess,
                            sent && !token.IsCancellationRequested && GetForegroundWindow() == foreground,
                            out text, out bool restoreFailed))
                        {
                            if (restoreFailed) error = "剪贴板恢复未完成，请检查剪贴板内容。";
                            break;
                        }
                    }
                    // Cleanup remains bounded when Dispose cancels an in-flight capture.
                    await Task.Delay(10);
                }
                if (!sent) error = "无法复制所选文字，请检查目标程序权限。";
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose cancels release waits without reporting an error.
        }
        catch (Exception)
        {
            error = "划词翻译取词失败，请稍后重试。";
        }
        finally
        {
            _capturing = false;
            if (_disposed) CloseSource();
        }
        if (_disposed) return;
        if (error is not null) ReportError(error);
        if (!_disposed && !string.IsNullOrWhiteSpace(text))
        {
            try { TextCaptured?.Invoke(text); }
            catch (Exception) { ReportError("无法处理划词翻译结果。"); }
        }
    }

    private bool TrySnapshot(out List<(uint Format, byte[] Bytes)> snapshot, out uint sequence)
    {
        snapshot = new();
        sequence = 0;
        if (!OpenClipboard(_source!.Handle)) return false;
        try
        {
            int total = 0;
            uint format = 0;
            while (true)
            {
                format = EnumClipboardFormats(format);
                if (format == 0) return Marshal.GetLastPInvokeError() == 0;
                // Bitmap, palette and metafile formats are not HGLOBAL blocks.
                if (format is 2 or 3 or 9 or 14 or 0x80 or 0x81 or 0x82 or 0x83
                    || format is >= 0x300 and <= 0x3FF) return false;
                IntPtr handle = GetClipboardData(format);
                ulong size = GlobalSize(handle).ToUInt64();
                if (handle == IntPtr.Zero || size == 0 || size > (ulong)(MaxClipboardBytes - total)) return false;
                IntPtr memory = GlobalLock(handle);
                if (memory == IntPtr.Zero) return false;
                try
                {
                    var bytes = new byte[(int)size];
                    Marshal.Copy(memory, bytes, 0, bytes.Length);
                    snapshot.Add((format, bytes));
                    total += bytes.Length;
                }
                finally { GlobalUnlock(handle); }
            }
        }
        finally
        {
            // Delayed rendering may itself advance the sequence during GetClipboardData.
            sequence = GetClipboardSequenceNumber();
            CloseClipboard();
        }
    }

    private bool TryReadAndRestore(List<(uint Format, byte[] Bytes)> snapshot, uint observed,
        uint ownerProcess, bool readText, out string? text, out bool restoreFailed)
    {
        text = null;
        restoreFailed = false;
        if (!OpenClipboard(_source?.Handle ?? IntPtr.Zero)) return false;
        try
        {
            // Check ownership under the same lock as restoration to avoid a write race.
            if (GetClipboardSequenceNumber() != observed) return false;
            IntPtr owner = GetClipboardOwner();
            GetWindowThreadProcessId(owner, out uint currentProcess);
            if (owner == IntPtr.Zero || currentProcess != ownerProcess) return true;
            if (readText)
            {
                IntPtr data = GetClipboardData(UnicodeText);
                ulong size = GlobalSize(data).ToUInt64();
                if (data != IntPtr.Zero && size is >= 2 and <= MaxClipboardBytes)
                {
                    IntPtr memory = GlobalLock(data);
                    if (memory != IntPtr.Zero)
                    {
                        try
                        {
                            var bytes = new byte[(int)size & ~1];
                            Marshal.Copy(memory, bytes, 0, bytes.Length);
                            string raw = Encoding.Unicode.GetString(bytes);
                            int end = raw.IndexOf('\0');
                            text = end < 0 ? raw : raw[..end];
                        }
                        finally { GlobalUnlock(data); }
                    }
                }
            }

            // Prepare all allocations before EmptyClipboard; failure keeps the copy intact.
            var prepared = new List<(uint Format, IntPtr Handle)>();
            try
            {
                foreach (var item in snapshot)
                {
                    IntPtr handle = GlobalAlloc(2, (UIntPtr)item.Bytes.Length);
                    if (handle == IntPtr.Zero) { restoreFailed = true; return true; }
                    prepared.Add((item.Format, handle));
                    IntPtr memory = GlobalLock(handle);
                    if (memory == IntPtr.Zero) { restoreFailed = true; return true; }
                    try { Marshal.Copy(item.Bytes, 0, memory, item.Bytes.Length); }
                    finally { GlobalUnlock(handle); }
                }
                // GetClipboardData may trigger delayed rendering; do not clobber a newer value.
                if (GetClipboardSequenceNumber() != observed) { text = null; return true; }
                if (!EmptyClipboard()) { restoreFailed = true; return true; }
                for (int i = 0; i < prepared.Count; i++)
                {
                    var item = prepared[i];
                    if (SetClipboardData(item.Format, item.Handle) != IntPtr.Zero)
                        prepared[i] = (item.Format, IntPtr.Zero); // Ownership transfers to Windows.
                    else restoreFailed = true;
                }
            }
            finally
            {
                foreach (var item in prepared)
                    if (item.Handle != IntPtr.Zero) GlobalFree(item.Handle);
            }
            return true;
        }
        finally { CloseClipboard(); }
    }

    private bool KeysHeld() => IsDown(0x11) || IsDown(0x10) || IsDown(0x12)
        || IsDown(0x5B) || IsDown(0x5C) || IsDown(_virtualKey) || IsDown(0x43);

    private static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static bool SendCopy()
    {
        var input = new[] { Key(0x11), Key(0x43), Key(0x43, true), Key(0x11, true) };
        uint sent = SendInput((uint)input.Length, input, Marshal.SizeOf<Input>());
        if (sent > 0 && sent < input.Length)
        {
            // SendInput inserts a prefix on partial failure; release only our injected downs.
            Input[] releases = sent == 1 ? new[] { Key(0x11, true) }
                : sent == 2 ? new[] { Key(0x43, true), Key(0x11, true) }
                : new[] { Key(0x11, true) };
            uint released = 0;
            for (int attempt = 0; attempt < 3 && released < releases.Length; attempt++)
            {
                // A cleanup call can also insert only a prefix; retry only the remaining ups.
                var remaining = releases[(int)released..];
                released += SendInput((uint)remaining.Length, remaining, Marshal.SizeOf<Input>());
            }
        }
        return sent == input.Length;
    }

    private static Input Key(ushort key, bool up = false) => new()
    {
        Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = key, Flags = up ? 2u : 0u } }
    };

    private void ReportError(string message)
    {
        try { Error?.Invoke(message); }
        catch (Exception) { /* Event consumers must not break the message pump. */ }
    }

    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        if (_registered && _source is not null) UnregisterHotKey(_source.Handle, HotkeyId);
        _registered = false;
        if (!_capturing) CloseSource();
        // An in-flight copy keeps its bounded clipboard cleanup before observing disposal.
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }

    private void CloseSource()
    {
        if (_source is null) return;
        if (_registered) UnregisterHotKey(_source.Handle, HotkeyId);
        _registered = false;
        _source.RemoveHook(WindowProc);
        _source.Dispose();
        _source = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint format, IntPtr handle);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr handle);
}
