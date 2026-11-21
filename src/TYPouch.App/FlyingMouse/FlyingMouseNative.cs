using System.Runtime.InteropServices;
using System.Text;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

// Own only successfully injected states; physical user input is never cleared.
internal interface IFlyingMouseNative
{
    void ObservePhysicalKey(int key, bool up);
    void ObservePhysicalButton(int button, bool up);
    void Inject(InputKind kind, int code, int x, int y, bool up, bool extended, bool absolute);
    void Release();
    double PointerHeight();
    void Enter(double height, GestureDirection direction);
    bool DesktopAvailable();
    bool ForegroundBlocksInput() => false;
    int RefreshPhysicalState() => -1;
    bool IsPhysicalDown(InputKind kind, int code) => true;
    bool ModifierHeld(int key) => IsPhysicalDown(InputKind.Key, key);
    bool Neutral { get; }
    bool EdgeNeutral => Neutral;
    bool DragNeutral => EdgeNeutral;
    DesktopPointer? PointerDesktop() => null;
}
internal sealed class FlyingMouseNative : IFlyingMouseNative
{
    internal static void LogDisplays(FlyingMouseDiagnostics? log)
    {
        if (log?.Profile != FlyingMouseLogProfile.Test) return;
        int index = 0;
        MonitorProc callback = (IntPtr monitor, IntPtr dc, ref RectNative rect, IntPtr user) =>
        {
            log.Write(FlyingMouseEvent.DisplayTopology, new() { Count = ++index, X = rect.Left, Y = rect.Top,
                Width = rect.Right - rect.Left, Height = rect.Bottom - rect.Top }); return index < 32;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
    }
    private const ulong MarkerValue = 0x5459504F;
    private readonly FlyingMouseForegroundIntegrity _foregroundIntegrity = new();
    public bool ForegroundBlocksInput() => _foregroundIntegrity.IsHigher();

    internal static bool PasteShortcutBusy() => Down(0x11) || Down(0x10) || Down(0x12) || Down(0x56) || Down(0x2D) || Down(0x5B) || Down(0x5C);
    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    internal static bool SendPasteShortcut()
    {
        static NativeInput Key(ushort key, bool up) => new() { Type = 1, Data = new() { Keyboard = new()
            { VirtualKey = key, Flags = up ? 2u : 0, Extra = (UIntPtr)MarkerValue } } };
        NativeInput[] input = [Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true)];
        int size = Marshal.SizeOf<NativeInput>();
        uint sent = SendInput((uint)input.Length, input, size);
        if (sent != 0 && sent < input.Length)
        {
            // Balance any key-down accepted before a partial injection failure.
            NativeInput[] release = sent == 2 ? [input[2], input[3]] : [input[3]];
            SendInput((uint)release.Length, release, size);
        }
        return sent == input.Length;
    }
    private readonly object _gate = new();
    private readonly object _injectionGate = new();
    private readonly InputOwnership _ownership = new();
    internal Action<Exception>? ReleaseFailure { get; set; }
    private bool _releaseFailureReported;
    public bool Neutral { get { lock (_gate) return !_ownership.PhysicalHeld; } }
    public bool EdgeNeutral { get { lock (_gate) return !_ownership.PhysicalHeld && !_ownership.HasInjectedState; } }
    public bool DragNeutral { get { lock (_gate) return _ownership.NeutralExceptLeft; } }
    public DesktopPointer? PointerDesktop()
    {
        if (!GetCursorPos(out var p)) return null;
        var b = Bounds(); return new(p.X, p.Y, b.Left, b.Top, b.Right, b.Bottom);
    }
    private readonly string _desktop = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
    public bool ModifierHeld(int key)
    {
        lock (_gate)
            return _ownership.KeyHeld(key) || _ownership.KeyHeld(key switch { 0x10 => 0xA0, 0x11 => 0xA2, _ => 0xA4 }) ||
                _ownership.KeyHeld(key switch { 0x10 => 0xA1, 0x11 => 0xA3, _ => 0xA5 });
    }
    public void ObservePhysicalKey(int key, bool up)
    { lock (_gate) _ownership.Observe(InputKind.Key, key, up); }
    public void ObservePhysicalButton(int button, bool up)
    { lock (_gate) _ownership.Observe(InputKind.Button, button, up); }
    public int RefreshPhysicalState()
    { lock (_gate) return _ownership.ReconcilePhysical(IsPhysicalDown, DesktopAvailable); }
    public bool IsPhysicalDown(InputKind kind, int code)
    {
        if (!DesktopAvailable()) return true;
        int key = kind == InputKind.Key ? code : code switch
        {
            // Hook messages use logical buttons; async state uses physical buttons.
            1 => GetSystemMetrics(23) != 0 ? 2 : 1,
            2 => GetSystemMetrics(23) != 0 ? 1 : 2,
            3 => 4, 4 => 5, 5 => 6, _ => 0
        };
        return key == 0 || (GetAsyncKeyState(key) & 0x8000) != 0;
    }
    public void Inject(InputKind kind, int code, int x, int y, bool up, bool extended, bool absolute)
    {
        if (!DesktopAvailable()) throw new InvalidOperationException("当前为锁屏或安全桌面，等待桌面可用后恢复输入。");
        lock (_injectionGate)
        {
            var input = new NativeInput();
            if (kind == InputKind.Key)
            {
                // A local physical key always owns its matching key-up.
                lock (_gate) if (!absolute && !_ownership.CanInject(kind, code, up)) return;
                input.Type = 1;
                input.Data.Keyboard = new() { VirtualKey = (ushort)code, ScanCode = (ushort)x,
                    Flags = (up ? 2u : 0) | (extended ? 1u : 0), Extra = (UIntPtr)MarkerValue };
            }
            else
            {
                uint flags = 0, mouseData = 0;
                if (kind == InputKind.Move)
                {
                    flags = 1;
                    if (absolute)
                    {
                        var bounds = Bounds();
                        x = (int)Math.Clamp(((long)x - bounds.Left) * 65535 / Math.Max(1, bounds.Right - bounds.Left - 1), 0, 65535);
                        y = (int)Math.Clamp(((long)y - bounds.Top) * 65535 / Math.Max(1, bounds.Bottom - bounds.Top - 1), 0, 65535);
                        flags = 0xC001;
                    }
                    // Relative raw counts use the controlled computer's pointer speed and acceleration.
                }
                else if (kind == InputKind.Wheel)
                { flags = code == 1 ? 0x1000u : 0x800u; mouseData = unchecked((uint)x); x = y = 0; }
                else
                {
                    lock (_gate) if (!absolute && !_ownership.CanInject(kind, code, up)) return;
                    flags = code switch { 1 => up ? 4u : 2u, 2 => up ? 0x10u : 8u, 3 => up ? 0x40u : 0x20u,
                        4 or 5 => up ? 0x100u : 0x80u, _ => throw new ArgumentException("未知鼠标按键。") };
                    if (code is 4 or 5) mouseData = (uint)(code - 3);
                    x = y = 0;
                }
                input.Data.Mouse = new() { X = x, Y = y, MouseData = mouseData, Flags = flags, Extra = (UIntPtr)MarkerValue };
            }
            // SendInput can wait for low-level hooks. Their physical observations must
            // never wait for this call or Windows can time out and remove the hooks.
            if (SendInput(1, [input], Marshal.SizeOf<NativeInput>()) != 1) throw new FlyingMouseNativeFailure(Marshal.GetLastWin32Error());
            if (kind is InputKind.Key or InputKind.Button) lock (_gate) _ownership.Injected(kind, code, up);
        }
    }
    public void Release()
    {
        lock (_injectionGate)
        {
            // Keep pending releases until the ordinary desktop returns.
            if (!DesktopAvailable()) return;
            int[] keys, buttons;
            lock (_gate) { keys = _ownership.Releases(InputKind.Key); buttons = _ownership.Releases(InputKind.Button); }
            foreach (var key in keys)
                TryRelease(InputKind.Key, key);
            foreach (var button in buttons)
                TryRelease(InputKind.Button, button);
            lock (_gate) if (!_ownership.HasInjectedState) _releaseFailureReported = false;
        }
    }
    private void TryRelease(InputKind kind, int code)
    {
        try { Inject(kind, code, 0, 0, true, code is 0xA3 or 0xA5 or 0x5B or 0x5C or 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E, false); }
        catch (InvalidOperationException e)
        {
            // Report once until pending releases recover; never expose the key or button.
            if (!_releaseFailureReported) { _releaseFailureReported = true; ReleaseFailure?.Invoke(e); }
        }
    }
    public double PointerHeight()
    { GetCursorPos(out var p); var bounds = Bounds(); return Math.Clamp((p.Y - bounds.Top) / (double)Math.Max(1, bounds.Bottom - bounds.Top), 0, 1); }
    public void Enter(double height, GestureDirection direction)
    {
        var bounds = Bounds(); double y = bounds.Top + Math.Clamp(height, 0, 1) * (bounds.Bottom - bounds.Top - 1);
        var screens = new List<RectNative>();
        MonitorProc callback = (IntPtr monitor, IntPtr dc, ref RectNative rectangle, IntPtr user) => { screens.Add(rectangle); return true; };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        if (screens.Count == 0) screens.Add(bounds);
        var candidates = screens.Where(r => y >= r.Top && y < r.Bottom).ToArray();
        if (candidates.Length == 0) candidates = [screens.OrderBy(r => Math.Abs((r.Top + r.Bottom) / 2.0 - y)).First()];
        var screen = direction == GestureDirection.Left ? candidates.MaxBy(r => r.Right) : candidates.MinBy(r => r.Left);
        int x = direction == GestureDirection.Left ? screen.Right - 8 : screen.Left + 8;
        Inject(InputKind.Move, 0, x, (int)Math.Clamp(y, screen.Top + 2, screen.Bottom - 3), false, false, true);
    }
    public bool DesktopAvailable()
    {
        var input = OpenInputDesktop(0, false, 1);
        if (input == IntPtr.Zero) return false;
        try { return _desktop.Length > 0 && DesktopName(input).Equals(_desktop, StringComparison.OrdinalIgnoreCase); }
        finally { CloseDesktop(input); }
    }
    private static string DesktopName(IntPtr desktop)
    {
        var text = new StringBuilder(256);
        return GetUserObjectInformation(desktop, 2, text, 512, out _) ? text.ToString() : "";
    }
    private static RectNative Bounds() => new() { Left = GetSystemMetrics(76), Top = GetSystemMetrics(77),
        Right = GetSystemMetrics(76) + GetSystemMetrics(78), Bottom = GetSystemMetrics(77) + GetSystemMetrics(79) };
    [StructLayout(LayoutKind.Sequential)] private struct PointNative { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RectNative { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint MouseData, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey, ScanCode; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public InputUnion Data; }
    private delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref RectNative rectangle, IntPtr user);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointNative point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc callback, IntPtr user);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, int length, out int needed);
}
