using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TYPouch.App.FlyingMouse;

internal sealed record FlyingMouseIndicatorView(bool Mouse, bool Group, int Number, int? X, int? Y);

// A dedicated dispatcher lets authority expiry hide the marker even when the app UI is busy.
internal sealed class FlyingMouseIndicator : IDisposable
{
    private readonly FlyingMouseController _controller;
    private readonly Dispatcher _application;
    private FlyingMouseIndicatorView _view = new(false, false, 0, null, null);
    private Dispatcher? _dispatcher;
    private FlyingMouseStatusWindow? _window;
    private int _disposed;
    internal FlyingMouseIndicator(FlyingMouseController controller, Dispatcher application)
    {
        _controller = controller; _application = application; Refresh(controller);
        var thread = new Thread(Run) { IsBackground = true, Name = "TYPouch.FlyingMouse.Indicator" };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
    }
    internal void Refresh(FlyingMouseController controller)
        => Volatile.Write(ref _view, new(false, controller.GroupIndicatorVisible, controller.ActiveGroup,
            controller.Preferences.ControlIndicatorX, controller.Preferences.ControlIndicatorY));
    private FlyingMouseIndicatorView Read()
    {
        var view = Volatile.Read(ref _view);
        return view with { Mouse = _controller.IndicatorVisible, Group = view.Group && _controller.Enabled };
    }
    private void Run()
    {
        try
        {
            var dispatcher = Dispatcher.CurrentDispatcher; Volatile.Write(ref _dispatcher, dispatcher);
            if (Volatile.Read(ref _disposed) != 0) return;
            _window = new(Read, (x, y) => _application.BeginInvoke(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                _controller.Preferences.ControlIndicatorX = x; _controller.Preferences.ControlIndicatorY = y;
                try { _controller.SavePreferences(); }
                catch (Exception e) when (FlyingMouseController.Expected(e)) { _controller.Log(FlyingMouseEvent.Preferences, error: e); }
            }));
            FlyingMouseIndicatorView? previous = null;
            void Update()
            {
                var view = Read();
                if (view == previous) return;
                previous = view;
                _window.Refresh(view);
                if (view.Mouse || view.Group && _controller.Enabled) { if (!_window.IsVisible) _window.Show(); }
                else _window.Hide();
            }
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Send, (_, _) => Update(), dispatcher);
            Update(); Dispatcher.Run(); timer.Stop();
        }
        catch (Exception e) { _controller.Log(FlyingMouseEvent.InputFailed, error: e); }
        finally { _window?.Close(); _window = null; }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Volatile.Read(ref _dispatcher)?.BeginInvokeShutdown(DispatcherPriority.Send);
    }
    internal void Close() => Dispose();
}

// Observe a stationary hold without capturing focus or intercepting input.
internal sealed class FlyingMouseIndicatorDrag
{
    private bool _down, _armed;
    private long _started;
    private int _anchorX, _anchorY;
    internal bool Dragging { get; private set; }
    internal bool Tracking => _armed || Dragging;
    internal int Observe(bool down, bool inside, int x, int y, long now)
    {
        if (!down)
        {
            bool completed = Dragging;
            _down = _armed = Dragging = false;
            return completed ? 2 : 0;
        }
        if (!_down)
        {
            _down = true; _armed = inside; _started = now; _anchorX = x; _anchorY = y;
        }
        if (_armed && !Dragging)
        {
            if (!inside || Math.Abs((long)x - _anchorX) > 6 || Math.Abs((long)y - _anchorY) > 6) _armed = false;
            else if (now - _started >= 2000) Dragging = true;
        }
        return Dragging ? 1 : 0;
    }
}

