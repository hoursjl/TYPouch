using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed record FlyingMouseRoute(bool Sharing, bool Receiving, bool Remote, bool Switching, bool Gestures, bool Keyboard, long Generation, int GestureButton = 3, FlyingMousePointerWatchdog? PointerWatchdog = null);
internal sealed record PhysicalPacket(InputKind Kind, int Code, int X, int Y, bool Up, bool Extended, long Time, FlyingMouseRoute Route, bool Stroke = false, GestureDirection Switch = GestureDirection.None, int GestureButton = 0, bool Edge = false, bool Drop = false, Guid DragId = default, int Group = -1)
{ internal long Enqueued { get; } = Stopwatch.GetTimestamp(); }

// The hook thread only classifies and queues; all network work runs outside callbacks.
public sealed class FlyingMouseInput : IDisposable
{
    private const uint RestartCaptureMessage = 0x8001;
    private const long CaptureRestartTimeoutMs = 250;
    private readonly FlyingMouseController _controller;
    private readonly Dispatcher _ui;
    private readonly IFlyingMouseNative _native;
    private readonly bool _installHooks;
    private readonly Task _worker;
    private readonly Task _safety;
    private readonly InputLatencyMetrics _latency = new();
    private readonly Channel<PhysicalPacket> _queue = Channel.CreateBounded<PhysicalPacket>(new BoundedChannelOptions(512) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private readonly NativeHook _mouseProc, _keyProc;
    private volatile FlyingMouseRoute _route = new(false, false, false, false, false, false, 0);
    private IntPtr _mouseHook, _keyHook;
    private uint _threadId;
    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _captureLeft;
    private volatile bool _physicalLeftHeld;
    private bool _dragEscapeSuppressed;
    private volatile int _capturedButton = 3;
    private int _logicalX, _logicalY;
    private readonly EdgeSwitchTracker _localEdge = new(), _remoteEdge = new();
    private long _nextRemoteEdgeLog;
    private volatile bool _rawMotion;
    private volatile bool _mustLeaveEdgeAfterRecovery;
    private readonly Dictionary<IntPtr, (int X, int Y)> _absoluteDevices = [];
    private volatile bool _disposed;
    private volatile int _recoveryKey = 0x24;
    private sealed record SwitchShortcut(int Key, bool Shift);
    private sealed record SwitchShortcuts(SwitchShortcut? Left, SwitchShortcut? Right);
    private volatile SwitchShortcuts _switchShortcuts = new(null, null);
    private readonly HashSet<int> _suppressedSwitchKeys = [];
    private readonly HashSet<int> _localPasteKeys = [], _remotePasteKeys = [];
    private GestureDirection _pendingSwitch;
    private int _pendingGroup = -1;
    private volatile int _groupCount = 1, _activeGroup;
    private volatile bool _groupKeysEnabled;
    private FlyingMouseRoute? _pendingSwitchRoute;
    private volatile GestureRecognizer? _recognizer = null;
    private long _processed, _injected, _lastSummary;
    private long _rawMouseMoves, _hookMouseMoves;
    private readonly HashSet<int> _physicalKeys = [];
    private readonly Dictionary<int, (bool Queued, long Generation)> _keyOwners = [];
    private readonly HashSet<int> _forwardedButtons = [], _localButtons = [];
    private readonly Dictionary<int, bool> _injectedButtonOwners = [];
    private readonly object _keyGate = new();
    private readonly FlyingMouseButtonCapture _buttonCapture = new();
    private volatile Dispatcher? _hookDispatcher;
    private IntPtr _rawWindowHandle, _hookModule;
    private long _captureRestartDeadline;
    private volatile bool _captureAvailable;
    private bool _pointerConstrained;
    private long _nextConfinementRestoreLog, _injectedMouseLogGeneration = -1;
    private int _injectedMouseLogged;
    internal bool Healthy => !_disposed && !_worker.IsCompleted && !_safety.IsCompleted && _started.Task.IsCompletedSuccessfully && _started.Task.Result && (!_installHooks || _captureAvailable && _thread.IsAlive);
    public FlyingMouseInput(FlyingMouseController controller, Dispatcher dispatcher)
        : this(controller, dispatcher, new FlyingMouseNative(), true) { }
    internal FlyingMouseInput(FlyingMouseController controller, Dispatcher dispatcher, IFlyingMouseNative native, bool installHooks)
    {
        _controller = controller; _ui = dispatcher; _native = native; _installHooks = installHooks;
        if (native is FlyingMouseNative windows) windows.ReleaseFailure = e => _controller.Log(FlyingMouseEvent.InputReleaseFailed, reason: FlyingMouseReason.ReleaseFailed, error: e);
        _mouseProc = MouseHook; _keyProc = KeyboardHook;
        _thread = new Thread(HookThread) { IsBackground = true, Name = "TYPouch.FlyingMouse.Input" };
        _thread.SetApartmentState(ApartmentState.STA);
        _controller.RouteChanged += UpdateRoute; _controller.Changed += UpdateRoute;
        _controller.InjectInput += InjectRemote; _controller.ReleaseInput += Release;
        _controller.InputRevoked += InvalidateRoute;
        _controller.EnterTarget += Enter; _controller.PointerHeight = _native.PointerHeight;
        _controller.InputNeutral = () => _native.Neutral;
        _controller.InputEdgeNeutral = () => _native.EdgeNeutral;
        _controller.InputDragNeutral = () => _native.DragNeutral;
        _controller.InputLeftHeld = () => _physicalLeftHeld;
        _controller.RestoreDragButton = () =>
        {
            lock (_controller.InputGate)
                if (_controller.Receiving && !_controller.InputBlocked) _native.Inject(InputKind.Button, 1, 0, 0, false, false, false);
        };
        _controller.InputAvailable = _native.DesktopAvailable;
        _controller.VerifyRemotePointer = VerifyRemotePointer;
        if (installHooks) _controller.RefreshMouseHookBeforeGrant = RefreshMouseHookBeforeGrantAsync;
        if (installHooks)
        {
            SystemEvents.SessionSwitch += SessionChanged; SystemEvents.PowerModeChanged += PowerChanged; SystemEvents.DisplaySettingsChanged += DisplayChanged;
            _thread.Start();
        }
        else _started.TrySetResult(true);
        _worker = Task.Run(RunAsync);
        _safety = Task.Run(SafetyAsync);
    }
    public async Task EnsureStartedAsync()
    {
        if (!await _started.Task.WaitAsync(TimeSpan.FromSeconds(3))) throw new InvalidOperationException("无法安装飞鼠输入钩子，已保持本机输入。");
        UpdateRoute();
        _controller.Log(FlyingMouseEvent.InputStarted);
        if (_installHooks) FlyingMouseNative.LogDisplays(_controller.Diagnostics);
    }
    public static Key ParseRecovery(string shortcut)
    {
        try
        {
            var gesture = new KeyGestureConverter().ConvertFromInvariantString(shortcut) as KeyGesture;
            if (gesture?.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && (gesture.Key is Key.Home or Key.End || gesture.Key is >= Key.F8 and <= Key.F12)) return gesture.Key;
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or FormatException) { }
        throw new ArgumentException("恢复快捷键须为 Ctrl+Alt 加 Home、End 或 F8–F12。");
    }
    private static SwitchShortcut? ParseSwitch(string shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut)) return null;
        try
        {
            var gesture = new KeyGestureConverter().ConvertFromInvariantString(shortcut) as KeyGesture;
            if (gesture is not null && gesture.Modifiers is (ModifierKeys.Control | ModifierKeys.Alt) or
                (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift) &&
                (gesture.Key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or >= Key.F1 and <= Key.F12 or
                    Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Insert or Key.Delete))
                return new(KeyInterop.VirtualKeyFromKey(gesture.Key), gesture.Modifiers.HasFlag(ModifierKeys.Shift));
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or FormatException) { }
        throw new ArgumentException("切换快捷键须包含 Ctrl+Alt，可加 Shift，主键可用方向键、字母、数字、F1–F12 或导航键；留空禁用。");
    }
    public static void ValidateSwitchShortcuts(string left, string right, string recovery)
    {
        var a = ParseSwitch(left); var b = ParseSwitch(right);
        int recover = KeyInterop.VirtualKeyFromKey(ParseRecovery(recovery));
        if ((a is not null && (a.Key is 0x24 or 0x2E || a.Key == recover)) || (b is not null && (b.Key is 0x24 or 0x2E || b.Key == recover)))
            throw new ArgumentException("切换快捷键不能使用紧急恢复键或当前恢复键。");
        if (a is not null && a == b) throw new ArgumentException("向左和向右切换须使用不同快捷键。");
        if (new[] { a, b }.Any(s => s is { Shift: false } && (s.Key is 0x26 or 0x28 or >= 0x31 and <= 0x34)))
            throw new ArgumentException("Ctrl+Alt+上下和数字 1–4 已用于切换分组，请选择其他左右切换键。");
    }
    internal static bool ReservedGroupShortcut(string shortcut)
    {
        try { return ParseSwitch(shortcut) is { Shift: false, Key: 0x26 or 0x28 or >= 0x31 and <= 0x34 }; }
        catch (ArgumentException) { return false; }
    }
    private void UpdateRoute()
    {
        lock (_controller.InputGate)
        {
            if (_disposed) return;
            try { _recoveryKey = KeyInterop.VirtualKeyFromKey(ParseRecovery(_controller.Preferences.RecoveryShortcut)); }
            catch (ArgumentException) { _recoveryKey = 0x24; }
            try
            {
                var pref = _controller.Preferences;
                ValidateSwitchShortcuts(pref.SwitchLeftShortcut, pref.SwitchRightShortcut, pref.RecoveryShortcut);
                _switchShortcuts = new(ParseSwitch(pref.SwitchLeftShortcut), ParseSwitch(pref.SwitchRightShortcut));
            }
            catch (ArgumentException) { _switchShortcuts = new(null, null); }
            // Keep gesture switching out of release builds while preserving its implementation.
#if FLYING_MOUSE_GESTURES
            _recognizer = new(_controller.Preferences.Left, _controller.Preferences.Right);
            bool gestures = _controller.Preferences.ExperimentalGestures;
#else
            bool gestures = false;
#endif
            _groupCount = _controller.DeviceGroups.Count; _activeGroup = _controller.ActiveGroup;
            _groupKeysEnabled = _controller.Enabled && _controller.Preferences.Host && _groupCount > 1;
            bool blocked = _controller.InputBlocked;
            _route = new(!blocked && _controller.Sharing, !blocked && _controller.Receiving,
                _controller.CurrentTarget != _controller.LocalId, _controller.Switching,
                gestures, _controller.Preferences.Keyboard, _controller.RouteGeneration,
                _controller.Preferences.GestureButton is >= 1 and <= 5 ? _controller.Preferences.GestureButton : 3,
                _controller.PointerWatchdog);
            bool constrain = _route.Sharing && _route.Remote && (!_route.Switching || _pointerConstrained);
            if (constrain != _pointerConstrained)
            {
                if (_native.SetPointerConfinement(constrain))
                {
                    _pointerConstrained = constrain;
                    if (constrain) _nextConfinementRestoreLog = 0;
                }
                else if (constrain) FailPointerConfinement(PointerConfinement.Unavailable);
            }
        }
    }
    private void HookThread()
    {
        _threadId = GetCurrentThreadId();
        _hookDispatcher = Dispatcher.CurrentDispatcher;
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        using var process = Process.GetCurrentProcess(); using var module = process.MainModule;
        HwndSource? rawWindow = null;
        UIntPtr stateTimer = UIntPtr.Zero;
        try
        {
            rawWindow = new HwndSource(new HwndSourceParameters("TYPouch.FlyingMouse.RawInput")
                { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
            _rawWindowHandle = rawWindow.Handle;
            _hookModule = module?.BaseAddress ?? IntPtr.Zero;
            rawWindow.AddHook(RawWindowProc);
            _rawMotion = RegisterRawInputDevices([new() { Page = 1, Usage = 2, Flags = 0x100, Window = rawWindow.Handle }], 1, (uint)Marshal.SizeOf<RawDevice>());
            if (!_rawMotion) throw new Win32Exception(Marshal.GetLastWin32Error());
            _mouseHook = SetWindowsHookEx(14, _mouseProc, module?.BaseAddress ?? IntPtr.Zero, 0);
            _keyHook = SetWindowsHookEx(13, _keyProc, module?.BaseAddress ?? IntPtr.Zero, 0);
            if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero) { _started.TrySetResult(false); FailLocal("输入钩子不可用"); return; }
            stateTimer = SetTimer(rawWindow.Handle, (UIntPtr)1, 250, IntPtr.Zero);
            if (stateTimer == UIntPtr.Zero) { _started.TrySetResult(false); FailLocal("输入钩子不可用"); return; }
            _captureAvailable = true;
            _started.TrySetResult(true);
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.Window == IntPtr.Zero && message.Id == RestartCaptureMessage)
                    CompleteCaptureRestart();
                else { TranslateMessage(ref message); DispatchMessage(ref message); }
            }
        }
        catch (Exception e) when (FlyingMouseController.Expected(e))
        { _controller.Log(FlyingMouseEvent.InputFailed, error: e); _started.TrySetResult(false); }
        finally
        {
            _captureAvailable = false;
            _hookDispatcher = null;
            if (_rawMotion) RegisterRawInputDevices([new() { Page = 1, Usage = 2, Flags = 1 }], 1, (uint)Marshal.SizeOf<RawDevice>());
            if (stateTimer != UIntPtr.Zero && rawWindow is not null) KillTimer(rawWindow.Handle, stateTimer);
            _rawMotion = false; rawWindow?.Dispose();
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
            _rawWindowHandle = _hookModule = IntPtr.Zero;
            _started.TrySetResult(false);
            if (!_disposed) FailLocal("输入钩子已停止 · 请关闭并重新启用飞鼠");
        }
    }
    private async Task<bool> RefreshMouseHookBeforeGrantAsync(CancellationToken token)
    {
        if (!Healthy || _hookDispatcher is not { } dispatcher) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(CaptureRestartTimeoutMs));
        return await dispatcher.InvokeAsync(RefreshMouseHook, DispatcherPriority.Send, deadline.Token)
            .Task.WaitAsync(deadline.Token).ConfigureAwait(false);
    }
    private bool RefreshMouseHook()
    {
        if (_disposed || !_captureAvailable || GetCurrentThreadId() != _threadId) return false;
        // Windows calls newly installed low-level hooks before the existing chain.
        var replacement = SetWindowsHookEx(14, _mouseProc, _hookModule, 0);
        if (replacement == IntPtr.Zero) return false;
        if (!UnhookWindowsHookEx(_mouseHook) && Marshal.GetLastWin32Error() != 1404)
        {
            UnhookWindowsHookEx(replacement);
            return false;
        }
        _mouseHook = replacement;
        return true;
    }
    private IntPtr RawWindowProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x113 && wParam == (IntPtr)1) { ReconcilePhysicalState(); return IntPtr.Zero; }
        if (message != 0xFF) return IntPtr.Zero;
        uint size = (uint)Marshal.SizeOf<RawInput>();
        uint read = GetRawInputData(lParam, 0x10000003, out var input, ref size, (uint)Marshal.SizeOf<RawHeader>());
        if (read == uint.MaxValue) { FailLocal("原始鼠标输入不可用"); return IntPtr.Zero; }
        if (input.Header.Type == 0 && read >= Marshal.SizeOf<RawInput>())
        {
            ObserveRawMouse(input.Mouse.ButtonFlags, input.Mouse.X, input.Mouse.Y);
            if ((input.Mouse.Flags & 1) == 0) ProcessRawMotion(input.Mouse.X, input.Mouse.Y);
            else
            {
                var desktop = _native.PointerDesktop();
                if (desktop is not null)
                {
                    bool virtualDesktop = (input.Mouse.Flags & 2) != 0;
                    int left = virtualDesktop ? desktop.Left : 0, top = virtualDesktop ? desktop.Top : 0;
                    int width = virtualDesktop ? desktop.Right - desktop.Left : GetSystemMetrics(0);
                    int height = virtualDesktop ? desktop.Bottom - desktop.Top : GetSystemMetrics(1);
                    int x = left + (int)((long)input.Mouse.X * Math.Max(1, width - 1) / 65535);
                    int y = top + (int)((long)input.Mouse.Y * Math.Max(1, height - 1) / 65535);
                    // Seed each absolute device independently so mixed peripherals cannot jump.
                    if (_absoluteDevices.TryGetValue(input.Header.Device, out var previous)) ProcessRawMotion(x - previous.X, y - previous.Y);
                    if (_absoluteDevices.Count >= 32) _absoluteDevices.Clear();
                    _absoluteDevices[input.Header.Device] = (x, y);
                }
            }
        }
        return IntPtr.Zero;
    }
    private void ObserveRawMouse(ushort buttonFlags, int x, int y)
    {
        var route = _route;
        if (!route.Sharing || !route.Remote || route.Switching) return;
        int transitions = buttonFlags & 0x03FF;
        if (transitions != 0)
        {
            long now = Environment.TickCount64;
            for (int bit = 0; bit < 10; bit++)
                if ((transitions & (1 << bit)) != 0)
                    _buttonCapture.Observe(route.Generation, bit / 2 + 1, (bit & 1) != 0, now, raw: true);
        }

        if (_controller.Diagnostics is not { Profile: FlyingMouseLogProfile.Test } diagnostics) return;
        if (x != 0 || y != 0) Interlocked.Increment(ref _rawMouseMoves);
        if (transitions != 0)
            diagnostics.Write(FlyingMouseEvent.InputRawMouseButtons, new() { Generation = route.Generation, Flags = transitions });
    }
    private void CompleteCaptureRestart()
    {
        lock (_controller.InputGate)
        {
            if (_disposed || _captureRestartDeadline == 0) return;
            if (Environment.TickCount64 >= _captureRestartDeadline || !RebuildCapture())
            {
                StopFailedCapture();
                return;
            }
            _captureRestartDeadline = 0;
            _controller.Log(FlyingMouseEvent.InputCaptureRestarted, reason: FlyingMouseReason.Recovery);
            _captureAvailable = true;
        }
    }
    private bool RebuildCapture()
    {
        // Low-level hook callbacks are delivered to the installing thread's message loop.
        if (GetCurrentThreadId() != _threadId || _rawWindowHandle == IntPtr.Zero || _hookModule == IntPtr.Zero) return false;
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
        _mouseHook = _keyHook = IntPtr.Zero;
        _absoluteDevices.Clear();
        if (!RegisterRawInputDevices([new() { Page = 1, Usage = 2, Flags = 0x100, Window = _rawWindowHandle }],
            1, (uint)Marshal.SizeOf<RawDevice>())) return false;
        _rawMotion = true;
        _mouseHook = SetWindowsHookEx(14, _mouseProc, _hookModule, 0);
        _keyHook = SetWindowsHookEx(13, _keyProc, _hookModule, 0);
        return _mouseHook != IntPtr.Zero && _keyHook != IntPtr.Zero;
    }
    private void StopFailedCapture()
    {
        _captureRestartDeadline = 0;
        _captureAvailable = false;
        _controller.Log(FlyingMouseEvent.InputFailed, reason: FlyingMouseReason.HookUnavailable);
        PostThreadMessage(_threadId, 0x12, IntPtr.Zero, IntPtr.Zero);
    }
    private void ReconcilePhysicalState()
    {
        lock (_controller.InputGate)
        {
            if (_disposed) return;
            var route = _route;
            if (route.Receiving)
            {
                // A focus change can hide a local button release from the receiver's hook.
                if (!_native.Neutral && _native.RefreshPhysicalState() > 0)
                    _controller.Log(FlyingMouseEvent.InputStateReconciled, reason: FlyingMouseReason.LocalInput);
                return;
            }
            if (route.Sharing && !route.Remote && !route.Switching && !_captureLeft)
            {
                ReconcileLocalCtrl();
                return;
            }
            if (!_controller.InputRecoveryPending || route.Sharing) return;
            int recovered = ReconcileOwnedPhysicalState();
            if (recovered > 0) _controller.Diagnostics?.Write(FlyingMouseEvent.InputStateReconciled,
                new() { Generation = _controller.RouteGeneration, Count = recovered });
        }
    }
    private int ReconcileOwnedPhysicalState()
    {
        int reconciled = _native.RefreshPhysicalState();
        if (reconciled < 0) return reconciled;
        lock (_keyGate)
        {
            _physicalKeys.RemoveWhere(key => !_native.IsPhysicalDown(InputKind.Key, key));
            foreach (var key in _keyOwners.Keys.Where(key => !_physicalKeys.Contains(key)).ToArray()) _keyOwners.Remove(key);
            _suppressedSwitchKeys.RemoveWhere(key => !_physicalKeys.Contains(key));
            _localPasteKeys.RemoveWhere(key => !_physicalKeys.Contains(key));
            // A pre-sleep shortcut must never execute merely because its missing ups were repaired.
            _pendingSwitch = GestureDirection.None; _pendingGroup = -1; _pendingSwitchRoute = null;
            if (!_physicalKeys.Contains(0x1B)) _dragEscapeSuppressed = false;
        }
        _localButtons.RemoveWhere(button => !_native.IsPhysicalDown(InputKind.Button, button));
        _forwardedButtons.RemoveWhere(button => !_native.IsPhysicalDown(InputKind.Button, button));
        _physicalLeftHeld = _native.IsPhysicalDown(InputKind.Button, 1);
        if (!_native.IsPhysicalDown(InputKind.Button, _capturedButton)) _captureLeft = false;
        return reconciled;
    }
    private void ReconcileLocalCtrl()
    {
        int count = 0;
        Span<int> released = stackalloc int[3];
        lock (_keyGate)
        {
            // Foreground changes can leave a local Ctrl recorded after Windows has released it.
            foreach (int key in _physicalKeys)
            {
                if (key is not (0x11 or 0xA2 or 0xA3) ||
                    !_keyOwners.TryGetValue(key, out var owner) || owner.Queued || _suppressedSwitchKeys.Contains(key)) continue;
                if (!_native.IsPhysicalDown(InputKind.Key, key)) released[count++] = key;
            }
            if (count == 0 || !_native.DesktopAvailable()) return;
            foreach (int key in released[..count])
            {
                _physicalKeys.Remove(key);
                _keyOwners.Remove(key);
                _native.ObservePhysicalKey(key, up: true);
            }
            // State repair must not complete a pending switch shortcut.
            _pendingSwitch = GestureDirection.None; _pendingGroup = -1; _pendingSwitchRoute = null;
        }
        _controller.Diagnostics?.Write(FlyingMouseEvent.InputStateReconciled,
            new() { Generation = _controller.RouteGeneration, Count = count }, FlyingMouseReason.LocalInput);
    }

    internal void ProcessRawMotion(int dx, int dy)
    {
        var route = _route;
        if (!route.Sharing || route.Receiving || route.Switching || (dx == 0 && dy == 0)) return;
        long now = Environment.TickCount64;
        if (route.Remote)
        {
            route.PointerWatchdog?.RecordMovement(now);
            _logicalX += dx; _logicalY += dy;
            bool stroke = _captureLeft;
            var packet = new PhysicalPacket(InputKind.Move, 0, stroke ? _logicalX : dx, stroke ? _logicalY : dy,
                false, false, now, route, stroke, GestureButton: _capturedButton);
            if (!_queue.Writer.TryWrite(packet)) FailRoute("输入队列拥塞 · 已恢复本机输入", route);
            return;
        }
        var pointer = _native.PointerDesktop();
        // Keep the host usable if the pointer is still at the edge that triggered the failed switch.
        if (!route.Remote && _mustLeaveEdgeAfterRecovery && pointer is not null &&
            pointer.X > pointer.Left && pointer.X < pointer.Right - 1)
            _mustLeaveEdgeAfterRecovery = false;
        var direction = _localEdge.Observe(pointer, dx, dy, route.Generation, now,
            _controller.Preferences.AutomaticEdgeSwitch && !route.Remote && !_mustLeaveEdgeAfterRecovery,
            EdgeNeutral() && !_captureLeft, _controller.Preferences.EdgeSwitchThreshold);
        if (direction != GestureDirection.None && !_queue.Writer.TryWrite(new(InputKind.Move, 0, 0, 0, false, false,
            Environment.TickCount64, route, Switch: direction, Edge: true))) FailRoute("输入队列拥塞 · 已恢复本机输入", route);
    }
    private IntPtr MouseHook(int code, IntPtr message, IntPtr data)
    {
        if (code < 0) return CallNextHookEx(IntPtr.Zero, code, message, data);
        var value = Marshal.PtrToStructure<MouseHookData>(data);
        int msg = message.ToInt32(); var route = _route;
        int button = msg is 0x201 or 0x202 ? 1 : msg is 0x204 or 0x205 ? 2 : msg is 0x207 or 0x208 ? 3 : msg is 0x20B or 0x20C ? (value.MouseData >> 16) == 1 ? 4 : 5 : 0;
        bool up = msg is 0x202 or 0x205 or 0x208 or 0x20C;
        if (route.Sharing && route.Remote && _controller.Diagnostics is { Profile: FlyingMouseLogProfile.Test } diagnostics)
        {
            if (msg == 0x200) Interlocked.Increment(ref _hookMouseMoves);
            if (button != 0)
                diagnostics.Write(FlyingMouseEvent.InputHookMouseButton, new()
                {
                    Generation = route.Generation, Flags = button | (up ? 0x100 : 0) |
                        ((value.Flags & 1) != 0 ? 0x200 : 0) | (value.Extra.ToUInt64() == FlyingMouseNative.MarkerValue ? 0x400 : 0)
                });
        }
        if ((value.Flags & 1) != 0)
        {
            if (value.Extra.ToUInt64() != FlyingMouseNative.MarkerValue && BlockInjectedMouse(route, msg, button, up))
                return (IntPtr)1;
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }
        if (button != 0 && route.Sharing && route.Remote && !route.Switching)
            _buttonCapture.Observe(route.Generation, button, up, Environment.TickCount64, raw: false);
        bool localRelease = button > 0 && up && _localButtons.Remove(button);
        bool pairedRelease = button > 0 && up && _forwardedButtons.Remove(button);
        if (button > 0) _native.ObservePhysicalButton(button, up);
        if (button == 1) _physicalLeftHeld = !up;
        if (button == 1 && up && _controller.DragInProgress && route.Sharing)
        {
            // The serial worker sends the final pointer movement before resolving a drop.
            if (!_queue.Writer.TryWrite(new(InputKind.Button, 1, value.Point.X, value.Point.Y, true, false, Environment.TickCount64, route, Drop: true, DragId: _controller.DragId)))
                FailRoute("输入队列拥塞 · 已恢复本机输入", route);
            return localRelease ? CallNextHookEx(IntPtr.Zero, code, message, data) : (IntPtr)1;
        }
        // A locally pressed button must always receive its matching release.
        if (localRelease) return CallNextHookEx(IntPtr.Zero, code, message, data);
        // Receiver peripherals coexist with remote input; ownership protects held buttons.
        if (route.Receiving) return CallNextHookEx(IntPtr.Zero, code, message, data);
        if (!route.Sharing)
        {
            if (button > 0 && !up) _localButtons.Add(button);
            _captureLeft = false; return pairedRelease ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, code, message, data);
        }
        if (route.Switching) return (IntPtr)1;
        // Prior local presses only affect their matching release. New input follows the route.
        bool local = !route.Remote;
        if (local && pairedRelease && !_captureLeft) return (IntPtr)1;
        if (!_captureLeft && _localButtons.Count == 0 && button == route.GestureButton && !up && route.Gestures)
        { _capturedButton = button; _captureLeft = true; }
        bool stroke = _captureLeft;
        if (_rawMotion && !local && msg == 0x200)
        {
            // Detect physical movement even if the separate Raw Input path stops delivering it.
            route.PointerWatchdog?.RecordMovement(Environment.TickCount64);
            return (IntPtr)1;
        }
        if (local && !stroke)
        {
            if (button > 0 && !up) _localButtons.Add(button);
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }
        int x = value.Point.X, y = value.Point.Y;
        if (route.Remote && msg == 0x200)
        {
            GetCursorPos(out var cursor); x -= cursor.X; y -= cursor.Y;
            _logicalX += x; _logicalY += y;
        }
        else if (local) { _logicalX = x; _logicalY = y; }
        var kind = msg == 0x200 ? InputKind.Move : msg is 0x20A or 0x20E ? InputKind.Wheel : InputKind.Button;
        var packet = new PhysicalPacket(kind, kind == InputKind.Wheel ? msg == 0x20E ? 1 : 0 : button,
            kind == InputKind.Wheel ? (short)(value.MouseData >> 16) : x, y, up, false, Environment.TickCount64, route, stroke,
            GestureButton: stroke ? _capturedButton : route.GestureButton);
        if (kind == InputKind.Move && stroke) packet = packet with { Code = 0, X = _logicalX, Y = _logicalY };
        if (kind == InputKind.Button && stroke) packet = packet with { X = _logicalX, Y = _logicalY };
        if (!_queue.Writer.TryWrite(packet)) FailLocal("输入队列拥塞 · 已恢复本机输入");
        if (button > 0 && !up) _forwardedButtons.Add(button);
        if (button == _capturedButton && up) _captureLeft = false;
        // Hover motion stays natural locally while the gesture-button decision is pending.
        return local && kind == InputKind.Move ? CallNextHookEx(IntPtr.Zero, code, message, data) : (IntPtr)1;
    }
    private bool BlockInjectedMouse(FlyingMouseRoute route, int message, int button, bool up)
    {
        bool block = route.Sharing && (route.Remote || route.Switching);
        if (button != 0)
        {
            // Keep both transitions on the side that owned the injected press.
            if (up && _injectedButtonOwners.Remove(button, out bool blockedDown)) block = blockedDown;
            else if (!up) _injectedButtonOwners[button] = block;
        }
        if (!block) return false;
        if (_injectedMouseLogGeneration != route.Generation)
        {
            _injectedMouseLogGeneration = route.Generation;
            _injectedMouseLogged = 0;
        }
        int kind = message == 0x200 ? 1 : button != 0 ? 2 : 4;
        if ((_injectedMouseLogged & kind) == 0)
        {
            _injectedMouseLogged |= kind;
            _controller.Diagnostics?.Write(FlyingMouseEvent.InputInjectedMouseBlocked,
                new() { Generation = route.Generation, Flags = kind });
        }
        return true;
    }
    private IntPtr KeyboardHook(int code, IntPtr message, IntPtr data)
    {
        if (code < 0) return CallNextHookEx(IntPtr.Zero, code, message, data);
        var value = Marshal.PtrToStructure<KeyData>(data);
        if ((value.Flags & 0x10) != 0) return CallNextHookEx(IntPtr.Zero, code, message, data);
        bool up = message.ToInt32() is 0x101 or 0x105; int key = (int)value.VirtualKey;
        return ProcessPhysicalKey(key, (int)value.ScanCode, up, (value.Flags & 1) != 0)
            ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, code, message, data);
    }
    internal bool ProcessPhysicalKey(int key, int scanCode, bool up, bool extended)
    {
        var route = _route;
        bool emergency, suppress, wasDown, paste;
        (bool Queued, long Generation) owner;
        GestureDirection direction = GestureDirection.None;
        int group = -1;
        lock (_keyGate)
        {
            wasDown = _physicalKeys.Contains(key);
            owner = _keyOwners.GetValueOrDefault(key);
            if (up) _keyOwners.Remove(key);
            if (up) _physicalKeys.Remove(key); else _physicalKeys.Add(key);
            bool ctrl = _physicalKeys.Contains(0x11) || _physicalKeys.Contains(0xA2) || _physicalKeys.Contains(0xA3);
            bool alt = _physicalKeys.Contains(0x12) || _physicalKeys.Contains(0xA4) || _physicalKeys.Contains(0xA5);
            bool shift = _physicalKeys.Contains(0x10) || _physicalKeys.Contains(0xA0) || _physicalKeys.Contains(0xA1);
            if (_localPasteKeys.Contains(key))
            {
                if (up) _localPasteKeys.Remove(key);
                _native.ObservePhysicalKey(key, up);
                return true;
            }
            paste = !up && !wasDown && !alt && (key == 0x56 && ctrl && !shift || key == 0x2D && shift && !ctrl);
            emergency = !up && ctrl && alt && (key == 0x24 || key == _recoveryKey);
            suppress = _suppressedSwitchKeys.Contains(key);
            if (up) _suppressedSwitchKeys.Remove(key);
            if (!emergency && !up && ctrl && alt && !shift && _groupKeysEnabled && !route.Switching && !wasDown)
            {
                int requestedGroup = key == 0x26 ? Math.Max(0, _activeGroup - 1) : key == 0x28 ? Math.Min(_groupCount - 1, _activeGroup + 1) :
                    key is >= 0x31 and <= 0x34 ? key - 0x31 : -1;
                if (requestedGroup >= 0 && requestedGroup < _groupCount)
                {
                    suppress = true; _suppressedSwitchKeys.Add(key);
                    if (_pendingSwitchRoute is null) { _pendingGroup = requestedGroup; _pendingSwitchRoute = route; }
                }
            }
            if (!emergency && !suppress && !up && ctrl && alt && route.Sharing && !route.Switching)
            {
                var shortcuts = _switchShortcuts;
                var requested = shortcuts.Left is { } left && left.Key == key && left.Shift == shift ? GestureDirection.Left :
                    shortcuts.Right is { } right && right.Key == key && right.Shift == shift ? GestureDirection.Right : GestureDirection.None;
                if (requested != GestureDirection.None && !wasDown)
                {
                    suppress = true; _suppressedSwitchKeys.Add(key);
                    if (_pendingSwitch == GestureDirection.None) { _pendingSwitch = requested; _pendingSwitchRoute = route; }
                }
            }
            // Queue switching after all physical key releases; modifiers finish on the old target.
            if (_physicalKeys.Count == 0)
            {
                if (_pendingSwitchRoute?.Generation == route.Generation && !route.Switching)
                { if (route.Sharing) direction = _pendingSwitch; if (_groupKeysEnabled) group = _pendingGroup; }
                _pendingSwitch = GestureDirection.None; _pendingGroup = -1; _pendingSwitchRoute = null;
            }
        }
        _native.ObservePhysicalKey(key, up);
        if (key == 0x1B)
        {
            // Local receiver Esc also cancels a pending native file request.
            if (!up && (_controller.DragInProgress || _controller.DragSourceArmed || _controller.DragDropPending))
            { _dragEscapeSuppressed = true; _controller.CancelDrag?.Invoke(); return true; }
            if (_dragEscapeSuppressed) { if (up) _dragEscapeSuppressed = false; return true; }
        }
        if (emergency && (route.Sharing || route.Receiving)) { FailRoute("已通过恢复快捷键返回本机", route); return true; }
        // A local paste can proceed as soon as local ownership is published, even during target broadcast.
        bool localPaste = !route.Remote || (!route.Switching && (!route.Sharing || !route.Keyboard));
        if (paste && localPaste && !_captureLeft && _controller.TryPasteClipboardFiles?.Invoke() == true)
        {
            lock (_keyGate) _localPasteKeys.Add(key);
            return true;
        }
        if (route.Receiving) return false;
        if (!up && !wasDown)
        {
            owner = (route.Sharing && !route.Switching && !suppress && (route.Remote || _captureLeft) &&
                (!route.Remote || route.Keyboard), route.Generation);
            lock (_keyGate) _keyOwners[key] = owner;
        }
        // Repeat and release follow the original down even when foreground focus changes.
        bool forward = owner.Queued && owner.Generation == route.Generation && route.Sharing && !route.Switching && (!route.Remote || route.Keyboard);
        if (!suppress && forward && !route.Switching &&
            !_queue.Writer.TryWrite(new(InputKind.Key, key, scanCode, 0, up, extended, Environment.TickCount64, route, _captureLeft)))
            FailRoute("输入队列拥塞 · 已恢复本机输入", route);
        if (direction != GestureDirection.None && !_queue.Writer.TryWrite(new(InputKind.Key, 0, 0, 0, false, false,
            Environment.TickCount64, route, Switch: direction))) FailRoute("输入队列拥塞 · 已恢复本机输入", route);
        if (group >= 0 && !_queue.Writer.TryWrite(new(InputKind.Key, 0, 0, 0, false, false,
            Environment.TickCount64, route, Group: group))) FailRoute("输入队列拥塞 · 已恢复本机输入", route);
        return suppress || forward || owner.Queued;
    }
    private async Task RunAsync()
    {
        MouseGestureBuffer? buffer = null; long generation = -1;
        FlyingMouseRoute? strokeRoute = null; GesturePoint lastPoint = default, currentPoint = default;
        int strokeButton = 3;
        Task<bool>? readable = null;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                while (_queue.Reader.TryRead(out var packet))
                {
                    Interlocked.Increment(ref _processed);
                    _latency.Observe((long)Stopwatch.GetElapsedTime(packet.Enqueued).TotalMicroseconds, _queue.Reader.Count + 1);
                    if (packet.Drop)
                    {
                        await (await _ui.InvokeAsync(() => !_disposed && _controller.DragInProgress && _controller.CommitDragDrop is { } commit
                            ? commit(packet.DragId, packet.X, packet.Y) : Task.CompletedTask)).ConfigureAwait(false);
                        continue;
                    }
                    if (packet.Route.Generation != _route.Generation) continue;
                    if (Environment.TickCount64 - packet.Time > 250)
                    { FailRoute("输入排队超时 · 已恢复本机输入", packet.Route); continue; }
                    if (packet.Group >= 0)
                    {
                        if (buffer?.IsBuffering == true && strokeRoute is not null) await EmitStrokeAsync(buffer.Cancel(), strokeRoute, currentPoint);
                        await (await _ui.InvokeAsync(() => !_disposed && packet.Route.Generation == _route.Generation && !_controller.Switching
                            ? _controller.SelectGroupAsync(packet.Group) : Task.CompletedTask)).ConfigureAwait(false);
                        continue;
                    }
                    if (packet.Switch != GestureDirection.None)
                    {
                        if (packet.Edge && (!_controller.Preferences.AutomaticEdgeSwitch || !EdgeNeutral())) continue;
                        if (buffer?.IsBuffering == true && strokeRoute is not null) await EmitStrokeAsync(buffer.Cancel(), strokeRoute, currentPoint);
                        await (await _ui.InvokeAsync(() => !_disposed && packet.Route.Generation == _route.Generation && !_controller.InputBlocked
                            ? _controller.SwitchAsync(packet.Switch, _controller.CurrentHeight, packet.Edge) : Task.CompletedTask)).ConfigureAwait(false);
                        continue;
                    }
                    if (generation != packet.Route.Generation)
                    {
                        generation = packet.Route.Generation;
                        buffer = _recognizer is { } current ? new(current) : null; strokeRoute = null;
                    }
                    int gestureButton = packet.GestureButton is >= 1 and <= 5 ? packet.GestureButton : packet.Route.GestureButton;
                    if (_recognizer is { } recognizer && packet.Stroke && (packet.Kind == InputKind.Move || (packet.Kind == InputKind.Button && packet.Code == gestureButton)))
                    {
                        var point = new GesturePoint(packet.X, packet.Y, packet.Time);
                        var kind = packet.Kind == InputKind.Move ? StrokeEventKind.Move : packet.Up ? StrokeEventKind.Up : StrokeEventKind.Down;
                        if (kind == StrokeEventKind.Down)
                        { buffer = new(recognizer); strokeRoute = packet.Route; strokeButton = gestureButton; currentPoint = lastPoint = point; }
                        // Remote hover follows the hand immediately; only the gesture button is buffered.
                        if (packet.Route.Remote && kind == StrokeEventKind.Move)
                        {
                            await EmitAsync(new(InputKind.Move, 0, (int)(point.X - currentPoint.X),
                                (int)(point.Y - currentPoint.Y), false, false, packet.Time, packet.Route));
                        }
                        currentPoint = point;
                        var decision = buffer!.Push(new(kind, point));
                        await EmitStrokeAsync(decision, packet.Route, currentPoint);
                    }
                    else
                    {
                        if (buffer?.IsBuffering == true && strokeRoute is not null) await EmitStrokeAsync(buffer.Cancel(), strokeRoute, currentPoint);
                        await EmitAsync(packet);
                    }
                }
                if (buffer?.IsBuffering == true && strokeRoute is not null)
                    await EmitStrokeAsync(buffer.Tick(Environment.TickCount64), strokeRoute, currentPoint);
                // Input arrival wakes immediately; only an active gesture needs a deadline here.
                readable ??= _queue.Reader.WaitToReadAsync(_stop.Token).AsTask();
                if (buffer?.IsBuffering == true)
                {
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    var deadline = Task.Delay(buffer.WaitMilliseconds(Environment.TickCount64), wake.Token);
                    await Task.WhenAny(readable, deadline).ConfigureAwait(false);
                    wake.Cancel();
                }
                else await readable.ConfigureAwait(false);
                if (readable.IsCompleted)
                {
                    if (!await readable.ConfigureAwait(false)) break;
                    readable = null;
                }
            }
            catch (Exception e) when (FlyingMouseController.Expected(e))
            {
                if (_stop.IsCancellationRequested) break;
                _controller.Log(FlyingMouseEvent.InputFailed, error: e);
                buffer = null; strokeRoute = null; generation = -1;
                FailLocal("输入路由失败 · 已恢复本机输入");
                await Task.Delay(15, _stop.Token).ConfigureAwait(false);
            }
        }

        async Task EmitStrokeAsync(StrokeDecision decision, FlyingMouseRoute route, GesturePoint current)
        {
            if (route.Generation != _route.Generation) return;
            if (decision.Direction != GestureDirection.None)
            {
                await (await _ui.InvokeAsync(() => route.Generation == _route.Generation && !_controller.InputBlocked
                    ? _controller.SwitchAsync(decision.Direction, _controller.CurrentHeight) : Task.CompletedTask)).ConfigureAwait(false);
                return;
            }
            bool replay = decision.Forward.Count > 0 && decision.Forward[0].Kind == StrokeEventKind.Down;
            if (replay)
            {
                var first = decision.Forward[0].Point;
                if (!route.Remote) lastPoint = first;
                if (!route.Remote) await EmitAsync(new(InputKind.Move, 0, (int)first.X,
                    (int)first.Y, false, false, Environment.TickCount64, route));
            }
            foreach (var input in decision.Forward)
            {
                // Remote movement was already sent while classification was pending.
                if (route.Remote && input.Kind == StrokeEventKind.Move) continue;
                if (input.Kind == StrokeEventKind.Move && !replay && !route.Remote) continue;
                bool move = input.Kind == StrokeEventKind.Move;
                var next = input.Point;
                await EmitAsync(new(move ? InputKind.Move : InputKind.Button, move ? 0 : strokeButton,
                    route.Remote && move ? (int)(next.X - lastPoint.X) : (int)next.X,
                    route.Remote && move ? (int)(next.Y - lastPoint.Y) : (int)next.Y,
                    input.Kind == StrokeEventKind.Up, false, next.Milliseconds, route));
                lastPoint = next;
            }
        }
    }
    private void InvalidateRoute()
    {
        var old = _route;
        _route = new(false, false, false, false, false, false, old.Generation + 1); _captureLeft = false;
        if (_pointerConstrained && _native.SetPointerConfinement(false)) _pointerConstrained = false;
    }
    // The safety timer and the channel writer both validate the same remote route under InputGate.
    private bool VerifyRemotePointer()
    {
        var route = _route;
        if (_disposed || route is not { Sharing: true, Remote: true, Switching: false }) return false;
        if (_buttonCapture.HasMissedButton(route.Generation, Environment.TickCount64))
        {
            // A raw button may already have reached Windows locally. Do not replay it on the peer.
            RecoverCapture(route, "鼠标按钮捕获不完整 · 已恢复本机输入", FlyingMouseReason.MouseButtonUncaptured, restart: true);
            return false;
        }
        var state = _pointerConstrained ? _native.VerifyPointerConfinement() : PointerConfinement.Unavailable;
        if (state == PointerConfinement.Held) return true;
        if (state == PointerConfinement.Restored)
        {
            long now = Environment.TickCount64;
            if (now >= _nextConfinementRestoreLog)
            {
                _nextConfinementRestoreLog = now + 1000;
                _controller.Log(FlyingMouseEvent.InputConfinementRestored, reason: FlyingMouseReason.Recovery);
            }
            return true;
        }
        FailPointerConfinement(state);
        return false;
    }
    private void FailPointerConfinement(PointerConfinement state)
    {
        bool escaped = state == PointerConfinement.Escaped;
        var reason = escaped ? FlyingMouseReason.PointerEscaped : FlyingMouseReason.PointerConfinementFailed;
        _controller.Log(FlyingMouseEvent.InputCaptureDrift, reason: reason);
        RecoverCapture(_route, "本机鼠标隔离失效 · 已恢复本机输入", reason, restart: escaped);
    }
    private void RecoverCapture(FlyingMouseRoute route, string message, FlyingMouseReason reason, bool restart)
    {
        restart &= _installHooks;
        if (restart) _captureAvailable = false;
        // Retire the route before the hook thread restarts; queued input belongs to the old target.
        FailRoute(message, route, reason);
        if (!restart) return;
        _captureRestartDeadline = Environment.TickCount64 + CaptureRestartTimeoutMs;
        if (!PostThreadMessage(_threadId, RestartCaptureMessage, IntPtr.Zero, IntPtr.Zero)) StopFailedCapture();
    }
    private async Task SafetyAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        long lastRelease = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                var route = _route;
                bool desktop = !(route.Sharing || route.Receiving) || _native.DesktopAvailable();
                lock (_controller.InputGate)
                {
                    if (_disposed) return;
                    if (_captureRestartDeadline != 0 && Environment.TickCount64 >= _captureRestartDeadline)
                        StopFailedCapture();
                    if (ReferenceEquals(route, _route))
                    {
                        if (desktop && route.Sharing && route.Remote && !route.Switching && !VerifyRemotePointer()) continue;
                        if (desktop && route.Receiving) SetRemoteInputPermission(_native.ForegroundBlocksInput() && !_controller.AdministratorInputReady);
                        if (!desktop) FailRoute("输入桌面已切换 · 等待自动恢复", route);
                        else if (_controller.InputTimedOut()) FailRoute("输入心跳超时 · 已恢复本机输入", route);
                        else if (route.PointerWatchdog?.IsOverdue(Environment.TickCount64) == true)
                            FailRoute("从机未确认鼠标移动 · 已恢复本机输入", route);
                    }
                }
                long now = Environment.TickCount64;
                if (now - lastRelease >= 250)
                {
                    lastRelease = now;
                    lock (_controller.InputGate)
                        if (!_disposed && !_route.Sharing && !_route.Receiving) _native.Release();
                }
                if (now - _lastSummary < 5000) continue;
                _lastSummary = now;
                var summary = _latency.Drain();
                long processed = Interlocked.Exchange(ref _processed, 0), injected = Interlocked.Exchange(ref _injected, 0);
                long rawMoves = Interlocked.Exchange(ref _rawMouseMoves, 0), hookMoves = Interlocked.Exchange(ref _hookMouseMoves, 0);
                if (rawMoves != 0 || hookMoves != 0)
                    _controller.Diagnostics?.Write(FlyingMouseEvent.InputMouseCaptureSummary,
                        new() { Generation = _route.Generation, Count = rawMoves, Value = hookMoves });
                if (processed > 0 || injected > 0) _controller.Diagnostics?.Write(FlyingMouseEvent.InputSummary,
                    new() { Generation = _route.Generation, Count = processed, Value = injected, QueueSamples = summary.Count,
                        QueueP50Microseconds = summary.P50Microseconds, QueueP95Microseconds = summary.P95Microseconds,
                        QueueP99Microseconds = summary.P99Microseconds, QueueMaxMicroseconds = summary.MaxMicroseconds, QueuePeak = summary.PeakBacklog });
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    private async Task EmitAsync(PhysicalPacket packet)
    {
        if (packet.Route.Generation != _route.Generation) return;
        if (!_native.DesktopAvailable()) { FailRoute("输入桌面已切换 · 等待自动恢复", packet.Route); return; }
        if (packet.Route.Remote)
        {
            var input = new ControlInput(Guid.Empty, 0, "", Guid.Empty, 0, "", packet.Kind, packet.Code,
                packet.Kind is InputKind.Move or InputKind.Key or InputKind.Wheel ? packet.X : 0,
                packet.Kind == InputKind.Move ? packet.Y : 0, packet.Up, packet.Extended);
            await _controller.SendInputAsync(input, packet.Route.Generation).ConfigureAwait(false);
        }
        else
        {
            lock (_controller.InputGate)
            {
                if (_disposed || _controller.InputBlocked || !_route.Sharing || _route.Switching || packet.Route.Generation != _route.Generation) return;
                _native.Inject(packet.Kind, packet.Code, packet.X, packet.Y, packet.Up, packet.Extended, true);
            }
        }
    }
    private void SetRemoteInputPermission(bool restricted)
    {
        if (_controller.RemoteInputPermissionRestricted == restricted) return;
        // Balance pending presses after focus returns to an injectable window.
        if (!restricted) Release();
        _controller.SetRemoteInputPermissionRestricted(restricted);
    }
    private void InjectRemote(ControlInput input)
    {
        if (!_route.Receiving) throw new InvalidOperationException("本机当前未接收远端输入。");
        if (!_native.DesktopAvailable()) { FailLocal("锁屏或安全桌面 · 等待自动恢复"); throw new InvalidOperationException("当前桌面不接受飞鼠输入。"); }
        try
        {
            bool higher = _native.ForegroundBlocksInput();
            var before = input.Kind == InputKind.Move ? _native.PointerDesktop() : null;
            bool relayed = _controller.RelayInputToAdministratorHost(input, higher);
            SetRemoteInputPermission(higher && !relayed);
            if (!higher)
            {
                if (input.Kind == InputKind.Key && ConsumeRemotePaste(input.Code, input.Up)) return;
                _native.Inject(input.Kind, input.Code, input.X, input.Y, input.Up, input.Extended, false);
            }
            else if (!relayed) return;
            Interlocked.Increment(ref _injected);
            long now = Environment.TickCount64;
            bool edgeEnabled = _controller.HostAutomaticEdgeSwitch;
            bool neutral = EdgeNeutral();
            var direction = _remoteEdge.Observe(before, input.X, input.Y, _route.Generation, now,
                input.Kind == InputKind.Move && edgeEnabled, neutral, _controller.HostEdgeSwitchThreshold);
            if (direction != GestureDirection.None)
                _ = _controller.ReportRemoteEdgeAsync(input, direction, _native.PointerHeight());
            else if ((!edgeEnabled || !neutral) && before is not null && now >= _nextRemoteEdgeLog &&
                (input.X < 0 && before.X <= before.Left || input.X > 0 && before.X >= before.Right - 1))
            {
                _nextRemoteEdgeLog = now + 1500;
                _controller.Diagnostics?.Write(FlyingMouseEvent.RemoteEdgeBlocked, new()
                {
                    Generation = _route.Generation,
                    Flags = (input.X > 0 ? 1 : 0) | (higher ? 2 : 0)
                }, edgeEnabled ? FlyingMouseReason.LocalInput : FlyingMouseReason.Settings);
            }
        }
        catch (FlyingMouseNativeFailure e) when (IsForegroundPermissionFailure(e))
        {
            // Preserve the authenticated lease when Windows denies lower-integrity input.
            _controller.SetRemoteInputPermissionRestricted(true);
        }
        catch (Exception e) when (FlyingMouseController.Expected(e)) { _controller.Log(FlyingMouseEvent.InputFailed, error: e); throw; }
    }
    private bool ConsumeRemotePaste(int key, bool up)
    {
        if (key is not (0x56 or 0x2D)) return false;
        if (_remotePasteKeys.Contains(key))
        {
            if (up) _remotePasteKeys.Remove(key);
            return true;
        }
        if (up || _native.ModifierHeld(0x12)) return false;
        bool ctrl = _native.ModifierHeld(0x11), shift = _native.ModifierHeld(0x10);
        if (!(key == 0x56 && ctrl && !shift || key == 0x2D && shift && !ctrl) || _controller.TryPasteClipboardFiles?.Invoke() != true) return false;
        _remotePasteKeys.Add(key);
        return true;
    }
    private void Release()
    {
        lock (_controller.InputGate)
        {
            _remotePasteKeys.Clear();
            _native.Release();
        }
    }
    private bool EdgeNeutral() => _native.EdgeNeutral || ((_controller.DragSourceArmed || _controller.DragInProgress) && _native.DragNeutral);
    private bool IsForegroundPermissionFailure(FlyingMouseNativeFailure error) =>
        error.NativeCode is 0 or 5 && _native.DesktopAvailable() && _native.ForegroundBlocksInput();
    private void Enter(double height, GestureDirection direction)
    {
        lock (_controller.InputGate)
        {
            try { _native.Enter(height, direction); }
            catch (FlyingMouseNativeFailure e) when (!_controller.Preferences.Host && IsForegroundPermissionFailure(e))
            {
                // Keep the grant if the entry move is restricted by the current window.
                SetRemoteInputPermission(true);
            }
        }
    }
    private void FailLocal(string reason)
        => FailRoute(reason, _route);
    private void FailRoute(string reason, FlyingMouseRoute old, FlyingMouseReason? diagnosticReason = null)
    {
        var category = diagnosticReason ?? (reason switch
        {
            "输入钩子不可用" => FlyingMouseReason.HookUnavailable,
            "输入钩子已停止 · 请关闭并重新启用飞鼠" => FlyingMouseReason.HookStopped,
            "输入队列拥塞 · 已恢复本机输入" => FlyingMouseReason.QueueFull,
            "输入排队超时 · 已恢复本机输入" => FlyingMouseReason.QueueTimeout,
            "输入心跳超时 · 已恢复本机输入" => FlyingMouseReason.Timeout,
            "从机未确认鼠标移动 · 已恢复本机输入" => FlyingMouseReason.PointerUnconfirmed,
            "已通过恢复快捷键返回本机" => FlyingMouseReason.Recovery,
            "输入桌面已切换 · 等待自动恢复" or "锁屏或安全桌面 · 等待自动恢复" => FlyingMouseReason.DesktopChanged,
            "Windows 会话状态变化 · 等待自动恢复" => FlyingMouseReason.SessionChanged,
            "睡眠或电源状态变化 · 等待自动恢复" => FlyingMouseReason.PowerChanged,
            "显示器或 DPI 布局变化 · 等待自动恢复" => FlyingMouseReason.DisplayChanged,
            _ => FlyingMouseReason.RouteFailed
        });
        lock (_controller.InputGate)
        {
            if (_disposed || !ReferenceEquals(old, _route)) return;
            if (old.Sharing || old.Receiving || category is FlyingMouseReason.HookUnavailable or FlyingMouseReason.HookStopped)
                _controller.Log(FlyingMouseEvent.InputFailed, reason: category);
            if (category is FlyingMouseReason.PointerUnconfirmed or FlyingMouseReason.PointerEscaped or
                FlyingMouseReason.PointerConfinementFailed or FlyingMouseReason.MouseButtonUncaptured)
                _mustLeaveEdgeAfterRecovery = true;
            long generation = _controller.RouteGeneration;
            _controller.BlockInput();
            _captureLeft = false;
            _ui.BeginInvoke(DispatcherPriority.Send, () =>
            {
                lock (_controller.InputGate)
                    if (!_disposed && generation == _controller.RouteGeneration && _controller.InputBlocked)
                        _controller.RecoverInput(reason, category);
            });
        }
    }
    private void SessionChanged(object sender, SessionSwitchEventArgs e) => FailLocal("Windows 会话状态变化 · 等待自动恢复");
    private void PowerChanged(object sender, PowerModeChangedEventArgs e) => FailLocal("睡眠或电源状态变化 · 等待自动恢复");
    private void DisplayChanged(object? sender, EventArgs e)
    { FailLocal("显示器或 DPI 布局变化 · 等待自动恢复"); _ui.BeginInvoke(() => FlyingMouseNative.LogDisplays(_controller.Diagnostics)); }
    public void Dispose()
    {
        lock (_controller.InputGate)
        {
            if (_disposed) return; _disposed = true;
            _controller.Log(FlyingMouseEvent.InputStopped);
            _controller.BlockInput();
            _route = new(false, false, false, false, false, false, _route.Generation + 1);
        }
        _controller.RouteChanged -= UpdateRoute; _controller.Changed -= UpdateRoute; _controller.InjectInput -= InjectRemote;
        _controller.ReleaseInput -= Release; _controller.EnterTarget -= Enter; _controller.PointerHeight = null; _controller.InputNeutral = null; _controller.InputAvailable = null;
        _controller.InputEdgeNeutral = null;
        _controller.InputDragNeutral = null;
        _controller.VerifyRemotePointer = null;
        _controller.RefreshMouseHookBeforeGrant = null;
        _controller.InputLeftHeld = null;
        _controller.RestoreDragButton = null;
        _controller.InputRevoked -= InvalidateRoute;
        _native.SetPointerConfinement(false);
        if (_installHooks) { SystemEvents.SessionSwitch -= SessionChanged; SystemEvents.PowerModeChanged -= PowerChanged; SystemEvents.DisplaySettingsChanged -= DisplayChanged; }
        _stop.Cancel(); _queue.Writer.TryComplete(); if (_threadId != 0) PostThreadMessage(_threadId, 0x12, IntPtr.Zero, IntPtr.Zero);
        if (_thread.IsAlive) _thread.Join(500); _native.Release();
    }
    [StructLayout(LayoutKind.Sequential)] private struct PointNative { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RawDevice { public ushort Page, Usage; public uint Flags; public IntPtr Window; }
    [StructLayout(LayoutKind.Sequential)] private struct RawHeader { public uint Type, Size; public IntPtr Device, WParam; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct RawMouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(12)] public int X;
        [FieldOffset(16)] public int Y;
    }
    [StructLayout(LayoutKind.Sequential)] private struct RawInput { public RawHeader Header; public RawMouse Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseHookData { public PointNative Point; public uint MouseData, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyData { public uint VirtualKey, ScanCode, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public IntPtr Window; public uint Id; public UIntPtr WParam; public IntPtr LParam; public uint Time; public PointNative Point; public uint Private; }
    private delegate IntPtr NativeHook(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int type, NativeHook hook, IntPtr module, uint thread);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll", SetLastError = true)] private static extern UIntPtr SetTimer(IntPtr window, UIntPtr id, uint interval, IntPtr callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr window, UIntPtr id);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointNative point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RawDevice[] devices, uint count, uint size);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetRawInputData(IntPtr input, uint command, out RawInput data, ref uint size, uint headerSize);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint id);
}
