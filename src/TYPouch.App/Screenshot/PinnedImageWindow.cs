using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace TYPouch.App.Screenshot;

internal sealed class PinnedImageWindow : Window
{
    private BitmapSource _image;
    private readonly BitmapSource _baseImage;
    private AnnotationDocument _document;
    private readonly Image _view;
    private readonly Func<BitmapSource, string, Window, Task<bool>> _output;
    private readonly Border _frame;
    private LongImageEditorWindow? _editor;
    private ScreenshotTextWindow? _ocr;
    private readonly Func<BitmapSource, CancellationToken, Task<OfflineOcrResult>> _recognize;
    private readonly Func<string, CancellationToken, Task<string>>? _translate;
    private readonly Action? _openSettings, _openOcrSettings;
    private bool _closed;
    private bool _outputBusy;
    private double _zoom = 1;

    public PinnedImageWindow(BitmapSource image) : this(image, null) { }

    public PinnedImageWindow(BitmapSource image, Func<BitmapSource, string, Window, Task<bool>>? output)
        : this(image, output, null, null, null) { }

    public PinnedImageWindow(BitmapSource image, Func<BitmapSource, string, Window, Task<bool>>? output,
        Func<BitmapSource, CancellationToken, Task<OfflineOcrResult>>? recognize,
        Func<string, CancellationToken, Task<string>>? translate, Action? openSettings, Action? openOcrSettings = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        _image = image.IsFrozen ? image : image.Clone(); _image.Freeze();
        _baseImage = _image;
        _document = new(image.PixelWidth, image.PixelHeight);
        _document.SetSelection(new Rect(0, 0, image.PixelWidth, image.PixelHeight));
        _recognize = recognize ?? ((bitmap, token) => new OfflineOcrService().RecognizeAsync(bitmap, token));
        _translate = translate; _openSettings = openSettings; _openOcrSettings = openOcrSettings;
        _output = output ?? OutputAsync;
        Title = "TYPouch 贴图"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false; Topmost = true; MinWidth = 80; MinHeight = 60;
        Background = Brushes.White;
        MaxWidth = SystemParameters.WorkArea.Width; MaxHeight = SystemParameters.WorkArea.Height;
        _zoom = Math.Min(1, Math.Min((MaxWidth - 40) / image.PixelWidth, (MaxHeight - 40) / image.PixelHeight));
        _view = new Image { Source = _image, Stretch = Stretch.Uniform };
        _frame = new Border { Child = _view, BorderBrush = Brushes.Teal, BorderThickness = new(1) };
        Content = _frame;
        ZoomTo(_zoom);
        ToolTip = "拖动移动 · 滚轮缩放 · Ctrl+滚轮透明度 · 双击原始大小 · 右键编辑/保存 · Esc关闭";
        MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) ZoomTo(1); else DragMove(); };
        PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? .05 : -.05), .2, 1);
            else ZoomTo(_zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1));
            e.Handled = true;
        };
        PreviewKeyDown += (_, e) => { if (HandleKey(e.Key, Keyboard.Modifiers)) e.Handled = true; };
        var menu = new ContextMenu();
        foreach (var (tool, label) in new[] { (CaptureTool.Rectangle, "矩形"), (CaptureTool.Ellipse, "椭圆"),
            (CaptureTool.Arrow, "箭头"), (CaptureTool.Pen, "画笔"), (CaptureTool.Mosaic, "马赛克"),
            (CaptureTool.Text, "文字"), (CaptureTool.Marker, "序号") }) menu.Items.Add(Item(label, () => EditTool(tool)));
        menu.Items.Add(Item("撤销", Undo)); menu.Items.Add(new Separator());
        menu.Items.Add(Item("复制图片", async () => await CopyAsync()));
        var save = Item("另存为…", async () => await SendOutputAsync("save"));
        save.InputGestureText = "Ctrl+S"; menu.Items.Add(save);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("原始大小", () => ZoomTo(1)));
        var top = new MenuItem { Header = "保持置顶", IsCheckable = true, IsChecked = true };
        top.Click += (_, _) => Topmost = top.IsChecked; menu.Items.Add(top);
        menu.Items.Add(Item("恢复不透明", () => Opacity = 1));
        menu.Items.Add(new Separator()); menu.Items.Add(Item("关闭贴图", Close)); ContextMenu = menu;
        Closing += (_, _) => { _closed = true; _editor?.Close(); _ocr?.Close(); };
        Closed += (_, _) => { _editor = null; _ocr = null; _view.Source = null; };
    }

    private static MenuItem Item(string text, Action action)
    { var item = new MenuItem { Header = text }; item.Click += (_, _) => action(); return item; }

    internal bool HandleKey(Key key, ModifierKeys modifiers)
    {
        if (_closed || _editor is not null) return false;
        if (key == Key.Escape) { Close(); return true; }
        if (!modifiers.HasFlag(ModifierKeys.Control)) return false;
        // Consume shortcuts synchronously before their bounded output operation yields.
        switch (key)
        {
            case Key.C: _ = CopyAsync(); return true;
            case Key.S: _ = SendOutputAsync("save"); return true;
            case Key.Z: Undo(); return true;
            case Key.Y: Redo(); return true;
            default: return false;
        }
    }

    private void ZoomTo(double zoom)
    {
        _zoom = Math.Clamp(zoom, .1, 4);
        Width = Math.Clamp(_image.PixelWidth * _zoom + 2, MinWidth, MaxWidth);
        Height = Math.Clamp(_image.PixelHeight * _zoom + 2, MinHeight, MaxHeight);
    }

    private async Task CopyAsync()
        => await SendOutputAsync("copy");

    private async Task SendOutputAsync(string action)
    {
        if (_closed || _outputBusy) return;
        _outputBusy = true;
        try { await _output(_image, action, this); }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex))
        { if (!_closed) MessageBox.Show(this, ex.Message, "贴图输出", MessageBoxButton.OK, MessageBoxImage.Information); }
        finally { _outputBusy = false; }
    }

    private void EditTool(CaptureTool tool)
    {
        if (_closed || _outputBusy) return;
        if (_editor is not null) { _editor.ChooseTool(tool); _editor.Activate(); return; }
        var restore = IsVisible;
        var editor = new LongImageEditorWindow(_baseImage, AcceptEditAsync, ImageEditorPurpose.PinnedImage, Recognize, _document)
            { Owner = this, Topmost = Topmost };
        editor.ChooseTool(tool);
        _editor = editor;
        editor.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_editor, editor)) return;
            _editor = null;
            if (!_closed && restore) Show();
        };
        Hide();
        try { editor.Show(); }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex))
        {
            editor.Close();
            if (!_closed) MessageBox.Show(this, ex.Message, "编辑贴图", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async Task<bool> AcceptEditAsync(BitmapSource image, string action, Window owner)
    {
        if (_closed || !ReferenceEquals(owner, _editor)) return false;
        // Commit only accepted output; cancellation or a failed destination preserves the pin.
        if (action != "apply" && !await _output(image, action, owner)) return false;
        if (_closed || !ReferenceEquals(owner, _editor)) return false;
        _image = image.IsFrozen ? image : image.Clone(); _image.Freeze();
        _document = _editor.Document.Fork();
        _view.Source = _image;
        return true;
    }

    private void Undo() => RestoreHistory(false);
    private void Redo() => RestoreHistory(true);

    private void RestoreHistory(bool redo)
    {
        if (_closed || _outputBusy || _editor is not null || (redo ? !_document.CanRedo : !_document.CanUndo)) return;
        var next = _document.Fork();
        if (redo) next.Redo(); else next.Undo();
        var image = AnnotationRenderer.Flatten(_baseImage, next);
        _document = next; _image = image; _view.Source = image;
    }

    private void Recognize(BitmapSource image)
    {
        if (_closed) return;
        _ocr?.Close();
        var window = new ScreenshotTextWindow(image, _recognize, _translate, false, openSettings: _openSettings, openOcrSettings: _openOcrSettings)
            { Owner = this, Topmost = Topmost };
        _ocr = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_ocr, window)) _ocr = null; };
        try { window.Show(); }
        catch { window.Close(); throw; }
    }

    private static async Task<bool> OutputAsync(BitmapSource image, string action, Window owner)
    {
        if (action == "copy") { await CaptureOutputService.CopyAsync(image); return true; }
        if (action != "save") throw new ArgumentException("未知的贴图输出操作。", nameof(action));
        var dialog = new SaveFileDialog { Filter = CaptureOutputService.ImageFileFilter, DefaultExt = ".png", AddExtension = true,
            FileName = "TYPouch-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png" };
        if (dialog.ShowDialog(owner) != true) return false;
        CaptureOutputService.Save(image, dialog.FileName); return true;
    }
}