// The marker remains transparent to input, including while its position is unlocked.
internal sealed class FlyingMouseStatusWindow : Window
{
    private readonly Func<FlyingMouseIndicatorView> _read;
    private readonly Action<int, int> _save;
    private readonly FlyingMouseIndicatorDrag _drag = new();
    private readonly DispatcherTimer _timer;
    private readonly Path _outline;
    private readonly Border _wheel, _groupOutline;
    private readonly TextBlock _groupText;
    private readonly Canvas _drawing;
    private static readonly Color[] GroupColors = [Color.FromRgb(59, 130, 246), Color.FromRgb(245, 158, 11),
        Color.FromRgb(167, 139, 250), Color.FromRgb(244, 114, 182)];
    private IntPtr _handle;
    private int _offsetX, _offsetY, _mouseOffset;
    private bool _positioned;

    internal FlyingMouseStatusWindow(FlyingMouseController controller, Action open)
        : this(() => new(controller.IndicatorVisible, controller.GroupIndicatorVisible, controller.ActiveGroup,
            controller.Preferences.ControlIndicatorX, controller.Preferences.ControlIndicatorY), (x, y) =>
        {
            controller.Preferences.ControlIndicatorX = x; controller.Preferences.ControlIndicatorY = y;
            controller.SavePreferences();
        }) { }
    internal FlyingMouseStatusWindow(Func<FlyingMouseIndicatorView> read, Action<int, int> save)
    {
        _read = read; _save = save;
        var view = read();
        Title = "飞鼠控制与分组提示"; Width = view.Group ? 76 : 36; Height = 48;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true; Background = Brushes.Transparent;
        ShowActivated = false; ShowInTaskbar = false; Topmost = true;
        IsHitTestVisible = false; Focusable = false;
        _drawing = new Canvas { Width = Width, Height = 48 };
        _outline = new Path
        {
            Data = Geometry.Parse("M18,4 C10,4 6,10 6,18 L6,30 C6,38 11,44 18,44 C25,44 30,38 30,30 L30,18 C30,10 26,4 18,4 Z M18,4 L18,17"),
            Stroke = new SolidColorBrush(Color.FromRgb(34, 197, 94)), StrokeThickness = 2.5,
            Fill = Brushes.Transparent, StrokeLineJoin = PenLineJoin.Round
        };
        _drawing.Children.Add(_outline);
        _wheel = new Border { Width = 4, Height = 9, CornerRadius = new(2), Background = Brushes.LightGreen };
        Canvas.SetLeft(_wheel, 16); Canvas.SetTop(_wheel, 11); _drawing.Children.Add(_wheel);
        _groupText = new TextBlock { FontSize = 21, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _groupOutline = new Border { Width = 28, Height = 40, BorderThickness = new(2.5), CornerRadius = new(6),
            Background = Brushes.Transparent, Child = _groupText };
        Canvas.SetLeft(_groupOutline, 4); Canvas.SetTop(_groupOutline, 4); _drawing.Children.Add(_groupOutline);
        _mouseOffset = view.Group ? 40 : 0;
        Canvas.SetLeft(_outline, _mouseOffset); Canvas.SetLeft(_wheel, _mouseOffset + 16);
        Content = _drawing;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(25), DispatcherPriority.Background, (_, _) =>
        {
            if (GetCursorPos(out var point)) TrackPointer((GetAsyncKeyState(1) & 0x8000) != 0, Environment.TickCount64, point.X, point.Y);
        }, Dispatcher);
        _timer.Stop();
        SourceInitialized += (_, _) =>
        {
            var source = (HwndSource)PresentationSource.FromVisual(this);
            _handle = source.Handle;
            int style = GetWindowLong(_handle, -20);
            SetWindowLong(_handle, -20, style | 0x08000000 | 0x20 | 0x80);
            source.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            { if (message == 0x84) { handled = true; return (IntPtr)(-1); } return IntPtr.Zero; });
        };
        Loaded += (_, _) => { Refresh(_read()); _timer.Start(); };
        Closed += (_, _) => { _timer.Stop(); if (_drag.Dragging) SavePosition(); };
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 12; Top = area.Bottom - Height - 12;
    }
    internal void Refresh(FlyingMouseController controller)
        => Refresh(new FlyingMouseIndicatorView(controller.IndicatorVisible, controller.GroupIndicatorVisible, controller.ActiveGroup,
            controller.Preferences.ControlIndicatorX, controller.Preferences.ControlIndicatorY));
    internal void Refresh(FlyingMouseIndicatorView view)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        RectNative oldBounds = default;
        bool hadBounds = _handle != IntPtr.Zero && GetWindowRect(_handle, out oldBounds);
        int anchor = hadBounds ? oldBounds.Left + (int)Math.Round(_mouseOffset * scale) : 0;
        int offset = view.Group ? 40 : 0;
        bool resized = offset != _mouseOffset;
        _mouseOffset = offset;
        _groupText.Text = (view.Number + 1).ToString();
        var groupColor = new SolidColorBrush(GroupColors[Math.Clamp(view.Number, 0, 3)]);
        _groupOutline.BorderBrush = _groupText.Foreground = groupColor;
        _groupOutline.Visibility = view.Group ? Visibility.Visible : Visibility.Collapsed;
        _outline.Visibility = _wheel.Visibility = view.Mouse ? Visibility.Visible : Visibility.Hidden;
        Canvas.SetLeft(_outline, offset); Canvas.SetLeft(_wheel, offset + 16);
        Width = _drawing.Width = view.Group ? 76 : 36;
        if (_handle == IntPtr.Zero || _drag.Tracking || !GetWindowRect(_handle, out var bounds)) return;
        // The stored anchor remains the mouse slot when the number box is hidden.
        int pixelOffset = (int)Math.Round(offset * scale);
        int x = bounds.Left;
        if (!_positioned && view.X is { } saved) x = saved - pixelOffset;
        else if (_positioned && resized && hadBounds) x = anchor - pixelOffset;
        int y = !_positioned ? view.Y ?? bounds.Top : bounds.Top;
        MoveInsideDesktop(x, y, bounds); _positioned = true;
    }
    internal void TrackPointer(bool down, long now, int x, int y)
    {
        if (_handle == IntPtr.Zero || !GetWindowRect(_handle, out var bounds)) return;
        bool wasTracking = _drag.Tracking, wasDragging = _drag.Dragging;
        int action = _drag.Observe(down, x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom, x, y, now);
        if (!wasTracking && _drag.Tracking) { _offsetX = x - bounds.Left; _offsetY = y - bounds.Top; }
        if (action == 1) MoveInsideDesktop(x - _offsetX, y - _offsetY, bounds);
        if (action == 2) SavePosition();
        if (wasDragging != _drag.Dragging)
        {
            _outline.Stroke = _drag.Dragging ? Brushes.LightGreen : new SolidColorBrush(Color.FromRgb(34, 197, 94));
        }
    }
    private void MoveInsideDesktop(int x, int y, RectNative bounds)
    {
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        var requested = new RectNative { Left = x, Top = y, Right = x + width, Bottom = y + height };
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromRect(ref requested, 2), ref info)) return;
        // Physical screen coordinates preserve negative origins and mixed DPI monitor placement.
        x = Math.Clamp(x, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width));
        y = Math.Clamp(y, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height));
        SetWindowPos(_handle, IntPtr.Zero, x, y, 0, 0, 0x0015);
    }
    private void SavePosition()
    {
        if (!GetWindowRect(_handle, out var bounds)) return;
        // Both glyphs share one native window and one physical screen position.
        _save(bounds.Left + (int)Math.Round(_mouseOffset * VisualTreeHelper.GetDpi(this).DpiScaleX), bounds.Top);
    }
    [StructLayout(LayoutKind.Sequential)] private struct PointNative { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RectNative { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { internal int Size; internal RectNative Monitor, Work; internal uint Flags; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointNative point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RectNative rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref RectNative rect, int flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
