using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TYPouch.App.Screenshot;

internal sealed class SelectionOverlay : Window
{
    private readonly CaptureCoordinator _session;
    private readonly CapturedDesktop _desktop;
    private readonly CaptureMonitor _monitor;
    private readonly SelectionSurface _surface;
    private readonly Canvas _layer = new();
    private readonly Border _toolbar;
    private readonly Border _toolOptions;
    private readonly StackPanel _penOptions = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _fontOptions = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _colorOptions = new() { Orientation = Orientation.Horizontal };
    private readonly Slider _mosaicSlider = new();
    private readonly StackPanel _mosaicOptions;
    private readonly WatermarkOptions _watermarkOptions = new();
    private bool _mosaicDragging;
    private long? _mosaicRevision;
    private readonly Border _currentColor = new() { Width = 24, Height = 24, Margin = new(7, 0, 5, 0), BorderBrush = Brushes.Gray, BorderThickness = new(1) };
    private readonly ComboBox _fontSize = new() { Name = "CameraPelletteFontSize", Width = 48, Height = 22, Margin = new(4, 0, 3, 0) };
    private bool _updatingOptions;
    private HwndSource? _displaySource;
    private readonly TextBlock _notice = new() { Foreground = Brushes.DimGray, Margin = new(6), TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<CaptureTool, Button> _tools = new();
    private TextBox? _text;
    private Point _textPoint;
    private int _editingText = -1;
    private bool _settingText;
    private Annotation? _markerDraft;
    private Point _start;
    private Point _cursor;
    private string _colorNotice = "";
    private Rect _original;
    private Annotation? _originalItem;
    private readonly List<Point> _points = new();
    private bool _dragging;
    private int _handle = -1;
    private bool _moving;
    private Rect _hover = Rect.Empty;
    private double ScaleX => _monitor.Bounds.Width / Math.Max(1, _surface.ActualWidth);
    private double ScaleY => _monitor.Bounds.Height / Math.Max(1, _surface.ActualHeight);
    private Vector Origin => new(_monitor.Bounds.X - _desktop.Bounds.X, _monitor.Bounds.Y - _desktop.Bounds.Y);

    public SelectionOverlay(CaptureCoordinator session, CapturedDesktop desktop, CaptureMonitor monitor)
    {
        _session = session; _desktop = desktop; _monitor = monitor;
        _cursor = session.PointerPosition;
        Title = "TYPouch 截图"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; Topmost = true; Background = Brushes.Black;
        Left = monitor.Bounds.X; Top = monitor.Bounds.Y; Width = monitor.Bounds.Width; Height = monitor.Bounds.Height;
        var root = new Grid();
        _surface = new SelectionSurface(this) { Focusable = true, Cursor = Cursors.Cross };
        root.Children.Add(_surface); root.Children.Add(_layer); Content = root;
        _mosaicOptions = ScreenshotToolbarVisuals.MosaicOptions(_mosaicSlider, stroke =>
        {
            if (!IsVisible || !_session.IsActive || _dragging) return;
            _session.MosaicStrokeMode = stroke; _session.SelectedObject = -1; _session.Tool = CaptureTool.Mosaic; _session.Refresh();
        });
        _toolbar = BuildToolbar(); _toolOptions = BuildToolOptions(); _layer.Children.Add(_toolbar); _layer.Children.Add(_toolOptions);
        SourceInitialized += (_, _) => CaptureBackend.PlaceWindow(this, monitor.Bounds);
        Loaded += (_, _) =>
        {
            _surface.Focus(); Refresh();
            // Observe changes only after initial physical placement has completed.
            if (_displaySource is null && PresentationSource.FromVisual(this) is HwndSource source)
            { _displaySource = source; source.AddHook(OnDisplayMessage); }
        };
        SizeChanged += (_, _) => Refresh();
        _surface.MouseLeftButtonDown += OnDown;
        _surface.MouseMove += OnMove;
        _surface.MouseLeftButtonUp += OnUp;
        _surface.MouseRightButtonUp += (_, e) =>
        {
            if (Selection.IsEmpty || _dragging) { _session.Cancel(); e.Handled = true; }
        };
        ContextMenu = BuildContextMenu();
        ContextMenuOpening += (_, e) => { if (!IsVisible || !_session.IsActive || Selection.IsEmpty || _dragging) e.Handled = true; };
        PreviewKeyDown += OnKey;
        Closed += (_, _) =>
        {
            ContextMenu.IsOpen = false;
            _displaySource?.RemoveHook(OnDisplayMessage); _displaySource = null;
            _session.Cancel();
        };
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        void Add(string label, Action action)
        { var item = new MenuItem { Header = label }; item.Click += (_, _) => { if (IsVisible && _session.IsActive) action(); }; menu.Items.Add(item); }
        foreach (var (tool, label) in new[] { (CaptureTool.Rectangle, "矩形"), (CaptureTool.Ellipse, "椭圆"),
            (CaptureTool.Arrow, "箭头"), (CaptureTool.Pen, "画笔"), (CaptureTool.Mosaic, "马赛克"),
            (CaptureTool.Text, "文字"), (CaptureTool.Marker, "序号") }) Add(label, () =>
            { CommitText(); _session.Tool = tool; _session.SelectedObject = -1; _session.Use(this); });
        Add("撤销", () => { CommitText(); _session.SelectedObject = -1; _session.Document?.Undo(); });
        menu.Items.Add(new Separator());
        Add("复制图片", () => _ = _session.CompleteAsync("copy"));
        Add("另存为…", () => _ = _session.CompleteAsync("save"));
        menu.Items.Add(new Separator());
        Add("重新选择截图区域", () => _session.Reselect(this));
        var toggle = new MenuItem { Name = "ToggleEditorToolbar", Header = "隐藏编辑工具栏" };
        toggle.Click += (_, _) =>
        {
            if (!IsVisible || !_session.IsActive || Selection.IsEmpty || _dragging) return;
            // Share visibility across overlays; hiding chrome never hides the captured image.
            _session.ToolbarHidden = !_session.ToolbarHidden; _session.Refresh();
        };
        menu.Items.Add(toggle); Add("退出截图", _session.Cancel);
        menu.Opened += (_, _) =>
        {
            if (!IsVisible || !_session.IsActive) { menu.IsOpen = false; return; }
            _session.Use(this);
            toggle.Header = _session.ToolbarHidden ? "显示编辑工具栏" : "隐藏编辑工具栏";
        };
        return menu;
    }

    private IntPtr OnDisplayMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if (message is 0x007e or 0x02e0) _session.DisplayChanged(this);
        return IntPtr.Zero;
    }

