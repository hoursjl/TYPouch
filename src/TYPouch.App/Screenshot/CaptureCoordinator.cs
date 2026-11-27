using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using TYPouch.App.Services;

namespace TYPouch.App.Screenshot;

// The capture session has no dependency on networking, search or translation services.
internal sealed class CaptureCoordinator : IDisposable
{
    private readonly List<SelectionOverlay> _overlays = new();
    private readonly List<PinnedImageWindow> _pins = new();
    private readonly List<ScreenshotTextWindow> _textWindows = new();
    private readonly Func<BitmapSource, CancellationToken, Task<OfflineOcrResult>> _recognize;
    private readonly Action<string> _copyColor;
    private readonly AppLog? _log;
    private ScrollCaptureWindow? _scroll;
    private bool _busy;
    private bool _closing;
    private bool _displayChangePending;
    public bool IsActive { get; private set; }
    internal bool ToolbarHidden { get; set; }
    public CapturedDesktop? Desktop { get; private set; }
    public AnnotationDocument? Document { get; private set; }
    public SelectionOverlay? ActiveOverlay { get; private set; }
    internal Point PointerPosition { get; private set; }
    internal SelectionOverlay? PointerOverlay { get; private set; }
    public CaptureTool Tool { get; set; }
    public Color Color { get; set; } = Colors.OrangeRed;
    public double StrokeWidth { get; set; } = 3;
    public int MosaicBlockSize { get; set; } = 12;
    public bool MosaicStrokeMode { get; set; }
    public int SelectedObject { get; set; } = -1;
    public Annotation? Preview { get; set; }
    public event Action<string>? Notice;
    public event Action? SessionEnded;
    public Func<string, CancellationToken, Task<string>>? TranslateTextAsync { get; set; }
    public Action? OpenTranslationSettings { get; set; }
    public Action? OpenOcrSettings { get; set; }

    public CaptureCoordinator(Func<BitmapSource, CancellationToken, Task<OfflineOcrResult>>? recognize = null,
        Func<string>? selectedOcrEngine = null, Action<string>? copyColor = null, AppLog? log = null)
    {
        // Resolve the saved engine per request so existing capture sessions see settings changes.
        _recognize = recognize ?? ((image, token) => new OfflineOcrService(engine: selectedOcrEngine?.Invoke() ?? "rapid").RecognizeAsync(image, token));
        _copyColor = copyColor ?? CaptureOutputService.CopyText;
        _log = log;
    }

    internal void ObservePointer(SelectionOverlay overlay, Point point)
    {
        if (!IsActive || _closing || !_overlays.Contains(overlay)) return;
        var previous = PointerOverlay;
        PointerPosition = point; PointerOverlay = overlay;
        if (previous != overlay) previous?.RefreshPointer();
    }

    internal bool CopyColor(SelectionOverlay overlay)
    {
        var point = PointerPosition;
        if (!IsActive || _busy || _closing || !_overlays.Contains(overlay) || !overlay.IsVisible ||
            Desktop is not { } desktop || Document is not { Selection.IsEmpty: true } ||
            CapturePixelColor.At(desktop.Image, point) is not { } color) return false;
        var pixel = new Point(desktop.Bounds.X + Math.Min(Math.Floor(point.X), desktop.Image.PixelWidth - 1) + .5,
            desktop.Bounds.Y + Math.Min(Math.Floor(point.Y), desktop.Image.PixelHeight - 1) + .5);
        if (!desktop.Monitors.Any(m => new Rect(m.Bounds.X, m.Bounds.Y, m.Bounds.Width, m.Bounds.Height).Contains(pixel))) return false;
        _busy = true;
        try
        {
            _copyColor(CapturePixelColor.Hex(color));
            if (IsActive && _overlays.Contains(overlay)) PointerOverlay?.SetColorNotice("色号已复制");
        }
        catch (Exception ex) when (Expected(ex)) { if (IsActive && _overlays.Contains(overlay)) PointerOverlay?.SetColorNotice(ex.Message); }
        finally { _busy = false; }
        return true;
    }

    public Task RecognizeAsync(bool translate)
    {
        if (_busy || Desktop is null || Document is null || Document.Selection.IsEmpty) return Task.CompletedTask;
        _busy = true;
        try
        {
            ActiveOverlay?.CommitText();
            var image = AnnotationRenderer.Flatten(Desktop.Image, Document);
            var window = new ScreenshotTextWindow(image, RecognizeWithDiagnosticsAsync, TranslateTextAsync, translate, openSettings: OpenTranslationSettings, openOcrSettings: OpenOcrSettings);
            _textWindows.Add(window); window.Closed += (_, _) => _textWindows.Remove(window);
            Cancel(); window.Show();
        }
        catch (Exception ex) when (Expected(ex)) { ActiveOverlay?.SetNotice(ex.Message); Notice?.Invoke(ex.Message); }
        finally { _busy = false; }
        return Task.CompletedTask;
    }

