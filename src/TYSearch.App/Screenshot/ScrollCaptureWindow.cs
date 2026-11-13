using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TYSearch.App.Screenshot;

// One acquisition task owns stitching; output waits before reading the image.
internal sealed class ScrollCaptureWindow : Window
{
    private ScrollStitcher _stitch;
    private readonly BitmapSource _first;
    private readonly Int32Rect _region;
    private readonly Func<Int32Rect, BitmapSource> _capture;
    private readonly Func<ScrollDirection, bool, bool> _scroll;
    private readonly ScrollCaptureInput? _inputOwner;
    private readonly Func<BitmapSource, string, Window, Task<bool>> _output;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12,
        Foreground = ScreenshotToolbarVisuals.Ink, Margin = new(8, 6, 8, 7), MaxWidth = 455 };
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, MaxWidth = 220, MaxHeight = 360 };
    private readonly Button _vertical;
    private readonly Button _horizontal;
    private readonly Button _automatic;
    private readonly MenuItem _autoForward = new() { Name = "LongAutoForward" };
    private readonly MenuItem _autoReverse = new() { Name = "LongAutoReverse" };
    private readonly HashSet<Window> _excludedChrome = new();
    private Window? _previewWindow;
    private Window? _outline;
    private readonly List<Window> _outlineEdges = new();
    private LongImageEditorWindow? _editor;
    private Task _flight = Task.CompletedTask;
    private ScrollDirection _direction;
    private bool _auto;
    private bool _reverseAuto;
    private bool _resumeTimerAfterMenu;
    private bool _resumeAutoAfterMenu;
    private bool _busy;
    private bool _closed;
    private bool _layoutInvalid;
    private bool _awaitingAlignment;
    private int _duplicates;
    private int _captureVersion;
    public bool IsCollecting { get; private set; } = true;

    public ScrollCaptureWindow(BitmapSource first, Int32Rect region, Func<Int32Rect, BitmapSource> capture)
        : this(first, region, capture, CreateScrollInput(region), OutputAsync) { }

    public ScrollCaptureWindow(BitmapSource first, Int32Rect region, Func<Int32Rect, BitmapSource> capture,
        Func<ScrollDirection, bool> scroll) : this(first, region, capture, scroll, OutputAsync) { }

    internal ScrollCaptureWindow(BitmapSource first, Int32Rect region, Func<Int32Rect, BitmapSource> capture,
        Func<ScrollDirection, bool> scroll, Func<BitmapSource, string, Window, Task<bool>> output)
        : this(first, region, capture, AdaptScroll(scroll), output)
    { _inputOwner = scroll.Target as ScrollCaptureInput; }

    internal ScrollCaptureWindow(BitmapSource first, Int32Rect region, Func<Int32Rect, BitmapSource> capture,
        Func<ScrollDirection, bool, bool> scroll, Func<BitmapSource, string, Window, Task<bool>> output)
    {
        ArgumentNullException.ThrowIfNull(first); ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(scroll); ArgumentNullException.ThrowIfNull(output);
        _first = first.IsFrozen ? first : first.Clone(); _first.Freeze();
        _stitch = new(_first); _region = region; _capture = capture; _scroll = scroll; _output = output;
        _inputOwner = scroll.Target as ScrollCaptureInput;
        Title = "TYsearch 长截图"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight; ShowInTaskbar = false; ShowActivated = false; Topmost = true;
        Background = Brushes.White;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        _vertical = Add(row, "LongToolbarBtnSetDirectionV", "竖向截图", "scroll-down", () => _ = SetDirectionAsync(ScrollDirection.Vertical), "竖向");
        _horizontal = Add(row, "LongToolbarBtnSetDirectionH", "横向截图", "arrow", () => _ = SetDirectionAsync(ScrollDirection.Horizontal), "横向");
        row.Children.Add(ScreenshotToolbarVisuals.Separator());
        _automatic = Add(row, "LongToolbarBtnAutoScroll", "自动滚动 / 停止；右键选择上下或左右方向", "scroll-down", ToggleAutoScroll, "自动向下");
        _automatic.Width = 94;
        _automatic.ContextMenu = new ContextMenu();
        _automatic.ContextMenu.Items.Add(_autoForward); _automatic.ContextMenu.Items.Add(_autoReverse);
        _automatic.ContextMenu.Opened += (_, _) => PauseForDirectionMenu();
        _automatic.ContextMenu.Closed += (_, _) => ResumeAfterDirectionMenu();
        _autoForward.Click += (_, _) => _ = SetAutoDirectionAsync(false);
        _autoReverse.Click += (_, _) => _ = SetAutoDirectionAsync(true);
        row.Children.Add(ScreenshotToolbarVisuals.Separator());
        Add(row, "LongToolbarBtnEdit", "编辑长截图", "pen", () => _ = EditAsync());
        Add(row, "LongToolbarBtnSave", "保存长截图 Ctrl+S", "save", () => _ = FinishAsync("save"));
        Add(row, "LongToolbarBtnExit", "退出长截图 Esc", "exit", Close);
        Add(row, "LongToolbarBtnFinish", "完成并复制 Enter", "finish", FinishCapture, "完成").Margin = new(0);
        var root = new StackPanel(); root.Children.Add(ScreenshotToolbarVisuals.Frame(row)); root.Children.Add(_status); Content = root;
        _timer.Tick += (_, _) => _ = CaptureNextAsync();
        Loaded += (_, _) => OpenCapture();
        SourceInitialized += (_, _) => (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(WindowMessage);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
            else if (e.Key == Key.Enter) { FinishCapture(); e.Handled = true; }
            else if (e.Key == Key.S && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            { _ = FinishAsync("save"); e.Handled = true; }
        };
        Closed += (_, _) =>
        {
            _closed = true; _captureVersion++; IsCollecting = false; _auto = false; _timer.Stop();
            _previewWindow?.Close();
            foreach (var edge in _outlineEdges) edge.Close();
            _editor?.Close(); _preview.Source = null;
        };
        UpdateButtons(); Status("可缓慢上下滚动页面。自动滚动跟随最近方向，右键可选择方向。请选取纯滚动内容区域。");
    }

    private static Func<ScrollDirection, bool, bool> CreateScrollInput(Int32Rect region) =>
        new ScrollCaptureInput(region).ScrollStep;

    private static Func<ScrollDirection, bool, bool> AdaptScroll(Func<ScrollDirection, bool> scroll)
    {
        ArgumentNullException.ThrowIfNull(scroll);
        return (direction, reverse) => !reverse && scroll(direction);
    }

    private static Button Add(Panel row, string name, string tip, string icon, Action action, string? text = null)
    {
        var button = ScreenshotToolbarVisuals.Button(name, tip, icon, action, text); row.Children.Add(button); return button;
    }

    private void OpenCapture()
    {
        if (_closed || _previewWindow is not null) return;
        try
        {
            ExcludeCapture(this);
            ScrollCapturePlacement.Place(this, _region, false);
            _preview.Source = _stitch.CreatePreview();
            _previewWindow = new Window { Owner = this, Title = "长截图预览", WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight,
                ShowActivated = false, ShowInTaskbar = false, Topmost = true, Content = ScreenshotToolbarVisuals.Frame(_preview) };
            _previewWindow.Show(); ExcludeCapture(_previewWindow); ScrollCapturePlacement.MakeClickThrough(_previewWindow);
            ScrollCapturePlacement.Place(_previewWindow, _region, true);
            // External strips stay visible even when intersecting toolbar chrome must hide.
            foreach (var bounds in ScrollCaptureOutline.EdgeBounds(_region))
            {
                var edge = new ScrollCaptureOutline(bounds);
                _outlineEdges.Add(edge); _outline ??= edge;
                edge.ShowAtBounds();
            }
            if (IsCollecting && !_layoutInvalid) _timer.Start();
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { StopForError("长截图窗口未能定位：" + ex.Message); }
    }

    private IntPtr WindowMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if ((message is 0x007e or 0x02e0) && !_closed)
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                _layoutInvalid = true; _captureVersion++; IsCollecting = false; _timer.Stop(); SetAuto(false);
                foreach (var edge in _outlineEdges) edge.Hide();
                Status("显示器布局或缩放已变化，已停止采集并保留长图。可保存，或退出后重新选区。");
            }));
        return IntPtr.Zero;
    }

    public void ToggleAutoScroll()
    {
        if (_closed || _busy || !IsCollecting || _layoutInvalid) return;
        if (!_auto) _inputOwner?.Reset();
        SetAuto(!_auto); _duplicates = 0;
        Status(_auto ? $"正在自动{AutoDirectionText}滚动，点击停止可改为手动。" : "已停止自动滚动，可继续双向滚动页面。");
    }

    private string AutoDirectionText => _direction == ScrollDirection.Vertical
        ? (_reverseAuto ? "向上" : "向下") : (_reverseAuto ? "向左" : "向右");

    private async Task SetAutoDirectionAsync(bool reverse)
    {
        if (_closed || _busy || !IsCollecting || _layoutInvalid) return;
        _resumeAutoAfterMenu = false;
        _busy = true; SetAuto(false);
        try
        {
            // Direction changes wait for the current producer before sending another wheel.
            await _flight;
            if (_closed || !IsCollecting || _layoutInvalid) return;
            _reverseAuto = reverse; _duplicates = 0; _inputOwner?.Reset(); SetAuto(true);
            Status($"正在自动{AutoDirectionText}滚动，点击停止可改为手动。");
        }
        finally { _busy = false; RestoreChrome(); UpdateButtons(); }
    }

    private void SetAuto(bool enabled)
    {
        _auto = enabled; UpdateButtons();
    }

    public Task CaptureNextAsync()
    {
        if (_closed || _busy || !IsCollecting || !_flight.IsCompleted || _automatic.ContextMenu.IsOpen) return Task.CompletedTask;
        _flight = CaptureFrameAsync(); return _flight;
    }

    private void PauseForDirectionMenu()
    {
        // A ContextMenu owns a separate HWND and cannot inherit capture exclusion from the toolbar.
        _resumeTimerAfterMenu = _timer.IsEnabled; _resumeAutoAfterMenu = _auto;
        _timer.Stop(); SetAuto(false); _captureVersion++;
    }

    private void ResumeAfterDirectionMenu()
    {
        if (!_closed && IsCollecting && !_layoutInvalid)
        {
            if (_resumeAutoAfterMenu && !_busy) SetAuto(true);
            if (_resumeTimerAfterMenu) _timer.Start();
        }
        _resumeTimerAfterMenu = false; _resumeAutoAfterMenu = false;
    }

    private async Task CaptureFrameAsync()
    {
        var hidden = false; var inputHidden = false; var version = _captureVersion;
        try
        {
            if (_auto)
            {
                // Excluded chrome can still intercept hit testing; hide it only while targeting the wheel.
                inputHidden = HideChrome(forInput: true);
                var accepted = _scroll(_direction, _reverseAuto);
                if (inputHidden) { RestoreChrome(); inputHidden = false; }
                if (!accepted) { SetAuto(false); Status("目标窗口已变化或不接受自动滚动，已停止。可继续手动滚动。"); return; }
            }
            hidden = HideChrome(forInput: false);
            if (hidden || _auto) await Task.Delay(180);
            if (_closed || !IsCollecting || version != _captureVersion || _automatic.ContextMenu.IsOpen) return;
            var frame = await Task.Run(() => _capture(_region));
            // A capture spanning a display change has no valid coordinate contract.
            if (_closed || version != _captureVersion) return;
            var result = await Task.Run(() =>
            {
                var status = _stitch.Append(frame);
                return (status, preview: status == StitchResult.Added ? _stitch.CreatePreview() : null);
            });
            if (_closed || version != _captureVersion) return;
            if (result.status is StitchResult.Added or StitchResult.Overlap or StitchResult.Recovered)
            {
                var recovered = _awaitingAlignment || result.status == StitchResult.Recovered;
                _awaitingAlignment = false;
                _duplicates = 0;
                _timer.Interval = TimeSpan.FromMilliseconds(_auto ? 320 : 160);
                if (result.preview is not null) _preview.Source = result.preview;
                if (!_auto && result.status != StitchResult.Recovered && _stitch.LastAdvance != 0) _reverseAuto = _stitch.LastAdvance < 0;
                Status(recovered ? "已重新对齐，已恢复续接。可继续缓慢双向滚动，已有内容不会重复拼接。" :
                    _auto ? $"正在自动{AutoDirectionText}滚动，点击停止可改为手动。" : "可继续双向滚动；已截区域不会重复拼接。");
            }
            else if (result.status == StitchResult.Duplicate)
            {
                if (_awaitingAlignment)
                { _awaitingAlignment = false; _duplicates = 0; Status("已重新对齐，已恢复续接。可继续缓慢双向滚动。"); }
                if (++_duplicates >= 3)
                {
                    _timer.Interval = TimeSpan.FromMilliseconds(320);
                    if (_auto) { SetAuto(false); Status("画面已连续停止变化，自动滚动已停止。可编辑、保存或完成。"); }
                }
            }
            else if (result.status == StitchResult.Unmatched)
            {
                _awaitingAlignment = true; SetAuto(false); _timer.Interval = TimeSpan.FromMilliseconds(160);
                Status("画面未对齐，已保留长图。请回滚到预览中已经截过的内容，缓慢滚动；重新对齐后会自动续接。");
            }
            else
            { IsCollecting = false; _timer.Stop(); SetAuto(false); Status("已达100帧、32700像素边长或像素上限，已保留长图。请保存或完成。"); }
            UpdateButtons();
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex))
        { if (!_closed) StopForError("采集已停止，已保留长图：" + ex.Message); }
        finally
        {
            if (!_closed && !_busy && (hidden || inputHidden)) RestoreChrome();
        }
    }

    private bool HideChrome(bool forInput)
    {
        var hidden = false;
        foreach (var window in new[] { _previewWindow, this })
            if (window is not null && window.IsVisible && (forInput || !_excludedChrome.Contains(window))
                && ScrollCapturePlacement.Intersects(window, _region))
            { window.Hide(); hidden = true; }
        return hidden;
    }

    private void ExcludeCapture(Window window)
    {
        // Older systems fall back to temporarily hiding intersecting chrome during capture.
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (SetWindowDisplayAffinity(handle, 0x11) && GetWindowDisplayAffinity(handle, out var affinity) && affinity == 0x11)
            _excludedChrome.Add(window);
    }

    private async Task SetDirectionAsync(ScrollDirection direction)
    {
        if (_closed || _busy || !IsCollecting || _direction == direction) return;
        _busy = true; SetAuto(false);
        try
        {
            await _flight;
            if (_closed) return;
            if (_stitch.Frames != 1) { Status("已拼接内容，请完成或退出后重新选择方向，避免丢失长图。"); return; }
            _direction = direction; _reverseAuto = false; _stitch = new(_first, direction); _preview.Source = _stitch.CreatePreview();
            Status(direction == ScrollDirection.Vertical ? "已选择竖向，可缓慢上下滚动页面。" : "已选择横向，可左右滚动页面；目标窗口需支持水平滚动。");
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { Status(ex.Message); }
        finally { _busy = false; RestoreChrome(); UpdateButtons(); }
    }

    public void FinishCapture() => _ = FinishAsync("copy");

    internal async Task FinishAsync(string action)
    {
        if (_closed || _busy) return;
        _busy = true; IsCollecting = false; _timer.Stop(); SetAuto(false);
        try
        {
            await _flight;
            if (_closed) return;
            var image = await Task.Run(() => _stitch.Flatten());
            if (_closed) return;
            // A pending fallback capture may have hidden the owner before output started.
            RestoreChrome();
            if (await _output(image, action, this) && !_closed) Close();
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { if (!_closed) Status(ex.Message); }
        finally { _busy = false; if (!_closed) { RestoreChrome(); UpdateButtons(); } }
    }

    internal async Task EditAsync()
    {
        if (_closed || _busy || _editor is not null) return;
        _busy = true; IsCollecting = false; _timer.Stop(); SetAuto(false);
        try
        {
            await _flight;
            if (_closed) return;
            var image = await Task.Run(() => _stitch.Flatten());
            if (_closed) return;
            Hide(); _previewWindow?.Hide();
            foreach (var edge in _outlineEdges) edge.Hide();
            var completed = false;
            _editor = new LongImageEditorWindow(image, async (bitmap, action, owner) =>
            { completed = await _output(bitmap, action, owner); return completed; }) { Owner = this };
            _editor.Closed += (_, _) =>
            {
                _editor = null;
                if (_closed) return;
                if (completed) Close(); else { RestoreChrome(); Status("采集已停止，长图已保留，可继续编辑、保存或完成。"); }
            };
            _editor.Show();
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { if (!_closed) { RestoreChrome(); Status(ex.Message); } }
        finally { _busy = false; UpdateButtons(); }
    }

    public BitmapSource GetOutput()
    {
        if (!_flight.IsCompleted) throw new InvalidOperationException("正在拼接，请稍后完成。");
        return _stitch.Flatten();
    }

    private void RestoreChrome()
    {
        if (_closed || _editor is not null) return;
        Show(); _previewWindow?.Show();
        if (!_layoutInvalid)
            foreach (var edge in _outlineEdges)
                if (!edge.IsVisible) ((ScrollCaptureOutline)edge).ShowAtBounds();
    }

    private static async Task<bool> OutputAsync(BitmapSource image, string action, Window owner)
    {
        if (action == "copy") { await CaptureOutputService.CopyAsync(image); return true; }
        if (action != "save") throw new ArgumentException("未知的长图输出操作。", nameof(action));
        var dialog = new SaveFileDialog { Title = "保存长截图", Filter = CaptureOutputService.ImageFileFilter,
            DefaultExt = ".png", AddExtension = true, FileName = "TYsearch-long-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png" };
        if (dialog.ShowDialog(owner) != true) return false;
        CaptureOutputService.Save(image, dialog.FileName); return true;
    }

    private void StopForError(string message)
    { IsCollecting = false; _timer.Stop(); SetAuto(false); Status(message); }

    private void UpdateButtons()
    {
        _vertical.Background = _direction == ScrollDirection.Vertical ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        _horizontal.Background = _direction == ScrollDirection.Horizontal ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        _automatic.Background = _auto ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        _automatic.IsEnabled = IsCollecting && !_layoutInvalid && !_busy;
        ((TextBlock)((StackPanel)_automatic.Content).Children[1]).Text = _auto ? "停止滚动" : "自动" + AutoDirectionText;
        _autoForward.Header = _direction == ScrollDirection.Vertical ? "自动向下" : "自动向右";
        _autoReverse.Header = _direction == ScrollDirection.Vertical ? "自动向上" : "自动向左";
        _autoForward.IsEnabled = _autoReverse.IsEnabled = _automatic.IsEnabled;
    }

    private void Status(string text)
    {
        _status.Foreground = _awaitingAlignment ? Brushes.DarkOrange : ScreenshotToolbarVisuals.Ink;
        _status.Text = $"{_stitch.Width} × {_stitch.Height} 像素 · {_stitch.Frames} 帧  {text}";
    }

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
}