    internal bool IsDragging => _dragging;

    internal void DiscardSelectionState()
    {
        var text = _text; _text = null; _markerDraft = null; _editingText = -1;
        if (text is not null) _layer.Children.Remove(text);
        _points.Clear(); _original = Rect.Empty; _originalItem = null; _handle = -1; _moving = false;
        _hover = CaptureGeometry.WindowAt(_desktop.Windows, _cursor, _desktop.Bounds);
        _colorNotice = ""; _notice.Visibility = Visibility.Collapsed;
        _watermarkOptions.Reset();
        _tools[CaptureTool.Mosaic].ContextMenu.IsOpen = false;
    }
    private Border BuildToolbar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var entry in new[] {
            (CaptureTool.Rectangle, "ToolbarBtnRectangle", "矩形工具", "rectangle"),
            (CaptureTool.Ellipse, "ToolbarBtnCircle", "椭圆工具", "ellipse"),
            (CaptureTool.Arrow, "ToolbarBtnArrow", "箭头工具", "arrow"),
            (CaptureTool.Pen, "ToolbarBtnBrush", "画刷工具", "pen"),
            (CaptureTool.Mosaic, "ToolbarBtnFilter", "马赛克工具", "mosaic"),
            (CaptureTool.Text, "ToolbarBtnText", "文字工具", "text"),
            (CaptureTool.Marker, "ToolbarBtnMarker", "序号笔工具", "marker") })
        {
            var tool = entry.Item1;
            var button = ScreenshotToolbarVisuals.Button(entry.Item2, entry.Item3, entry.Item4, () =>
            {
                CommitText();
                _session.Tool = _session.Tool == tool ? CaptureTool.Select : tool;
                _session.SelectedObject = -1; _session.Refresh();
            });
            _tools.Add(tool, button); row.Children.Add(button);
            if (tool == CaptureTool.Mosaic)
                ScreenshotToolbarVisuals.AttachEffectsMenu(button, ChooseEffect, () => IsVisible && _session.IsActive && !_dragging);
        }
        row.Children.Add(ScreenshotToolbarVisuals.Separator());
        row.Children.Add(ScreenshotToolbarVisuals.Button("ToolbarBtnUndo", "撤销编辑 Ctrl+Z", "undo", () =>
        { CommitText(); _session.SelectedObject = -1; _session.Document?.Undo(); }));
        row.Children.Add(ScreenshotToolbarVisuals.Button("ToolbarBtnSave", "保存 Ctrl+S", "save", () => _ = _session.CompleteAsync("save")));
        row.Children.Add(ScreenshotToolbarVisuals.Button("ToolbarBtnLongCaputre", "长截图", "scroll", _session.StartScroll));
        row.Children.Add(ScreenshotToolbarVisuals.Button("ToolbarBtnTranslate", "截图翻译 · 严格离线", "translate", () => _ = _session.RecognizeAsync(true)));
        row.Children.Add(ScreenshotToolbarVisuals.Button("ToolbarBtnOcr", "识别文字 · 本地 OCR", "ocr", () => _ = _session.RecognizeAsync(false)));
        row.Children.Add(ScreenshotToolbarVisuals.Button("ToolbarBtnNail", "钉在桌面上", "pin", () => _ = _session.CompleteAsync("pin")));
        row.Children.Add(ScreenshotToolbarVisuals.Separator());
        row.Children.Add(ScreenshotToolbarVisuals.Button("ToolbarBtnExit", "退出截图 Esc", "exit", _session.Cancel));
        var finish = ScreenshotToolbarVisuals.Button("ToolbarBtnFinish", "完成截图 Enter", "finish", () => _ = _session.CompleteAsync("copy"), "完成");
        finish.Margin = new(0); row.Children.Add(finish);
        var border = ScreenshotToolbarVisuals.Frame(row);
        _notice.Text = ""; _notice.Visibility = Visibility.Collapsed; _notice.IsHitTestVisible = false;
        _layer.Children.Add(_notice);
        return border;
    }

    private Border BuildToolOptions()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var entry in new[] { (2d, "CameraPelletteLineWidthBtnSiglePt", 3d), (4d, "CameraPelletteLineWidthBtnTriplePt", 5d), (7d, "CameraPelletteLineWidthBtnSevenPt", 7d) })
        {
            var width = entry.Item1;
            var button = ScreenshotToolbarVisuals.Button(entry.Item2, $"线条粗细 {width}", "", () =>
            { _session.StrokeWidth = width; _session.ApplyStyle(); _session.Refresh(); });
            button.Width = 24; button.Height = 24; button.Margin = new(0, 0, 1, 0);
            button.Tag = width;
            button.Content = new System.Windows.Shapes.Ellipse { Width = entry.Item3, Height = entry.Item3, Fill = ScreenshotToolbarVisuals.Ink };
            _penOptions.Children.Add(button);
        }
        row.Children.Add(_penOptions);
        _fontOptions.Children.Add(new Image { Source = ScreenshotToolbarVisuals.Icon("text"), Width = 18, Height = 18 });
        foreach (var size in new[] { 12d, 14d, 16d, 18d, 20d, 24d, 28d, 32d, 36d, 48d, 64d }) _fontSize.Items.Add(size);
        _fontSize.ToolTip = "字号";
        _fontSize.SelectionChanged += (_, _) =>
        {
            if (_updatingOptions || _fontSize.SelectedItem is not double size) return;
            _session.StrokeWidth = size / 4; _session.ApplyStyle(); _session.Refresh();
        };
        _fontOptions.Children.Add(_fontSize); row.Children.Add(_fontOptions);
        _mosaicSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => { _mosaicDragging = true; _mosaicRevision = null; }));
        _mosaicSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { _mosaicDragging = false; _mosaicRevision = null; }));
        _mosaicSlider.ValueChanged += (_, e) =>
        {
            if (_updatingOptions || !IsVisible || !_session.IsActive) return;
            _session.MosaicBlockSize = (int)Math.Round(e.NewValue);
            if (_session.Document is { } document && _session.SelectedObject >= 0 && _session.SelectedObject < document.Items.Count
                && document.Items[_session.SelectedObject] is { Tool: CaptureTool.Mosaic } selected)
                _mosaicRevision = document.ReplaceStyle(_session.SelectedObject, selected with { MosaicBlockSize = _session.MosaicBlockSize }, _mosaicDragging ? _mosaicRevision : null);
            _session.Refresh();
        };
        row.Children.Add(_mosaicOptions);
        _watermarkOptions.DensityChanged += density =>
        {
            if (!IsVisible || !_session.IsActive || _dragging) return;
            if (_session.Document is { } document && _session.SelectedObject >= 0 && _session.SelectedObject < document.Items.Count
                && document.Items[_session.SelectedObject] is { Tool: CaptureTool.Watermark } selected)
                _watermarkOptions.Revision = document.ReplaceStyle(_session.SelectedObject, selected with { WatermarkDensity = density },
                    _watermarkOptions.Dragging ? _watermarkOptions.Revision : null);
            _session.Refresh();
        };
        _watermarkOptions.AngleChanged += angle => _watermarkOptions.Revision = UpdateWatermark(
            a => a with { WatermarkAngle = angle }, _watermarkOptions.Dragging ? _watermarkOptions.Revision : null);
        _watermarkOptions.TextChanged += text => _watermarkOptions.TextRevision = UpdateWatermark(
            a => a with { Text = text }, _watermarkOptions.Text.IsKeyboardFocusWithin ? _watermarkOptions.TextRevision : null);
        row.Children.Add(_watermarkOptions);
        _colorOptions.Children.Add(_currentColor);
        var palette = new Grid();
        for (var i = 0; i < 8; i++) palette.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i < 2; i++) palette.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // The reference palette is arranged in eight vertical color pairs.
        var colors = new[] { "000000", "FFFFFF", "808080", "C0C0C0", "800000", "FB3838", "F7883A", "FFFF00",
            "308430", "99CC00", "385AD3", "3894E4", "800080", "F31BF3", "009999", "16DCDC" };
        for (var i = 0; i < colors.Length; i++)
        {
            var color = (Color)ColorConverter.ConvertFromString("#" + colors[i]);
            var button = new Button { Width = 13, Height = 13, Margin = new(1), Background = new SolidColorBrush(color),
                BorderBrush = Brushes.Gray, BorderThickness = new(1), Tag = color, ToolTip = "#" + colors[i],
                Cursor = Cursors.Hand, Template = ScreenshotToolbarVisuals.Template() };
            button.Click += (_, _) => { _session.Color = color; _session.ApplyStyle(); _session.Refresh(); };
            Grid.SetColumn(button, i / 2); Grid.SetRow(button, i % 2); palette.Children.Add(button);
        }
        _colorOptions.Children.Add(palette); row.Children.Add(_colorOptions);
        var border = ScreenshotToolbarVisuals.Frame(row); border.Padding = new(6, 4, 6, 4);
        return border;
    }

    private void ChooseEffect(CaptureTool tool)
    {
        if (!IsVisible || !_session.IsActive || _dragging) return;
        CommitText(); _session.Tool = tool; _session.SelectedObject = -1;
        if (tool == CaptureTool.Watermark && _session.Document is { } document)
            _session.SelectedObject = document.Items.ToList().FindLastIndex(a => a.Tool == tool);
        _session.Use(this);
        if (tool == CaptureTool.Watermark)
        {
            if (_session.SelectedObject < 0) ApplyWatermark();
            _watermarkOptions.Text.Focus(); _watermarkOptions.Text.SelectAll();
        }
    }

    private long? UpdateWatermark(Func<Annotation, Annotation> update, long? revision)
    {
        if (!IsVisible || !_session.IsActive || _dragging || _session.Document is not { } document
            || _session.SelectedObject < 0 || _session.SelectedObject >= document.Items.Count
            || document.Items[_session.SelectedObject] is not { Tool: CaptureTool.Watermark } selected) return null;
        return document.ReplaceStyle(_session.SelectedObject, update(selected), revision);
    }

    private void ApplyWatermark()
    {
        if (!IsVisible || !_session.IsActive || _dragging || Selection.IsEmpty || _session.Document is not { } document) return;
        try
        {
            _session.SelectedObject = WatermarkOptions.ApplyTo(document, _session.SelectedObject,
                _watermarkOptions.Text.Text, (int)_watermarkOptions.Density.Value, _watermarkOptions.Angle.Value, Selection);
            _session.Tool = CaptureTool.Watermark; _session.Refresh();
        }
        catch (InvalidOperationException ex) { SetNotice(ex.Message); }
    }

    public void Refresh()
    {
        UpdateCursor();
        _surface.InvalidateVisual();
        var selection = Selection;
        var visible = !_session.ToolbarHidden && !_dragging && _session.ActiveOverlay == this && !selection.IsEmpty;
        _toolbar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var selected = _session.Document is { } document && _session.SelectedObject >= 0 && _session.SelectedObject < document.Items.Count
            ? document.Items[_session.SelectedObject] : null;
        // Selection editing uses the object's own tool and style, including after a text focus transfer.
        if (selected is not null) { _session.Color = selected.Color; _session.StrokeWidth = selected.Width; }
        var styleTool = selected?.Tool ?? _session.Tool;
        if (selected is { Tool: CaptureTool.Mosaic })
        { _session.MosaicBlockSize = Math.Clamp(selected.EffectiveMosaicBlockSize, 8, 64); _session.MosaicStrokeMode = selected.MosaicStroke; }
        var editable = styleTool != CaptureTool.Select;
        _toolOptions.Visibility = visible && editable ? Visibility.Visible : Visibility.Collapsed;
        _penOptions.Visibility = styleTool is CaptureTool.Text or CaptureTool.Marker or CaptureTool.Highlight or CaptureTool.Watermark ? Visibility.Collapsed : Visibility.Visible;
        _fontOptions.Visibility = styleTool is CaptureTool.Text or CaptureTool.Marker ? Visibility.Visible : Visibility.Collapsed;
        _colorOptions.Visibility = styleTool is CaptureTool.Mosaic or CaptureTool.Highlight ? Visibility.Collapsed : Visibility.Visible;
        _mosaicOptions.Visibility = styleTool == CaptureTool.Mosaic ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotToolbarVisuals.SyncMosaicMode(_mosaicOptions, _session.MosaicStrokeMode);
        if (styleTool == CaptureTool.Mosaic && !_session.MosaicStrokeMode) _penOptions.Visibility = Visibility.Collapsed;
        _watermarkOptions.Visibility = styleTool == CaptureTool.Watermark ? Visibility.Visible : Visibility.Collapsed;
        _watermarkOptions.Sync(selected);
        if (styleTool == CaptureTool.Highlight) _toolOptions.Visibility = Visibility.Collapsed;
        _currentColor.Background = new SolidColorBrush(_session.Color);
        _updatingOptions = true;
        try { _fontSize.SelectedItem = Math.Max(12, _session.StrokeWidth * 4); _mosaicSlider.Value = _session.MosaicBlockSize; }
        finally { _updatingOptions = false; }
        foreach (var pair in _tools) pair.Value.Background = pair.Key == _session.Tool || pair.Key == CaptureTool.Mosaic && ScreenshotToolbarVisuals.IsEffect(_session.Tool)
            ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        foreach (var button in _penOptions.Children.OfType<Button>())
            button.Background = button.Tag is double width && Math.Abs(width - _session.StrokeWidth) < .01 ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        if (!visible) { _notice.Visibility = Visibility.Collapsed; return; }

        var toolbarSize = FitBar(_toolbar);
        var optionSize = _toolOptions.Visibility == Visibility.Visible ? FitBar(_toolOptions) : new Size();
        var totalHeight = toolbarSize.Height + (optionSize.Height > 0 ? optionSize.Height + 3 : 0);
        var x = (selection.Right - Origin.X) / ScaleX - toolbarSize.Width;
        var y = (selection.Bottom - Origin.Y) / ScaleY + 8;
        if (y + totalHeight > ActualHeight - 6) y = (selection.Top - Origin.Y) / ScaleY - totalHeight - 8;
        y = Math.Clamp(y, 6, Math.Max(6, ActualHeight - totalHeight - 6));
        var left = Math.Clamp(x, 6, Math.Max(6, ActualWidth - toolbarSize.Width - 6));
        Canvas.SetLeft(_toolbar, left); Canvas.SetTop(_toolbar, y);
        Canvas.SetLeft(_toolOptions, Math.Clamp(left, 6, Math.Max(6, ActualWidth - optionSize.Width - 6)));
        Canvas.SetTop(_toolOptions, y + toolbarSize.Height + 3);
        Canvas.SetLeft(_notice, left); Canvas.SetTop(_notice, Math.Max(0, y - 30));
        _notice.MaxWidth = Math.Max(1, ActualWidth - 12);
    }

    private Size FitBar(Border bar)
    {
        // Preserve the authored single row while fitting small or highly scaled work areas.
        bar.LayoutTransform = Transform.Identity;
        bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var natural = bar.DesiredSize;
        var scale = Math.Min(1, Math.Max(1, ActualWidth - 12) / Math.Max(1, natural.Width));
        bar.LayoutTransform = new ScaleTransform(scale, scale);
        bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return bar.DesiredSize;
    }
    private Rect Selection => _session.Document?.Selection is { IsEmpty: false } s ? new(s.X, s.Y, s.Width, s.Height) : Rect.Empty;
    private Point ToPixel(MouseEventArgs e)
    {
        var p = e.GetPosition(_surface);
        return CaptureGeometry.BoundaryPoint(new(p.X * ScaleX + Origin.X, p.Y * ScaleY + Origin.Y), _desktop.Image.PixelWidth, _desktop.Image.PixelHeight);
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (_session.Document is not { } document) return;
        CommitText(); _session.Use(this); _surface.Focus();
        if (_session.Tool == CaptureTool.Watermark && !Selection.IsEmpty) { e.Handled = true; return; }
        _cursor = _start = ToPixel(e); _original = Selection; _originalItem = null;
        _session.ObservePointer(this, _cursor);
        _hover = CaptureGeometry.WindowAt(_desktop.Windows, _start, _desktop.Bounds);
        if (e.ClickCount == 2 && !_original.IsEmpty && _session.Tool == CaptureTool.Select)
        {
            var hit = document.HitTest(_start, 5 * ScaleX);
            if (hit >= 0 && document.Items[hit].Tool == CaptureTool.Marker) BeginMarkerText(hit);
            else _ = _session.CompleteAsync("copy");
            e.Handled = true; return;
        }
        if (_session.Tool == CaptureTool.Marker && !_original.IsEmpty && _original.Contains(_start))
        { PlaceMarker(_start); e.Handled = true; return; }
        if (_session.Tool == CaptureTool.Text && !_original.IsEmpty && _original.Contains(_start))
        {
            var textHit = document.HitTest(_start, 4 * ScaleX);
            if (textHit >= 0 && document.Items[textHit].Tool == CaptureTool.Text)
            {
                var item = document.Items[textHit];
                _session.Color = item.Color; _session.StrokeWidth = item.Width;
                BeginText(item.Points[0]); _editingText = textHit; _text!.Text = item.Text; _text.SelectAll();
            }
            else BeginText(_start);
            return;
        }
        _handle = HandleAt(_start); _moving = false;
        _session.SelectedObject = -1;
        if (_session.Tool == CaptureTool.Select && !_original.IsEmpty && _handle < 0)
        {
            var hit = document.HitTest(_start, 5 * ScaleX);
            if (hit >= 0 && _original.Contains(_start)) { _session.SelectedObject = hit; _originalItem = document.Items[hit]; }
            else _moving = _original.Contains(_start);
        }
        if (_original.IsEmpty || (!_original.Contains(_start) && _handle < 0))
        { _original = Rect.Empty; _session.Tool = CaptureTool.Select; }
        _points.Clear(); _points.Add(_start); _dragging = true; _surface.CaptureMouse(); Refresh(); e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e) => UpdateGesture(ToPixel(e));

    private void UpdateGesture(Point point)
    {
        if (point != _cursor) _colorNotice = "";
        _cursor = point;
        UpdateCursor();
        _session.ObservePointer(this, point);
        if (!_dragging)
        {
            if (Selection.IsEmpty)
            {
                _hover = CaptureGeometry.WindowAt(_desktop.Windows, _cursor, _desktop.Bounds);
            }
            _surface.InvalidateVisual(); return;
        }
        if (_session.Document is not { } document) return;
        if (_original.IsEmpty) document.SetSelection(CaptureGeometry.FromPoints(_start, _cursor));
        else if (_session.Tool == CaptureTool.Select)
        {
            if (_originalItem is not null) _session.Preview = _originalItem.Move(_cursor - _start);
            else if (_handle >= 0) document.SetSelection(ResizeSelection(_cursor));
            else if (_moving) document.SetSelection(CaptureGeometry.MoveInside(_original, _cursor - _start, new(0, 0, _desktop.Image.PixelWidth, _desktop.Image.PixelHeight)));
        }
        else
        {
            var constrained = new Point(Math.Clamp(_cursor.X, _original.Left, _original.Right), Math.Clamp(_cursor.Y, _original.Top, _original.Bottom));
            if (_session.Tool == CaptureTool.Pen || _session.Tool == CaptureTool.Mosaic && _session.MosaicStrokeMode)
            { if (_points.Count < 8192 && (constrained - _points[^1]).Length >= 1) _points.Add(constrained); }
            else { if (_points.Count == 1) _points.Add(constrained); else _points[1] = constrained; }
            _session.Preview = new(_session.Tool, _points.ToArray(), _session.Color, _session.StrokeWidth)
                { MosaicStroke = _session.Tool == CaptureTool.Mosaic && _session.MosaicStrokeMode, MosaicBlockSize = _session.Tool == CaptureTool.Mosaic ? _session.MosaicBlockSize : 0 };
        }
        _session.Refresh();
    }

    private void OnUp(object sender, MouseButtonEventArgs e) => FinishGesture(ToPixel(e));

    private void FinishGesture(Point point)
    {
        if (!_dragging || _session.Document is not { } document) return;
        // Mouse-up may carry a final position without an intervening move event.
        UpdateGesture(point);
        _hover = CaptureGeometry.WindowAt(_desktop.Windows, _cursor, _desktop.Bounds);
        _dragging = false; _surface.ReleaseMouseCapture();
        try
        {
            if (_original.IsEmpty && (_cursor - _start).Length < 4)
            { if (!_hover.IsEmpty) document.SetSelection(_hover); else SelectMonitor(); }
            else if (_session.Preview is { } preview)
            {
                if (_originalItem is not null) document.Replace(_session.SelectedObject, preview);
                else if (preview.Points.Length > 1 || preview is { Tool: CaptureTool.Mosaic, MosaicStroke: true }) document.Add(preview);
            }
        }
        catch (InvalidOperationException ex) { SetNotice(ex.Message); }
        finally { _session.Preview = null; _session.Refresh(); }
    }

    internal void PlaceMarker(Point point)
    {
        if (_session.Document is not { } document || !Selection.Contains(point)) return;
        try
        {
            CommitText();
            var hit = document.HitTest(point, 0);
            if (hit >= 0 && document.Items[hit].Tool == CaptureTool.Marker) { BeginMarkerText(hit); return; }
            // The document owns numbering so undo and redo restore the sequence.
            document.Add(new(CaptureTool.Marker, new[] { point }, _session.Color, _session.StrokeWidth,
                document.NextMarkerNumber.ToString(CultureInfo.InvariantCulture)));
            BeginMarkerText(document.Items.Count - 1);
        }
        catch (InvalidOperationException ex) { SetNotice(ex.Message); }
    }

    private void BeginText(Point point)
    {
        _editingText = -1;
        _textPoint = point;
        _text = new TextBox { MinWidth = 150, MaxWidth = Math.Max(150, ActualWidth - 20), MaxLength = 4096, AcceptsReturn = true,
            FontSize = Math.Max(12, _session.StrokeWidth * 4 / ScaleY), Foreground = new SolidColorBrush(_session.Color),
            Background = Brushes.White, BorderBrush = Brushes.Teal, Padding = new(4) };
        Canvas.SetLeft(_text, Math.Clamp((point.X - Origin.X) / ScaleX, 0, Math.Max(0, ActualWidth - 160)));
        Canvas.SetTop(_text, Math.Clamp((point.Y - Origin.Y) / ScaleY, 0, Math.Max(0, ActualHeight - 80)));
        var editor = _text;
        // A detached editor may lose focus after the next editor has been created.
        editor.LostKeyboardFocus += (_, _) => { if (ReferenceEquals(_text, editor)) CommitText(); };
        _layer.Children.Add(editor); editor.Focus();
    }

    private void BeginMarkerText(int index)
    {
        if (_session.Document is not { } document) return;
        _editingText = _session.SelectedObject = index;
        var item = document.Items[index]; _session.Color = item.Color; _session.StrokeWidth = item.Width;
        var monitorArea = new Rect(Origin.X, Origin.Y, _monitor.Bounds.Width, _monitor.Bounds.Height);
        var visibleArea = Rect.Intersect(Selection, monitorArea);
        _markerDraft = item.NoteArea.IsEmpty ? item with { NoteArea = visibleArea } : item;
        var editor = MarkerCallout.Editor(_markerDraft); _text = editor;
        void Arrange()
        {
            if (!ReferenceEquals(_text, editor) || _markerDraft is null) return;
            _markerDraft = _markerDraft with { Note = editor.Text };
            // Recheck each edit: a moved short note can grow beyond its owning HWND.
            if (!monitorArea.Contains(MarkerCallout.Measure(_markerDraft).Box))
            {
                var area = Rect.Intersect(_markerDraft.NoteArea, visibleArea);
                _markerDraft = _markerDraft with { NoteArea = area.IsEmpty || area.Width <= 0 || area.Height <= 0 ? visibleArea : area };
            }
            var box = MarkerCallout.Measure(_markerDraft).Box;
            editor.Width = box.Width; editor.Height = box.Height;
            // Layout stays in image pixels; only the outer placement converts to monitor coordinates.
            editor.LayoutTransform = new ScaleTransform(1 / ScaleX, 1 / ScaleY);
            Canvas.SetLeft(editor, (box.X - Origin.X) / ScaleX); Canvas.SetTop(editor, (box.Y - Origin.Y) / ScaleY);
            _surface.InvalidateVisual();
        }
        editor.TextChanged += (_, _) => Arrange();
        editor.LostKeyboardFocus += (_, _) => { if (ReferenceEquals(_text, editor)) CommitText(); };
        _layer.Children.Add(editor); Arrange(); editor.Focus(); editor.SelectAll(); _session.Refresh();
    }

    public void CommitText()
    {
        if (_text is null || _settingText) return;
        _settingText = true;
        try
        {
            var text = _text; _text = null; _layer.Children.Remove(text);
            if (_markerDraft is { } marker && _session.Document is { } markerDocument)
            {
                var index = _editingText; _markerDraft = null;
                if (markerDocument.Items[index].Note != text.Text ||
                    (!string.IsNullOrWhiteSpace(text.Text) && markerDocument.Items[index].NoteArea != marker.NoteArea))
                    markerDocument.Replace(index, marker with { Note = text.Text });
                _session.SelectedObject = index; _session.Refresh();
            }
            else if (!string.IsNullOrWhiteSpace(text.Text) && _session.Document is { } document)
            {
                var annotation = new Annotation(CaptureTool.Text, new[] { _textPoint }, _session.Color, _session.StrokeWidth, text.Text);
                var committed = _editingText >= 0 ? _editingText : document.Items.Count;
                if (_editingText >= 0) document.Replace(_editingText, annotation);
                else document.Add(annotation);
                _session.SelectedObject = committed; _session.Refresh();
            }
            _editingText = -1;
        }
        catch (InvalidOperationException ex) { SetNotice(ex.Message); }
        finally { _settingText = false; }
    }

    public void SetNotice(string notice) { _notice.Text = notice; _notice.Visibility = Visibility.Visible; }
    internal void RefreshPointer() => _surface.InvalidateVisual();
    internal void SetColorNotice(string notice) { _colorNotice = notice; _surface.InvalidateVisual(); }
    private bool TryCopyColor(ModifierKeys modifiers, bool isRepeat)
    {
        if (modifiers != ModifierKeys.None || _text is not null || _dragging || !Selection.IsEmpty || !IsVisible || !_session.IsActive) return false;
        return isRepeat || _session.CopyColor(this);
    }
    private void SelectMonitor() => _session.Document?.SetSelection(new(Origin.X, Origin.Y, _monitor.Bounds.Width, _monitor.Bounds.Height));

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_watermarkOptions.Text.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Enter) { _surface.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { _surface.Focus(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_text is not null) { var text = _text; _text = null; _markerDraft = null; _layer.Children.Remove(text); _surface.Focus(); _session.Refresh(); }
            else _session.Cancel(); e.Handled = true; return;
        }
        if (_text is not null)
        { if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { CommitText(); _surface.Focus(); e.Handled = true; } return; }
        if (e.Key == Key.C && TryCopyColor(Keyboard.Modifiers, e.IsRepeat)) { e.Handled = true; return; }
        if (e.Key == Key.Enter) { _ = _session.CompleteAsync("copy"); e.Handled = true; }
        else if (e.Key == Key.F)
        { if (CaptureBackend.CursorPosition() is { } point) _session.SelectMonitorAt(point); else SelectMonitor(); e.Handled = true; }
        else if (e.Key == Key.Delete) { _session.Document?.Delete(_session.SelectedObject); _session.SelectedObject = -1; e.Handled = true; }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Key == Key.Z) { _session.SelectedObject = -1; _session.Document?.Undo(); e.Handled = true; }
            if (e.Key == Key.Y) { _session.SelectedObject = -1; _session.Document?.Redo(); e.Handled = true; }
            if (e.Key == Key.S) { _ = _session.CompleteAsync("save"); e.Handled = true; }
            if (e.Key == Key.C) { _ = _session.CompleteAsync("copy"); e.Handled = true; }
        }
    }

    private Point[] Handles(Rect r) => r.IsEmpty ? Array.Empty<Point>() : new[] { r.TopLeft, new Point(r.X+r.Width/2,r.Top), r.TopRight,
        new Point(r.Right,r.Y+r.Height/2), r.BottomRight, new Point(r.X+r.Width/2,r.Bottom), r.BottomLeft, new Point(r.Left,r.Y+r.Height/2) };
    private int HandleAt(Point point)
    {
        if (_session.Tool != CaptureTool.Select) return -1;
        var handles = Handles(Selection);
        for (var i = 0; i < handles.Length; i++)
            if (Math.Abs(handles[i].X - point.X) <= 7 * ScaleX && Math.Abs(handles[i].Y - point.Y) <= 7 * ScaleY) return i;
        // Edge dragging and cursor feedback share the same physical-pixel hit test.
        var r = Selection;
        if (r.IsEmpty) return -1;
        if (point.X >= r.Left && point.X <= r.Right)
        { if (Math.Abs(point.Y - r.Top) <= 7 * ScaleY) return 1; if (Math.Abs(point.Y - r.Bottom) <= 7 * ScaleY) return 5; }
        if (point.Y >= r.Top && point.Y <= r.Bottom)
        { if (Math.Abs(point.X - r.Left) <= 7 * ScaleX) return 7; if (Math.Abs(point.X - r.Right) <= 7 * ScaleX) return 3; }
        return -1;
    }
    private void UpdateCursor()
    {
        int handle = _dragging ? (_original.IsEmpty ? -1 : _handle) : HandleAt(_cursor);
        _surface.Cursor = handle switch
        {
            0 or 4 => Cursors.SizeNWSE,
            2 or 6 => Cursors.SizeNESW,
            1 or 5 => Cursors.SizeNS,
            3 or 7 => Cursors.SizeWE,
            _ => _session.Tool == CaptureTool.Select && !Selection.IsEmpty &&
                (_dragging ? _moving || _originalItem is not null : Selection.Contains(_cursor)) ? Cursors.SizeAll : Cursors.Cross
        };
    }
    private Rect ResizeSelection(Point p)
    {
        var left = _original.Left; var top = _original.Top; var right = _original.Right; var bottom = _original.Bottom;
        if (_handle is 0 or 6 or 7) left = p.X;
        if (_handle is 0 or 1 or 2) top = p.Y;
        if (_handle is 2 or 3 or 4) right = p.X;
        if (_handle is 4 or 5 or 6) bottom = p.Y;
        return new(new Point(left, top), new Point(right, bottom));
    }

    private sealed class SelectionSurface(SelectionOverlay owner) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var session = owner._session;
            var image = owner._desktop.Image;
            dc.PushTransform(new ScaleTransform(1 / owner.ScaleX, 1 / owner.ScaleY));
            dc.PushTransform(new TranslateTransform(-owner.Origin.X, -owner.Origin.Y));
            var desktop = new Rect(0, 0, image.PixelWidth, image.PixelHeight);
            dc.DrawImage(image, desktop);
            var selection = owner.Selection;
            var shade = selection.IsEmpty ? new RectangleGeometry(desktop) : (Geometry)new CombinedGeometry(GeometryCombineMode.Exclude,
                new RectangleGeometry(desktop), new RectangleGeometry(selection));
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)), null, shade);
            if (!selection.IsEmpty && session.Document is { } document)
            {
                dc.PushClip(new RectangleGeometry(selection));
                var visibleItems = new List<Annotation>();
                for (var i = 0; i < document.Items.Count; i++)
                {
                    if (owner._markerDraft is { } draft && owner._editingText == i)
                        visibleItems.Add(draft with { Note = "" });
                    else if (!(owner._originalItem is not null && owner._dragging && session.SelectedObject == i)) visibleItems.Add(document.Items[i]);
                }
                if (session.Preview is { } preview) visibleItems.Add(preview);
                AnnotationRenderer.DrawAll(dc, visibleItems, image, selection);
                if (owner._markerDraft is { } pointer) MarkerCallout.DrawPointer(dc, MarkerCallout.Measure(pointer));
                dc.Pop();
                dc.DrawRectangle(null, new Pen(Brushes.Turquoise, 1.5 * owner.ScaleX), selection);
                foreach (var point in owner.Handles(selection)) dc.DrawRectangle(Brushes.White, new Pen(Brushes.Teal, owner.ScaleX),
                    new Rect(point.X - 3 * owner.ScaleX, point.Y - 3 * owner.ScaleY, 6 * owner.ScaleX, 6 * owner.ScaleY));
                if (session.SelectedObject >= 0 && session.SelectedObject < document.Items.Count)
                    dc.DrawRectangle(null, new Pen(Brushes.Gold, owner.ScaleX) { DashStyle = DashStyles.Dash }, document.Items[session.SelectedObject].Bounds);
                Label(dc, $"{document.Selection.Width} × {document.Selection.Height}", new(selection.Left + 5, Math.Max(owner.Origin.Y + 4, selection.Top - 28 * owner.ScaleY)), owner.ScaleY);
            }
            else
            {
                if (!owner._hover.IsEmpty) dc.DrawRectangle(null, new Pen(Brushes.Turquoise, 2 * owner.ScaleX), owner._hover);
                Label(dc, "框选区域 · 单击选窗口 · F 整屏 · Esc 取消", new(owner.Origin.X + 20, owner.Origin.Y + 20), owner.ScaleY);
            }
            if (session.PointerOverlay == owner && (selection.IsEmpty || owner._dragging && owner._original.IsEmpty)) Magnifier(dc, image);
            dc.Pop(); dc.Pop();
        }

        private void Magnifier(DrawingContext dc, BitmapSource image)
        {
            var pixel = new Point(Math.Clamp(Math.Floor(owner._cursor.X), 0, image.PixelWidth - 1),
                Math.Clamp(Math.Floor(owner._cursor.Y), 0, image.PixelHeight - 1));
            var crop = CaptureGeometry.Clip(new Rect(pixel.X - 10, pixel.Y - 10, 21, 21), image.PixelWidth, image.PixelHeight);
            if (crop.IsEmpty) return;
            var info = $"{(int)owner._cursor.X}, {(int)owner._cursor.Y}";
            if (CapturePixelColor.At(image, owner._cursor) is { } color)
                info += $"\nRGB:({color.R},{color.G},{color.B})\n{CapturePixelColor.Hex(color)}" + (owner._dragging ? "" : " · C 复制色号");
            if (!string.IsNullOrEmpty(owner._colorNotice)) info += "\n" + owner._colorNotice;
            var availableWidth = Math.Max(1, owner._monitor.Bounds.Width - 8 * owner.ScaleX);
            var availableHeight = Math.Max(1, owner._monitor.Bounds.Height - 8 * owner.ScaleY);
            var text = LabelText(info, owner.ScaleY);
            text.MaxTextWidth = Math.Max(1, availableWidth - 8);
            text.MaxTextHeight = Math.Max(1, Math.Min(80 * owner.ScaleY, availableHeight / 2));
            text.Trimming = TextTrimming.CharacterEllipsis;
            // Keep the zoom and measured color information together inside the owning monitor.
            var width = Math.Min(126 * owner.ScaleX, availableWidth);
            var height = Math.Min(126 * owner.ScaleY, Math.Max(1, availableHeight - text.Height - 8));
            var totalWidth = Math.Max(width, text.Width + 8);
            var totalHeight = height + text.Height + 8;
            var x = Math.Clamp(owner._cursor.X + 24 * owner.ScaleX, owner.Origin.X + 4 * owner.ScaleX,
                Math.Max(owner.Origin.X + 4 * owner.ScaleX, owner.Origin.X + owner._monitor.Bounds.Width - totalWidth - 4 * owner.ScaleX));
            var y = Math.Clamp(owner._cursor.Y + 24 * owner.ScaleY, owner.Origin.Y + 4 * owner.ScaleY,
                Math.Max(owner.Origin.Y + 4 * owner.ScaleY, owner.Origin.Y + owner._monitor.Bounds.Height - totalHeight - 4 * owner.ScaleY));
            var group = new DrawingGroup(); RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.NearestNeighbor);
            // Preserve the 21-pixel grid at desktop edges instead of stretching a clipped crop.
            var target = new Rect(x + (crop.X - pixel.X + 10) * width / 21,
                y + (crop.Y - pixel.Y + 10) * height / 21, crop.Width * width / 21, crop.Height * height / 21);
            group.Children.Add(new ImageDrawing(new CroppedBitmap(image, crop), target));
            dc.DrawRectangle(Brushes.Black, null, new(x, y, width, height)); dc.DrawDrawing(group);
            dc.DrawRectangle(null, new Pen(Brushes.White, 2 * owner.ScaleX), new(x, y, width, height));
            dc.DrawLine(new Pen(Brushes.Red, owner.ScaleX), new(x + width/2, y), new(x + width/2, y+height));
            dc.DrawLine(new Pen(Brushes.Red, owner.ScaleY), new(x, y + height/2), new(x+width, y+height/2));
            Label(dc, text, new(x+4,y+height+4));
        }

        private static FormattedText LabelText(string value, double scale) =>
            new(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 12 * scale, Brushes.White, 1);

        private static void Label(DrawingContext dc, string value, Point point, double scale) => Label(dc, LabelText(value, scale), point);

        private static void Label(DrawingContext dc, FormattedText text, Point point)
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(230, 30, 45, 50)), null, new(point.X-4,point.Y-2,text.Width+8,text.Height+4), 3, 3);
            dc.DrawText(text, point);
        }
    }
}