    private async Task<OfflineOcrResult> RecognizeWithDiagnosticsAsync(BitmapSource image, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            var result = await _recognize(image, token).ConfigureAwait(false);
            _log?.QueueWrite(result.Ok ? AppLogEvent.OcrCompleted : AppLogEvent.OcrFailed,
                result.Ok ? AppLogLevel.Debug : AppLogLevel.Warning,
                elapsed: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return result;
        }
        catch (Exception ex) when (Expected(ex) && ex is not OperationCanceledException)
        {
            _log?.QueueWrite(AppLogEvent.OcrFailed, AppLogLevel.Warning, ex.HResult,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
    }

    public void Start()
    {
        if (IsActive) return;
        IsActive = true;
        try
        {
            // Freeze the screen before any capture UI becomes visible.
            Begin(CaptureBackend.Capture());
            _log?.QueueWrite(AppLogEvent.CaptureStarted, AppLogLevel.Debug);
        }
        catch (Exception ex) when (Expected(ex))
        {
            _log?.QueueWrite(AppLogEvent.CaptureFailed, AppLogLevel.Warning, ex.HResult);
            Cancel(); Notice?.Invoke("截图未能启动：" + ex.Message);
        }
    }

    internal void Begin(CapturedDesktop desktop)
    {
        if (_overlays.Count != 0) return;
        IsActive = true;
        ToolbarHidden = false;
        Desktop = desktop;
        PointerPosition = CaptureBackend.CursorPosition() is { } cursor
            ? cursor - new Vector(desktop.Bounds.X, desktop.Bounds.Y) : new Point();
        Document = new(desktop.Image.PixelWidth, desktop.Image.PixelHeight);
        Document.Changed += Refresh;
        Tool = CaptureTool.Select;
        SelectedObject = -1;
        using var awareness = new CaptureBackend.PhysicalDpiScope();
        foreach (var monitor in desktop.Monitors)
        {
            var overlay = new SelectionOverlay(this, desktop, monitor);
            _overlays.Add(overlay);
            if (PointerPosition.X >= monitor.Bounds.X - desktop.Bounds.X && PointerPosition.X < monitor.Bounds.X - desktop.Bounds.X + monitor.Bounds.Width &&
                PointerPosition.Y >= monitor.Bounds.Y - desktop.Bounds.Y && PointerPosition.Y < monitor.Bounds.Y - desktop.Bounds.Y + monitor.Bounds.Height) PointerOverlay = overlay;
            ActiveOverlay = overlay;
            overlay.Show();
        }
        Refresh();
    }

    internal void DisplayChanged(SelectionOverlay overlay)
    {
        if (!IsActive || _closing || _displayChangePending || !_overlays.Contains(overlay)) return;
        _displayChangePending = true;
        // Close outside WndProc; a callback from an older session must not affect a new one.
        overlay.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
        {
            if (!IsActive || _closing || !_overlays.Contains(overlay)) return;
            _displayChangePending = false;
            Cancel();
            Notice?.Invoke("显示器布局或缩放已变化，请重新截图。");
        }));
    }
    public void Use(SelectionOverlay overlay) { ActiveOverlay = overlay; Refresh(); }

    internal void Reselect(SelectionOverlay requester)
    {
        if (!IsActive || _busy || _closing || _displayChangePending || _scroll is not null || Desktop is not { } desktop
            || !_overlays.Contains(requester) || !requester.IsVisible || _overlays.Any(o => o.IsDragging)) return;
        var document = new AnnotationDocument(desktop.Image.PixelWidth, desktop.Image.PixelHeight);
        // Detach every editor before replacing history, so focus loss cannot commit a discarded draft.
        foreach (var overlay in _overlays) overlay.DiscardSelectionState();
        if (Document is { } previous) previous.Changed -= Refresh;
        Document = document; document.Changed += Refresh;
        Tool = CaptureTool.Select; SelectedObject = -1; Preview = null; ToolbarHidden = false;
        ActiveOverlay = requester; Refresh();
    }

    public void SelectMonitorAt(Point physicalPoint)
    {
        if (Desktop is null) return;
        for (var i = 0; i < Desktop.Monitors.Count; i++)
        {
            var bounds = Desktop.Monitors[i].Bounds;
            if (physicalPoint.X < bounds.X || physicalPoint.X >= bounds.X + bounds.Width
                || physicalPoint.Y < bounds.Y || physicalPoint.Y >= bounds.Y + bounds.Height) continue;
            ActiveOverlay = _overlays[i];
            Document?.SetSelection(new(bounds.X - Desktop.Bounds.X, bounds.Y - Desktop.Bounds.Y, bounds.Width, bounds.Height));
            return;
        }
    }

