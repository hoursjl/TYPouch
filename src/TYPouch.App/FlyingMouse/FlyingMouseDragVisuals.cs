using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TYPouch.App.FlyingMouse;

// Edge windows accept only filesystem COPY offers; the preview never intercepts input.
internal sealed class FlyingMouseDragVisuals : IFlyingMouseDragDesktop, IFlyingMouseNativeDragDesktop
{
    private readonly FlyingMouseController _controller;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _timer;
    private readonly List<Window> _edges = [];
    private readonly Dictionary<DragIcon, ImageSource?> _icons = [];
    private Window? _preview, _resumeWindow, _cancelWindow;
    private TextBlock? _caption;
    private ProgressBar? _progress;
    private Point? _dropPosition;
    private DragOffer? _offer;
    private Func<string[], DragDropEffects, Task<bool>>? _capture;
    private Action? _leave;
    private TaskCompletionSource<bool>? _release;
    private bool _watch, _inside, _capturing, _disposed;
    public bool LeftDown => (GetAsyncKeyState(1) & 0x8000) != 0;
    public IFlyingMouseNativeDragSession BeginNativeDrag(Task<string[]> files, CancellationToken token) =>
        new FlyingMouseNativeDrag(files, token);
    internal FlyingMouseDragVisuals(FlyingMouseController controller, Dispatcher ui)
    {
        _controller = controller; _ui = ui;
        _timer = new(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) => Tick(), ui); _timer.Start();
    }
    public void Watch(bool enabled, Func<string[], DragDropEffects, Task<bool>> offer, Action leave)
    { _watch = enabled; _capture = offer; _leave = leave; }
    private void Tick()
    {
        if (_disposed) return;
        bool show = _watch && LeftDown;
        if (show && _edges.Count == 0) CreateEdges();
        foreach (var edge in _edges) { if (show) { if (!edge.IsVisible) edge.Show(); } else edge.Hide(); }
        if (!show && _inside && _release is null) { _inside = false; _leave?.Invoke(); }
        if (_preview?.IsVisible == true)
        {
            // A released transfer belongs to its drop point, independently of the live pointer.
            var point = _dropPosition;
            if (point is null && GetCursorPos(out var cursor)) point = new() { X = cursor.X + 18, Y = cursor.Y + 18 };
            if (point is { } position)
            {
                SetWindowPos(new WindowInteropHelper(_preview).Handle, new IntPtr(-1), position.X, position.Y, 0, 0, 0x15);
                if (_dropPosition is not null && _cancelWindow?.IsVisible == true)
                    SetWindowPos(new WindowInteropHelper(_cancelWindow).Handle, new IntPtr(-1), position.X + 104, position.Y + 51, 0, 0, 0x15);
            }
        }
    }
    private void CreateEdges()
    {
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        foreach (int left in new[] { x, x + width - 8 })
        {
            var edge = MakeWindow(false); edge.Title = "飞鼠文件拖放边沿"; edge.Width = 8; edge.Height = height;
            edge.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); edge.AllowDrop = true;
            edge.PreviewDragEnter += Enter; edge.PreviewDragOver += Over;
            edge.PreviewDragLeave += (_, e) =>
            {
                _inside = false; _capturing = false;
                if (_release is { } release) { _release = null; release.TrySetResult(true); }
                else _leave?.Invoke();
                e.Handled = true;
            };
            edge.PreviewDrop += (_, e) => { e.Effects = DragDropEffects.None; e.Handled = true; _inside = false; _leave?.Invoke(); };
            edge.SourceInitialized += (_, _) => SetWindowPos(new WindowInteropHelper(edge).Handle, new IntPtr(-1), left, y, 8, height, 0x10);
            _edges.Add(edge);
        }
    }
    private static bool Files(DragEventArgs e) => (e.AllowedEffects & DragDropEffects.Copy) != 0 && e.Data.GetDataPresent(DataFormats.FileDrop, false);
    private async void Enter(object sender, DragEventArgs e)
    {
        e.Handled = true; e.Effects = Files(e) ? DragDropEffects.Copy : DragDropEffects.None;
        if (!Files(e) || _capturing || _inside) return;
        _inside = _capturing = true;
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop, false) is string[] paths && _capture is not null)
                await _capture(paths.ToArray(), e.AllowedEffects);
        }
        catch (Exception ex) when (FlyingMouseController.Expected(ex) || ex is ExternalException) { _leave?.Invoke(); }
        finally { _capturing = false; }
    }
    private void Over(object sender, DragEventArgs e) { e.Handled = true; e.Effects = Files(e) ? DragDropEffects.Copy : DragDropEffects.None; }
    public async Task<bool> ReleaseSourceAsync(Guid id)
    {
        if (!_inside || _release is not null || !LeftDown) return false;
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); _release = release;
        // Cancel the source OLE operation after the immutable copy has been captured.
        // Its DragLeave acknowledgement precedes any control grant on another computer.
        var inputs = new[] { Key(0x1B, false), Key(0x1B, true) };
        if (SendInput(2, inputs, Marshal.SizeOf<NativeInput>()) != 2) { _release = null; return false; }
        try { return await release.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { return false; }
        finally { if (ReferenceEquals(_release, release)) _release = null; }
    }
    public void Preview(DragOffer? offer, bool visible)
    {
        if (!visible || offer is null) { _preview?.Hide(); _cancelWindow?.Hide(); if (offer is null) { _offer = null; _dropPosition = null; } return; }
        if (_preview is null) { _preview = MakeWindow(true); _preview.Width = 104; _preview.Height = 92; _preview.Title = "飞鼠拖放预览"; }
        if (_offer?.Id != offer.Id)
        {
            _offer = offer; _dropPosition = null;
            var canvas = new Canvas { Width = 104, Height = 92 };
            for (int i = offer.Icons.Length - 1; i >= 0; i--)
            {
                var view = new Image { Source = Icon(offer.Icons[i]), Width = 40, Height = 40, Opacity = .9 };
                Canvas.SetLeft(view, i * 9); Canvas.SetTop(view, i * 5); canvas.Children.Add(view);
            }
            var count = new Border { CornerRadius = new(6), Background = new SolidColorBrush(Color.FromArgb(225, 20, 80, 45)),
                Padding = new(5, 2, 5, 2), Child = _caption = new TextBlock { Text = offer.Count > 1 ? $"复制 {offer.Count} 项" : "复制", Foreground = Brushes.White, FontSize = 11 } };
            Canvas.SetTop(count, 51); canvas.Children.Add(count);
            _progress = new ProgressBar { Width = 96, Height = 5, Minimum = 0, Maximum = 100,
                Foreground = new SolidColorBrush(Color.FromRgb(50, 190, 105)), Background = new SolidColorBrush(Color.FromArgb(180, 25, 45, 35)),
                BorderThickness = new(0), Visibility = Visibility.Collapsed };
            Canvas.SetTop(_progress, 77); canvas.Children.Add(_progress); _preview.Content = canvas;
        }
        if (!_preview.IsVisible) _preview.Show();
        if (_dropPosition is not null && _cancelWindow is not null && !_cancelWindow.IsVisible) _cancelWindow.Show();
        Tick();
    }
    public void NativeReleased(int x, int y)
    {
        if (_offer is null || _dropPosition is not null) return;
        // Coordinates stay in physical virtual-desktop pixels, including negative monitors.
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        _dropPosition = new() { X = Math.Clamp(x - 20, left, Math.Max(left, left + GetSystemMetrics(78) - 126)),
            Y = Math.Clamp(y - 20, top, Math.Max(top, top + GetSystemMetrics(79) - 92)) };
        if (_progress is not null) { _progress.Visibility = Visibility.Visible; _progress.IsIndeterminate = true; }
        if (_cancelWindow is null)
        {
            // Keep the preview click-through; only this small no-activate window accepts clicks.
            _cancelWindow = MakeWindow(false); _cancelWindow.Title = "取消跨机复制"; _cancelWindow.Width = _cancelWindow.Height = 22;
            var button = new Button { Content = "×", FontSize = 17, Padding = new(0), BorderThickness = new(0),
                Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(225, 20, 80, 45)),
                ToolTip = "取消复制（Esc）", Focusable = false };
            button.Click += (_, _) => _controller.CancelDrag?.Invoke();
            _cancelWindow.Content = button;
        }
        if (_preview?.IsVisible == true) _cancelWindow.Show();
        Tick();
    }
    public void NativeProgress(string text)
    {
        if (_caption is not null) _caption.Text = text;
        if (_dropPosition is not null && text == "正在交给应用" && _progress is not null)
        { _progress.IsIndeterminate = false; _progress.Value = 100; }
    }
    public void NativeTransferProgress(long copied, long total)
    {
        if (_dropPosition is null || _progress is null) return;
        double percent = Math.Clamp(copied * 100d / Math.Max(1, total), 0, 100);
        _progress.IsIndeterminate = false; _progress.Value = percent;
        if (_caption is not null) _caption.Text = $"复制 {(int)percent}%";
    }
    internal ImageSource? Icon(DragIcon icon)
    {
        if (_icons.TryGetValue(icon, out var image)) return image;
        var info = new ShellInfo();
        if (SHGetFileInfo(icon.Folder ? "folder" : icon.Extension.Length == 0 ? "file" : icon.Extension, icon.Folder ? 0x10u : 0x80u,
            ref info, (uint)Marshal.SizeOf<ShellInfo>(), 0x110) != IntPtr.Zero && info.Icon != IntPtr.Zero)
        {
            try { image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(40, 40)); image.Freeze(); }
            finally { DestroyIcon(info.Icon); }
        }
        if (_icons.Count >= 64) _icons.Clear(); _icons[icon] = image; return image;
    }
    public FlyingMouseDropPoint? Capture(int? x = null, int? y = null) => FlyingMouseDropTarget.Capture(x, y);
    public string? Resolve(FlyingMouseDropPoint? point) => FlyingMouseDropTarget.Resolve(point);
    public void Resume(string[] paths, DragDropEffects effects)
    {
        _ui.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_disposed || !(_controller.Receiving || _controller.Sharing && _controller.CurrentTarget == _controller.LocalId)) return;
            if (_controller.Receiving) _controller.RestoreDragButton?.Invoke();
            if (!LeftDown) return;
            _resumeWindow ??= MakeWindow(true); _resumeWindow.Width = _resumeWindow.Height = 1;
            _resumeWindow.Left = _resumeWindow.Top = -30000; _resumeWindow.Show();
            try
            {
                var data = new DataObject(); data.SetData(DataFormats.FileDrop, paths);
                // A local drag regains the source computer's normal OLE copy/move rules.
                DragDrop.DoDragDrop(_resumeWindow, data, effects);
            }
            finally { _resumeWindow.Hide(); }
        });
    }
    private static Window MakeWindow(bool transparent)
    {
        var window = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
            Background = Brushes.Transparent, ShowActivated = false, ShowInTaskbar = false, Topmost = true, Focusable = false, IsHitTestVisible = !transparent };
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000000 | 0x80 | (transparent ? 0x20 : 0));
        };
        return window;
    }
    public void Dispose()
    {
        _disposed = true; _timer.Stop(); _release?.TrySetResult(false);
        foreach (var edge in _edges) edge.Close(); _edges.Clear(); _preview?.Close(); _resumeWindow?.Close(); _cancelWindow?.Close();
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct ShellInfo
    { public IntPtr Icon; public int Index; public uint Attributes; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Display; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Type; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData { [FieldOffset(0)] public Keyboard Keyboard; [FieldOffset(0)] public Mouse Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Sequential)] private struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Mouse { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    private static NativeInput Key(ushort code, bool up) => new() { Type = 1, Data = new() { Keyboard = new() { Key = code, Flags = up ? 2u : 0 } } };
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")] private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellInfo info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
