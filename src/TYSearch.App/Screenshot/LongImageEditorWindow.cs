using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TYSearch.App.Screenshot;

internal enum ImageEditorPurpose { LongCapture, PinnedImage }

// The editor owns annotation state; its caller owns clipboard, saving and capture-session lifecycle.
internal sealed class LongImageEditorWindow : Window
{
    private readonly BitmapSource _source;
    private readonly string _finishAction;
    private readonly string _returnHint;
    private readonly ImageEditorPurpose _purpose;
    private readonly Action<BitmapSource>? _recognize;
    private readonly Func<BitmapSource, string, Window, Task<bool>> _output;
    private readonly ScrollViewer _viewport = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, CanContentScroll = false, Padding = new(12, 12, 12, 110) };
    private readonly Grid _imageLayer;
    private readonly EditorSurface _surface;
    private readonly Canvas _textLayer = new();
    private readonly Canvas _chrome = new();
    private readonly Border _toolbar;
    private bool _toolbarHidden;
    private readonly Border _toolOptions;
    private readonly Border _statusFrame;
    private readonly TextBlock _status = new() { Foreground = Brushes.DarkRed, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _penOptions = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _fontOptions = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _colorOptions = new() { Orientation = Orientation.Horizontal };
    private readonly Slider _mosaicSlider = new();
    private readonly StackPanel _mosaicOptions;
    private readonly WatermarkOptions _watermarkOptions = new();
    private int _mosaicBlockSize = 12;
    private bool _mosaicStrokeMode;
    private bool _mosaicDragging;
    private long? _mosaicRevision;
    private readonly Border _currentColor = new() { Width = 24, Height = 24, Margin = new(7, 0, 5, 0), BorderBrush = Brushes.Gray, BorderThickness = new(1) };
    private readonly ComboBox _fontSize = new() { Name = "EditorFontSize", Width = 48, Height = 22, Margin = new(4, 0, 3, 0) };
    private readonly ComboBox _zoomControl = new() { Name = "EditorZoom", Width = 64, Height = 22,
        IsEditable = true, IsReadOnly = true, ToolTip = "显示比例 · Ctrl+滚轮缩放 · Ctrl+0 原始大小", Margin = new(0, 0, 6, 0) };
    private readonly Dictionary<CaptureTool, Button> _tools = new();
    private readonly List<Point> _points = new();
    private CaptureTool _tool;
    private Color _color = Colors.OrangeRed;
    private double _width = 3;
    private double _zoom = 1;
    private int _selected = -1;
    private Point _start;
    private Annotation? _moving;
    private Annotation? _preview;
    private bool _dragging;
    private bool _cropping;
    private Rect _cropPreview = Rect.Empty;
    private Button? _cropButton;
    private bool _busy;
    private bool _closed;
    private bool _refreshing;
    private TextBox? _text;
    private Point _textPoint;
    private int _editingText = -1;
    private bool _committingText;
    private Annotation? _markerDraft;

    internal AnnotationDocument Document { get; }
    public event Action<string>? Notice;

    public LongImageEditorWindow(BitmapSource source, Func<BitmapSource, string, Window, Task<bool>> output)
        : this(source, output, ImageEditorPurpose.LongCapture) { }

    public LongImageEditorWindow(BitmapSource source, Func<BitmapSource, string, Window, Task<bool>> output,
        ImageEditorPurpose purpose)
        : this(source, output, purpose, null, null) { }

    public LongImageEditorWindow(BitmapSource source, Func<BitmapSource, string, Window, Task<bool>> output,
        ImageEditorPurpose purpose, Action<BitmapSource>? recognize, AnnotationDocument? document)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(output);
        if (source.PixelWidth < 1 || source.PixelHeight < 1 || (long)source.PixelWidth * source.PixelHeight > CaptureBackend.MaximumPixels)
            throw new ArgumentException("图片尺寸超过编辑上限。", nameof(source));
        _source = source.IsFrozen ? source : source.Clone(); _source.Freeze(); _output = output;
        _purpose = purpose; _recognize = recognize;
        _finishAction = purpose == ImageEditorPurpose.PinnedImage ? "apply" : "copy";
        _returnHint = purpose == ImageEditorPurpose.PinnedImage ? "取消编辑并返回贴图 Esc" : "返回长截图预览 Esc";
        if (document is not null && !document.MatchesCanvas(_source.PixelWidth, _source.PixelHeight))
            throw new ArgumentException("标注文档与图片尺寸不匹配。", nameof(document));
        Document = document?.Fork() ?? new(_source.PixelWidth, _source.PixelHeight);
        Document.SetSelection(new Rect(0, 0, _source.PixelWidth, _source.PixelHeight));
        Document.Changed += Refresh;
        Title = purpose == ImageEditorPurpose.PinnedImage ? "TYPouch 贴图编辑" : "TYPouch 长截图编辑";
        Width = Math.Min(1000, SystemParameters.WorkArea.Width);
        Height = Math.Min(780, SystemParameters.WorkArea.Height); MinWidth = 320; MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = new SolidColorBrush(Color.FromRgb(230, 230, 230));
        _surface = new EditorSurface(this) { Width = _source.PixelWidth, Height = _source.PixelHeight,
            Focusable = true, Cursor = Cursors.Cross };
        _imageLayer = new Grid { Width = _source.PixelWidth, Height = _source.PixelHeight,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        _imageLayer.Children.Add(_surface); _imageLayer.Children.Add(_textLayer); _viewport.Content = _imageLayer;
        var root = new Grid { Background = Background }; root.Children.Add(_viewport); root.Children.Add(_chrome); Content = root;
        _mosaicOptions = ScreenshotToolbarVisuals.MosaicOptions(_mosaicSlider, stroke =>
        {
            if (_busy || _closed || _dragging || !IsVisible) return;
            _mosaicStrokeMode = stroke; _selected = -1; _tool = CaptureTool.Mosaic; Refresh();
        });
        _toolbar = BuildToolbar(); _toolOptions = BuildOptions(); _statusFrame = ScreenshotToolbarVisuals.Frame(_status);
        _statusFrame.Visibility = Visibility.Collapsed; _statusFrame.IsHitTestVisible = false;
        _chrome.Children.Add(_toolbar); _chrome.Children.Add(_toolOptions); _chrome.Children.Add(_statusFrame);
        _surface.MouseLeftButtonDown += (_, e) => { BeginGesture(ToPixel(e), e.ClickCount); if (_dragging) _surface.CaptureMouse(); e.Handled = true; };
        _surface.MouseMove += (_, e) => { if (_dragging) UpdateGesture(ToPixel(e)); };
        _surface.MouseLeftButtonUp += (_, e) => { FinishGesture(ToPixel(e)); _surface.ReleaseMouseCapture(); e.Handled = true; };
        _surface.LostMouseCapture += (_, _) => { if (_dragging) { _dragging = false; _preview = null; _cropPreview = Rect.Empty; Refresh(); } };
        _viewport.ScrollChanged += (_, _) =>
        {
            if (_cropping && _dragging) UpdateGesture(Bound(Mouse.GetPosition(_surface)));
        };
        _viewport.PreviewMouseWheel += (_, e) =>
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            SetZoom(_zoom * (e.Delta > 0 ? 1.2 : 1 / 1.2)); e.Handled = true;
        };
        PreviewKeyDown += OnKey;
        ContextMenu = BuildContextMenu();
        ContextMenuOpening += (_, e) => { if (_busy || _closed || _dragging) e.Handled = true; };
        SizeChanged += (_, _) => PositionChrome();
        Loaded += (_, _) => { SetZoom(Math.Min(1, Math.Max(1, _viewport.ViewportWidth - 24) / _source.PixelWidth)); _surface.Focus(); Refresh(); };
        Closed += (_, _) => { _closed = true; _dragging = false; ContextMenu.IsOpen = false; Document.Changed -= Refresh; _preview = null; };
    }

    private Border BuildToolbar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var entry in new[] {
            (CaptureTool.Rectangle, "Rectangle", "矩形工具", "rectangle"), (CaptureTool.Ellipse, "Ellipse", "椭圆工具", "ellipse"),
            (CaptureTool.Arrow, "Arrow", "箭头工具", "arrow"), (CaptureTool.Pen, "Pen", "画刷工具", "pen"),
            (CaptureTool.Mosaic, "Mosaic", "马赛克工具", "mosaic"), (CaptureTool.Text, "Text", "文字工具", "text"),
            (CaptureTool.Marker, "Marker", "序号笔工具", "marker") })
        {
            var tool = entry.Item1;
            var button = ScreenshotToolbarVisuals.Button("Editor" + entry.Item2, entry.Item3, entry.Item4, () =>
            { CommitText(); _cropping = false; _tool = _tool == tool ? CaptureTool.Select : tool; _selected = -1; Refresh(); });
            row.Children.Add(button); _tools.Add(tool, button);
            if (tool == CaptureTool.Mosaic)
                ScreenshotToolbarVisuals.AttachEffectsMenu(button, ChooseTool, () => !_busy && !_closed && !_dragging && IsVisible);
        }
        row.Children.Add(ScreenshotToolbarVisuals.Separator());
        if (_purpose == ImageEditorPurpose.LongCapture)
        {
            _cropButton = ScreenshotToolbarVisuals.Button("EditorCrop", "裁剪长图：拖动保留区域，滚轮浏览", "crop", BeginCrop);
            row.Children.Add(_cropButton);
            row.Children.Add(ScreenshotToolbarVisuals.Button("EditorResetCrop", "还原整张长图", "reset-crop", ResetCrop));
        }
        row.Children.Add(ScreenshotToolbarVisuals.Button("EditorUndo", "撤销编辑 Ctrl+Z · 重做 Ctrl+Y", "undo", Undo));
        row.Children.Add(ScreenshotToolbarVisuals.Button("EditorSave", "保存 Ctrl+S", "save", () => _ = CompleteAsync("save")));
        if (_purpose == ImageEditorPurpose.PinnedImage)
            row.Children.Add(ScreenshotToolbarVisuals.Button("EditorOcr", "识别文字", "ocr", Recognize));
        row.Children.Add(ScreenshotToolbarVisuals.Separator());
        if (_purpose != ImageEditorPurpose.PinnedImage)
        {
            foreach (var scale in new[] { .25, .5, .75, 1d, 1.5, 2d }) _zoomControl.Items.Add(new ComboBoxItem { Content = scale.ToString("P0", CultureInfo.InvariantCulture), Tag = scale });
            _zoomControl.SelectionChanged += (_, _) => { if (!_refreshing && _zoomControl.SelectedItem is ComboBoxItem { Tag: double scale }) SetZoom(scale); };
            row.Children.Add(_zoomControl);
        }
        row.Children.Add(ScreenshotToolbarVisuals.Button("EditorExit", _returnHint, "exit", Close));
        var finish = ScreenshotToolbarVisuals.Button("EditorFinish", _finishAction == "apply" ? "完成编辑 Enter" : "完成并复制 Enter",
            "finish", () => _ = CompleteAsync(_finishAction), "完成");
        finish.Margin = new(0); row.Children.Add(finish);
        return ScreenshotToolbarVisuals.Frame(row);
    }

    internal void ChooseTool(CaptureTool tool)
    {
        if (_busy || _closed || _dragging) return;
        CommitText(); _cropping = false; _tool = tool; _selected = -1; Refresh();
        if (tool == CaptureTool.Watermark)
        {
            _selected = Document.Items.ToList().FindLastIndex(a => a.Tool == tool); Refresh();
            if (_selected < 0) ApplyWatermark();
            _watermarkOptions.Text.Focus(); _watermarkOptions.Text.SelectAll();
        }
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        void Add(string label, Action action)
        { var item = new MenuItem { Header = label }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        foreach (var (tool, label) in new[] { (CaptureTool.Rectangle, "矩形"), (CaptureTool.Ellipse, "椭圆"),
            (CaptureTool.Arrow, "箭头"), (CaptureTool.Pen, "画笔"), (CaptureTool.Mosaic, "马赛克"),
            (CaptureTool.Text, "文字"), (CaptureTool.Marker, "序号") }) Add(label, () => ChooseTool(tool));
        if (_purpose == ImageEditorPurpose.LongCapture)
        { Add("裁剪长图", BeginCrop); Add("还原整张长图", ResetCrop); }
        Add("撤销", Undo); menu.Items.Add(new Separator());
        Add("复制图片", () => _ = CompleteAsync("copy")); Add("另存为…", () => _ = CompleteAsync("save"));
        menu.Items.Add(new Separator());
        var toggle = new MenuItem { Name = "ToggleEditorToolbar", Header = "隐藏编辑工具栏" };
        toggle.Click += (_, _) =>
        {
            if (_busy || _closed || _dragging) return;
            // Keep annotation, zoom and output state independent from editor chrome.
            _toolbarHidden = !_toolbarHidden; Refresh();
        };
        menu.Opened += (_, _) => toggle.Header = _toolbarHidden ? "显示编辑工具栏" : "隐藏编辑工具栏";
        menu.Items.Add(toggle); Add("取消编辑", Close);
        return menu;
    }

    private void Recognize()
    {
        if (_busy || _closed) return;
        try
        {
            CommitText();
            // OCR sees only the current composed image, including all masking and pending text.
            var image = AnnotationRenderer.Flatten(_source, Document);
            if (_recognize is null) Status("当前编辑器未提供文字识别服务。"); else _recognize(image);
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { Status(ex.Message); }
    }

    private Border BuildOptions()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var width in new[] { 2d, 4d, 7d })
        {
            var value = width;
            var button = ScreenshotToolbarVisuals.Button("EditorWidth" + width, $"线条粗细 {width}", "", () => ApplyStyle(null, value));
            button.Width = 24; button.Height = 24; button.Margin = new(0, 0, 1, 0); button.Tag = width;
            button.Content = new System.Windows.Shapes.Ellipse { Width = width + 1, Height = width + 1, Fill = ScreenshotToolbarVisuals.Ink };
            _penOptions.Children.Add(button);
        }
        row.Children.Add(_penOptions);
        _fontOptions.Children.Add(new Image { Source = ScreenshotToolbarVisuals.Icon("text"), Width = 18, Height = 18 });
        foreach (var size in new[] { 12d, 14d, 16d, 18d, 20d, 24d, 28d, 32d, 36d, 48d, 64d }) _fontSize.Items.Add(size);
        _fontSize.ToolTip = "字号";
        _fontSize.SelectionChanged += (_, _) => { if (!_refreshing && _fontSize.SelectedItem is double size) ApplyStyle(null, size / 4); };
        _fontOptions.Children.Add(_fontSize); row.Children.Add(_fontOptions); _colorOptions.Children.Add(_currentColor);
        _mosaicSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => { _mosaicDragging = true; _mosaicRevision = null; }));
        _mosaicSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { _mosaicDragging = false; _mosaicRevision = null; }));
        _mosaicSlider.ValueChanged += (_, e) =>
        {
            if (_refreshing || _busy || _closed || !IsVisible) return;
            _mosaicBlockSize = (int)Math.Round(e.NewValue);
            if (Selected is { Tool: CaptureTool.Mosaic } selected)
                _mosaicRevision = Document.ReplaceStyle(_selected, selected with { MosaicBlockSize = _mosaicBlockSize }, _mosaicDragging ? _mosaicRevision : null);
            Refresh();
        };
        row.Children.Add(_mosaicOptions);
        _watermarkOptions.DensityChanged += density =>
        {
            if (_refreshing || _busy || _closed || _dragging || !IsVisible) return;
            if (Selected is { Tool: CaptureTool.Watermark } selected)
                _watermarkOptions.Revision = Document.ReplaceStyle(_selected, selected with { WatermarkDensity = density },
                    _watermarkOptions.Dragging ? _watermarkOptions.Revision : null);
            Refresh();
        };
        _watermarkOptions.AngleChanged += angle => _watermarkOptions.Revision = UpdateWatermark(
            a => a with { WatermarkAngle = angle }, _watermarkOptions.Dragging ? _watermarkOptions.Revision : null);
        _watermarkOptions.TextChanged += text => _watermarkOptions.TextRevision = UpdateWatermark(
            a => a with { Text = text }, _watermarkOptions.Text.IsKeyboardFocusWithin ? _watermarkOptions.TextRevision : null);
        row.Children.Add(_watermarkOptions);
        var palette = new Grid();
        for (var i = 0; i < 8; i++) palette.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i < 2; i++) palette.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var colors = new[] { "000000", "FFFFFF", "808080", "C0C0C0", "800000", "FB3838", "F7883A", "FFFF00",
            "308430", "99CC00", "385AD3", "3894E4", "800080", "F31BF3", "009999", "16DCDC" };
        for (var i = 0; i < colors.Length; i++)
        {
            var color = (Color)ColorConverter.ConvertFromString("#" + colors[i]);
            var button = new Button { Width = 13, Height = 13, Margin = new(1), Background = new SolidColorBrush(color),
                BorderBrush = Brushes.Gray, BorderThickness = new(1), Tag = color, ToolTip = "#" + colors[i],
                Cursor = Cursors.Hand, Template = ScreenshotToolbarVisuals.Template() };
            button.Click += (_, _) => ApplyStyle(color, null);
            Grid.SetColumn(button, i / 2); Grid.SetRow(button, i % 2); palette.Children.Add(button);
        }
        _colorOptions.Children.Add(palette); row.Children.Add(_colorOptions);
        var border = ScreenshotToolbarVisuals.Frame(row); border.Padding = new(6, 4, 6, 4); return border;
    }

    private Annotation? Selected => _selected >= 0 && _selected < Document.Items.Count ? Document.Items[_selected] : null;
    private long? UpdateWatermark(Func<Annotation, Annotation> update, long? revision)
    {
        if (_refreshing || _busy || _closed || _dragging || !IsVisible || Selected is not { Tool: CaptureTool.Watermark } selected) return null;
        return Document.ReplaceStyle(_selected, update(selected), revision);
    }
    private void ApplyWatermark()
    {
        if (_busy || _closed || _dragging || !IsVisible) return;
        try
        {
            _selected = WatermarkOptions.ApplyTo(Document, _selected, _watermarkOptions.Text.Text,
                (int)_watermarkOptions.Density.Value, _watermarkOptions.Angle.Value, new Rect(0, 0, _source.PixelWidth, _source.PixelHeight));
            _tool = CaptureTool.Watermark; Refresh();
        }
        catch (InvalidOperationException ex) { Status(ex.Message); }
    }
    private Point ToPixel(MouseEventArgs e) => Bound(e.GetPosition(_surface));
    private Point Bound(Point point) => new(Math.Clamp(point.X, 0, _source.PixelWidth), Math.Clamp(point.Y, 0, _source.PixelHeight));

    private void BeginCrop()
    {
        if (_busy || _closed || _dragging || _purpose != ImageEditorPurpose.LongCapture) return;
        CommitText(); _cropping = true; _tool = CaptureTool.Select; _selected = -1;
        _cropPreview = Rect.Empty; _surface.Focus(); Refresh();
        Status("拖动选择保留区域，可滚轮浏览长图；Esc取消本次裁剪，Ctrl+Z撤销。");
    }

    private void ResetCrop()
    {
        if (_busy || _closed || _dragging || _purpose != ImageEditorPurpose.LongCapture) return;
        CommitText(); _cropping = false; _cropPreview = Rect.Empty;
        Document.CropSelection(new Rect(0, 0, _source.PixelWidth, _source.PixelHeight)); Refresh();
    }

    private void BeginGesture(Point point, int clicks)
    {
        if (_busy || _closed) return;
        if (_cropping)
        {
            _surface.Focus(); _start = Bound(point); _cropPreview = Rect.Empty; _dragging = true; return;
        }
        if (_tool == CaptureTool.Watermark) return;
        CommitText(); _surface.Focus(); _start = Bound(point); _preview = null; _moving = null; _dragging = false;
        try
        {
            var hit = Document.HitTest(_start, 4 / _zoom);
            if (hit >= 0 && Document.Items[hit].Tool == CaptureTool.Marker
                && (_tool == CaptureTool.Marker || _tool == CaptureTool.Select && clicks == 2))
            { BeginMarkerText(hit); return; }
            if (_tool == CaptureTool.Text || (_tool == CaptureTool.Select && clicks == 2 && hit >= 0 && Document.Items[hit].Tool == CaptureTool.Text))
            {
                if (hit >= 0 && Document.Items[hit].Tool == CaptureTool.Text) BeginText(Document.Items[hit].Points[0], hit);
                else BeginText(_start, -1);
                return;
            }
            _selected = -1;
            if (_tool == CaptureTool.Select)
            {
                _selected = hit; _moving = Selected; _dragging = _moving is not null; Refresh(); return;
            }
            if (_tool == CaptureTool.Marker)
            {
                Document.Add(new(CaptureTool.Marker, new[] { _start }, _color, _width, Document.NextMarkerNumber.ToString(CultureInfo.InvariantCulture)));
                BeginMarkerText(Document.Items.Count - 1); return;
            }
            _points.Clear(); _points.Add(_start); _dragging = true; Refresh();
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { Status(ex.Message); }
    }

    private void UpdateGesture(Point point)
    {
        if (!_dragging || _busy || _closed) return;
        var current = Bound(point);
        if (_cropping) { _cropPreview = new Rect(_start, current); _surface.InvalidateVisual(); return; }
        if (_moving is not null)
        {
            var bounds = _moving.Bounds;
            if (_moving is { Tool: CaptureTool.Mosaic, MosaicStroke: true })
            {
                // Preserve edge-clipped brush coverage; constrain centers rather than painted caps.
                bounds = new Rect(_moving.Points[0], _moving.Points[0]);
                foreach (var pointOnStroke in _moving.Points) bounds.Union(pointOnStroke);
            }
            var delta = current - _start;
            var x = Math.Clamp(bounds.Left + delta.X, 0, Math.Max(0, _source.PixelWidth - bounds.Width));
            var y = Math.Clamp(bounds.Top + delta.Y, 0, Math.Max(0, _source.PixelHeight - bounds.Height));
            _preview = _moving.Move(new Vector(x - bounds.Left, y - bounds.Top));
        }
        else
        {
            if (_tool == CaptureTool.Pen || _tool == CaptureTool.Mosaic && _mosaicStrokeMode)
            { if (_points.Count < 8192 && (current - _points[^1]).Length >= 1) _points.Add(current); }
            else { if (_points.Count == 1) _points.Add(current); else _points[1] = current; }
            _preview = new(_tool, _points.ToArray(), _color, _width)
                { MosaicStroke = _tool == CaptureTool.Mosaic && _mosaicStrokeMode, MosaicBlockSize = _tool == CaptureTool.Mosaic ? _mosaicBlockSize : 0 };
        }
        _surface.InvalidateVisual();
    }

    private void FinishGesture(Point point)
    {
        if (!_dragging || _busy || _closed) return;
        UpdateGesture(point); _dragging = false;
        if (_cropping)
        {
            if (!_cropPreview.IsEmpty && _cropPreview.Width >= 1 && _cropPreview.Height >= 1)
            { Document.CropSelection(_cropPreview); _cropping = false; }
            _cropPreview = Rect.Empty; Refresh(); return;
        }
        try
        {
            if (_preview is not null)
            {
                if (_moving is not null) Document.Replace(_selected, _preview);
                else if (_preview.Points.Length > 1 || _preview is { Tool: CaptureTool.Mosaic, MosaicStroke: true }) { Document.Add(_preview); _selected = Document.Items.Count - 1; }
            }
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { Status(ex.Message); }
        finally { _preview = null; _moving = null; Refresh(); }
    }

    private void BeginText(Point point, int index)
    {
        point = new Point(Math.Clamp(point.X, 0, _source.PixelWidth - 1), Math.Clamp(point.Y, 0, _source.PixelHeight - 1));
        _editingText = index; _textPoint = point; _selected = index;
        if (Selected is { } selected) { _color = selected.Color; _width = selected.Width; }
        var availableWidth = _source.PixelWidth - point.X;
        var editor = new TextBox { MinWidth = Math.Min(120, availableWidth), MaxWidth = availableWidth,
            MaxLength = 4096, AcceptsReturn = true, Text = Selected?.Text ?? "", FontSize = Math.Max(12, _width * 4),
            Foreground = new SolidColorBrush(_color), Background = Brushes.White, BorderBrush = Brushes.DodgerBlue, Padding = new(2) };
        // Coordinates stay in image pixels; the common parent scales text and drawing together.
        Canvas.SetLeft(editor, point.X); Canvas.SetTop(editor, point.Y); _text = editor;
        editor.LostKeyboardFocus += (_, _) => { if (ReferenceEquals(_text, editor)) CommitText(); };
        _textLayer.Children.Add(editor); editor.Focus(); editor.SelectAll(); Refresh();
    }

    private void BeginMarkerText(int index)
    {
        _editingText = _selected = index;
        var item = Document.Items[index]; _color = item.Color; _width = item.Width;
        // Preserve translated note geometry when an existing marker is reopened.
        _markerDraft = item.NoteArea.IsEmpty ? item with { NoteArea = new Rect(0, 0, _source.PixelWidth, _source.PixelHeight) } : item;
        var editor = MarkerCallout.Editor(_markerDraft); _text = editor;
        void Arrange()
        {
            if (!ReferenceEquals(_text, editor) || _markerDraft is null) return;
            _markerDraft = _markerDraft with { Note = editor.Text };
            var box = MarkerCallout.Measure(_markerDraft).Box;
            editor.Width = box.Width; editor.Height = box.Height;
            Canvas.SetLeft(editor, box.X); Canvas.SetTop(editor, box.Y); _surface.InvalidateVisual();
        }
        editor.TextChanged += (_, _) => Arrange();
        editor.LostKeyboardFocus += (_, _) => { if (ReferenceEquals(_text, editor)) CommitText(); };
        _textLayer.Children.Add(editor); Arrange(); editor.Focus(); editor.SelectAll(); Refresh();
    }

    private void CommitText()
    {
        if (_text is null || _committingText) return;
        _committingText = true;
        try
        {
            var editor = _text; _text = null; _textLayer.Children.Remove(editor);
            if (_markerDraft is { } marker)
            {
                var index = _editingText; _markerDraft = null;
                // Keep numbering and annotation identity; note edits are one undoable replacement.
                if (Document.Items[index].Note != editor.Text)
                    Document.Replace(index, marker with { Note = editor.Text });
                _selected = index;
            }
            else if (!string.IsNullOrWhiteSpace(editor.Text))
            {
                var item = new Annotation(CaptureTool.Text, new[] { _textPoint }, _color, _width, editor.Text);
                var index = _editingText >= 0 ? _editingText : Document.Items.Count;
                if (_editingText >= 0) Document.Replace(index, item); else Document.Add(item);
                _selected = index;
            }
            _editingText = -1; Refresh();
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { Status(ex.Message); }
        finally { _committingText = false; }
    }

    private void ApplyStyle(Color? color, double? width)
    {
        if (_busy || _closed) return;
        CommitText(); if (color is { } nextColor) _color = nextColor; if (width is { } nextWidth) _width = nextWidth;
        try { if (Selected is { } selected) Document.Replace(_selected, selected with { Color = _color, Width = _width }); }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { Status(ex.Message); }
        Refresh();
    }

    private void DeleteSelected() { if (_busy) return; CommitText(); var index = _selected; _selected = -1; Document.Delete(index); Refresh(); }
    private void Undo() { if (_busy) return; CommitText(); _selected = -1; Document.Undo(); Refresh(); }
    private void Redo() { if (_busy) return; CommitText(); _selected = -1; Document.Redo(); Refresh(); }

    private void SetZoom(double zoom)
    {
        if (_busy || _closed) return;
        CommitText();
        var center = new Point((_viewport.HorizontalOffset + _viewport.ViewportWidth / 2) / _zoom,
            (_viewport.VerticalOffset + _viewport.ViewportHeight / 2) / _zoom);
        _zoom = Math.Clamp(zoom, .1, 4); _imageLayer.LayoutTransform = new ScaleTransform(_zoom, _zoom);
        _viewport.UpdateLayout(); _viewport.ScrollToHorizontalOffset(Math.Max(0, center.X * _zoom - _viewport.ViewportWidth / 2));
        _viewport.ScrollToVerticalOffset(Math.Max(0, center.Y * _zoom - _viewport.ViewportHeight / 2)); Refresh();
    }

    private void Refresh()
    {
        if (_closed) return;
        _surface?.InvalidateVisual();
        if (_toolOptions is null) return;
        var selected = Selected;
        if (selected is not null) { _color = selected.Color; _width = selected.Width; }
        var tool = selected?.Tool ?? _tool;
        if (selected is { Tool: CaptureTool.Mosaic })
        { _mosaicBlockSize = Math.Clamp(selected.EffectiveMosaicBlockSize, 8, 64); _mosaicStrokeMode = selected.MosaicStroke; }
        _toolbar.Visibility = _toolbarHidden ? Visibility.Collapsed : Visibility.Visible;
        _toolOptions.Visibility = _toolbarHidden || tool == CaptureTool.Select ? Visibility.Collapsed : Visibility.Visible;
        _penOptions.Visibility = tool is CaptureTool.Text or CaptureTool.Marker or CaptureTool.Highlight or CaptureTool.Watermark ? Visibility.Collapsed : Visibility.Visible;
        _fontOptions.Visibility = tool is CaptureTool.Text or CaptureTool.Marker ? Visibility.Visible : Visibility.Collapsed;
        _colorOptions.Visibility = tool is CaptureTool.Mosaic or CaptureTool.Highlight ? Visibility.Collapsed : Visibility.Visible;
        _mosaicOptions.Visibility = tool == CaptureTool.Mosaic ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotToolbarVisuals.SyncMosaicMode(_mosaicOptions, _mosaicStrokeMode);
        if (tool == CaptureTool.Mosaic && !_mosaicStrokeMode) _penOptions.Visibility = Visibility.Collapsed;
        _watermarkOptions.Visibility = tool == CaptureTool.Watermark ? Visibility.Visible : Visibility.Collapsed;
        _watermarkOptions.Sync(selected);
        if (tool == CaptureTool.Highlight) _toolOptions.Visibility = Visibility.Collapsed;
        if (_cropping) _toolOptions.Visibility = Visibility.Collapsed;
        if (_cropButton is not null) _cropButton.Background = _cropping ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        _currentColor.Background = new SolidColorBrush(_color);
        _refreshing = true;
        try
        {
            _fontSize.SelectedItem = Math.Max(12, _width * 4);
            _mosaicSlider.Value = _mosaicBlockSize;
            _zoomControl.SelectedItem = _zoomControl.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Math.Abs((double)i.Tag - _zoom) < .001);
            _zoomControl.Text = _zoom.ToString("P0", CultureInfo.InvariantCulture);
        }
        finally { _refreshing = false; }
        foreach (var pair in _tools) pair.Value.Background = pair.Key == _tool || pair.Key == CaptureTool.Mosaic && ScreenshotToolbarVisuals.IsEffect(_tool)
            ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        foreach (var button in _penOptions.Children.OfType<Button>()) button.Background = button.Tag is double width && width == _width ? ScreenshotToolbarVisuals.Active : Brushes.Transparent;
        PositionChrome();
    }

    private void PositionChrome()
    {
        if (_toolbar is null || _toolOptions is null || _chrome.ActualWidth < 1) return;
        Size Fit(Border bar)
        {
            bar.LayoutTransform = Transform.Identity; bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var scale = Math.Min(1, Math.Max(1, _chrome.ActualWidth - 20) / Math.Max(1, bar.DesiredSize.Width));
            bar.LayoutTransform = new ScaleTransform(scale, scale); bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); return bar.DesiredSize;
        }
        var main = Fit(_toolbar); var properties = _toolOptions.IsVisible ? Fit(_toolOptions) : new Size();
        var height = main.Height + (properties.Height > 0 ? properties.Height + 3 : 0);
        var x = Math.Max(6, _chrome.ActualWidth - main.Width - 12); var y = Math.Max(6, _chrome.ActualHeight - height - 12);
        Canvas.SetLeft(_toolbar, x); Canvas.SetTop(_toolbar, y);
        Canvas.SetLeft(_toolOptions, Math.Min(x, Math.Max(6, _chrome.ActualWidth - properties.Width - 12))); Canvas.SetTop(_toolOptions, y + main.Height + 3);
        if (_statusFrame is not null) { _statusFrame.MaxWidth = Math.Max(1, _chrome.ActualWidth - 24); Canvas.SetLeft(_statusFrame, 12); Canvas.SetTop(_statusFrame, 12); }
    }

    public void Status(string message) { _status.Text = message; _statusFrame.Visibility = Visibility.Visible; PositionChrome(); Notice?.Invoke(message); }

    private async Task CompleteAsync(string action)
    {
        if (_busy || _closed || _dragging) return;
        _busy = true;
        try
        {
            CommitText(); var image = AnnotationRenderer.Flatten(_source, Document);
            _toolbar.IsEnabled = false; _toolOptions.IsEnabled = false; _viewport.IsEnabled = false;
            if (await _output(image, action, this) && !_closed) Close();
        }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { if (!_closed) Status(ex.Message); }
        finally { _busy = false; if (!_closed) { _toolbar.IsEnabled = true; _toolOptions.IsEnabled = true; _viewport.IsEnabled = true; } }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_busy) { e.Handled = true; return; }
        if (_cropping && _dragging && e.Key != Key.Escape) { e.Handled = true; return; }
        if (_watermarkOptions.Text.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Enter) { _surface.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { _surface.Focus(); e.Handled = true; }
            return;
        }
        if (_text is not null)
        {
            if (e.Key == Key.Escape) { var text = _text; _text = null; _markerDraft = null; _textLayer.Children.Remove(text); _editingText = -1; _surface.Focus(); Refresh(); e.Handled = true; }
            else if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { CommitText(); _surface.Focus(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.Escape && _cropping)
        {
            _cropping = false; _dragging = false; _cropPreview = Rect.Empty; _surface.ReleaseMouseCapture(); Refresh(); e.Handled = true;
        }
        else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.Delete) { DeleteSelected(); e.Handled = true; }
        else if (e.Key == Key.Enter) { _ = CompleteAsync(_finishAction); e.Handled = true; }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Key == Key.C) { _ = CompleteAsync("copy"); e.Handled = true; }
            else if (e.Key == Key.Z) { Undo(); e.Handled = true; }
            else if (e.Key == Key.Y) { Redo(); e.Handled = true; }
            else if (e.Key == Key.S) { _ = CompleteAsync("save"); e.Handled = true; }
            else if (e.Key is Key.D0 or Key.NumPad0) { SetZoom(1); e.Handled = true; }
        }
    }

    private sealed class EditorSurface(LongImageEditorWindow owner) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc); dc.PushClip(new RectangleGeometry(new Rect(0, 0, owner._source.PixelWidth, owner._source.PixelHeight)));
            dc.DrawImage(owner._source, new Rect(0, 0, owner._source.PixelWidth, owner._source.PixelHeight));
            var visibleItems = new List<Annotation>();
            for (var i = 0; i < owner.Document.Items.Count; i++)
            {
                if (owner._markerDraft is { } draft && owner._editingText == i)
                    visibleItems.Add(draft with { Note = "" });
                else if (!(owner._dragging && owner._moving is not null && owner._selected == i)) visibleItems.Add(owner.Document.Items[i]);
            }
            if (owner._preview is not null) visibleItems.Add(owner._preview);
            AnnotationRenderer.DrawAll(dc, visibleItems, owner._source, new Rect(0, 0, owner._source.PixelWidth, owner._source.PixelHeight));
            if (owner._markerDraft is { } pointer) MarkerCallout.DrawPointer(dc, MarkerCallout.Measure(pointer));
            if (owner.Selected is { } selected)
                dc.DrawRectangle(null, new Pen(Brushes.DodgerBlue, 1 / owner._zoom) { DashStyle = DashStyles.Dash }, selected.Bounds);
            if (owner._purpose == ImageEditorPurpose.LongCapture)
            {
                var canvas = new Rect(0, 0, owner._source.PixelWidth, owner._source.PixelHeight);
                var selection = owner.Document.Selection;
                var crop = owner._cropPreview.IsEmpty ? new Rect(selection.X, selection.Y, selection.Width, selection.Height) : owner._cropPreview;
                if (crop != canvas)
                {
                    // Preview chrome never becomes part of flattened copy/save pixels.
                    dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(125, 0, 0, 0)), null,
                        new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(canvas), new RectangleGeometry(crop)));
                    dc.DrawRectangle(null, new Pen(Brushes.DodgerBlue, 1 / owner._zoom), crop);
                }
            }
            dc.Pop();
        }
    }
}