    public void Refresh()
    {
        foreach (var overlay in _overlays) overlay.Refresh();
    }

    public void ApplyStyle()
    {
        if (Document is { } document && SelectedObject >= 0 && SelectedObject < document.Items.Count)
            document.Replace(SelectedObject, document.Items[SelectedObject] with { Color = Color, Width = StrokeWidth });
    }

    public async Task CompleteAsync(string action)
    {
        if (_busy || Desktop is null || Document is null || Document.Selection.IsEmpty) return;
        _busy = true;
        try
        {
            ActiveOverlay?.CommitText();
            var image = AnnotationRenderer.Flatten(Desktop.Image, Document);
            if (action == "copy") await CaptureOutputService.CopyAsync(image);
            else if (action == "save")
            {
                var dialog = new SaveFileDialog
                {
                    Title = "保存截图", Filter = CaptureOutputService.ImageFileFilter, DefaultExt = ".png", AddExtension = true,
                    FileName = "TYPouch-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png"
                };
                if (dialog.ShowDialog(ActiveOverlay) != true) return;
                CaptureOutputService.Save(image, dialog.FileName);
            }
            else if (action == "pin")
            {
                if (_pins.Count >= 8) throw new InvalidOperationException("最多同时保留8张贴图，请先关闭部分贴图。");
                var pin = new PinnedImageWindow(image, null, _recognize, TranslateTextAsync, OpenTranslationSettings, OpenOcrSettings);
                _pins.Add(pin);
                pin.Closed += (_, _) => _pins.Remove(pin);
                Cancel();
                pin.Show();
                return;
            }
            Cancel();
        }
        catch (Exception ex) when (Expected(ex)) { ActiveOverlay?.SetNotice(ex.Message); }
        finally { _busy = false; }
    }

    public void StartScroll()
    {
        if (_busy || _scroll is not null || Desktop is null || Document is null || Document.Selection.IsEmpty) return;
        ActiveOverlay?.CommitText();
        if (Document.Items.Count != 0)
        { ActiveOverlay?.SetNotice("长图需从未标注选区开始，请撤销已有标注，避免丢失遮挡内容。"); return; }
        _busy = true;
        try
        {
            var desktop = Desktop;
            var selection = Document.Selection;
            var region = new Int32Rect(desktop.Bounds.X + selection.X, desktop.Bounds.Y + selection.Y, selection.Width, selection.Height);
            var first = new CroppedBitmap(desktop.Image, selection); first.Freeze();
            var bounds = desktop.Bounds;
            var monitors = desktop.Monitors.ToArray();
            _scroll = new(first, region, area =>
            {
                var current = CaptureBackend.Capture();
                if (current.Bounds != bounds || !current.Monitors.SequenceEqual(monitors))
                    throw new InvalidOperationException("显示器布局已变化，请关闭并重新选择长截图区域。");
                var frame = new CroppedBitmap(current.Image, new Int32Rect(area.X - bounds.X, area.Y - bounds.Y, area.Width, area.Height));
                frame.Freeze(); return frame;
            });
            _scroll.Closed += (_, _) => Cancel();
            // Overlay closure must not end the session while it transitions to scroll capture.
            _closing = true;
            try { ReleaseOverlays(); }
            finally { _closing = false; }
            _scroll.Show();
        }
        catch (Exception ex) when (Expected(ex))
        { if (_overlays.Count == 0) Cancel(); else { _scroll?.Close(); _scroll = null; } Notice?.Invoke("长截图未能启动：" + ex.Message); }
        finally { _busy = false; }
    }

    private void ReleaseOverlays()
    {
        foreach (var overlay in _overlays.ToArray()) overlay.Close();
        _overlays.Clear();
        if (Document is not null) Document.Changed -= Refresh;
        Desktop = null; Document = null; ActiveOverlay = null; PointerOverlay = null; Preview = null;
    }

    public void Cancel()
    {
        if (_closing) return;
        _closing = true;
        try
        {
            _displayChangePending = false;
            var scroll = _scroll; _scroll = null; scroll?.Close();
            ReleaseOverlays();
            var wasActive = IsActive;
            IsActive = false;
            if (wasActive) SessionEnded?.Invoke();
        }
        finally { _closing = false; }
    }

    public void Dispose()
    {
        Cancel();
        foreach (var pin in _pins.ToArray()) pin.Close();
        _pins.Clear();
        foreach (var text in _textWindows.ToArray()) text.Close();
        _textWindows.Clear();
    }

    internal static bool Expected(Exception ex) => ex is InvalidOperationException or IOException or UnauthorizedAccessException
        or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException or NotSupportedException or ArgumentException;
}
