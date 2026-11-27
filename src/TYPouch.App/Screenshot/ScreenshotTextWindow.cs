using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TYPouch.App.Screenshot;

// OCR and translation are local services; copy is an explicit, injectable output action.
internal sealed class ScreenshotTextWindow : Window
{
    private readonly BitmapSource _image;
    private readonly Func<BitmapSource, CancellationToken, Task<OfflineOcrResult>> _recognize;
    private readonly Func<string, CancellationToken, Task<string>>? _translate;
    private readonly Func<string, Task> _copy;
    private readonly bool _translateImmediately;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TextBox _sourceText = TextArea("OcrSourceText", false);
    private readonly TextBox _translatedText = TextArea("OcrTranslatedText", true);
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly TextBlock _engineLabel = new() { Name = "OcrEngineLabel", Foreground = Brushes.DimGray, Margin = new(0, 6, 0, 0) };
    private readonly Button _retry;
    private readonly Button? _ocrSettings;
    private readonly Button _translation;
    private readonly Button _copySource;
    private readonly Button _copyTranslation;
    private bool _busy;
    private bool _closed;

    public ScreenshotTextWindow(BitmapSource image,
        Func<BitmapSource, CancellationToken, Task<OfflineOcrResult>> recognize,
        Func<string, CancellationToken, Task<string>>? translate, bool translateImmediately,
        Func<string, Task>? copy = null, Action? openSettings = null, Action? openOcrSettings = null)
    {
        _image = image; _recognize = recognize; _translate = translate;
        _translateImmediately = translateImmediately; _copy = copy ?? CopyTextAsync;
        Title = translateImmediately ? "TYPouch 截图翻译" : "TYPouch 识别文字";
        Width = Math.Min(920, SystemParameters.WorkArea.Width); Height = Math.Min(650, SystemParameters.WorkArea.Height);
        MinWidth = 380; MinHeight = 300; Background = Brushes.White;
        var root = new Grid { Margin = new(14) }; Content = root;
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new());
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var buttons = new WrapPanel { Margin = new(0, 0, 0, 10) }; root.Children.Add(buttons);
        _retry = Add(buttons, "OcrRetry", "重新识别", () => _ = RecognizeAsync());
        _copySource = Add(buttons, "OcrCopySource", "复制文字", () => _ = CopyAsync());
        _translation = Add(buttons, "OcrTranslate", "离线翻译", () => _ = TranslateAsync());
        _copyTranslation = Add(buttons, "OcrCopyTranslation", "复制译文", () => _ = CopyAsync(true));
        if (openSettings is not null) Add(buttons, "OcrTranslationSettings", "翻译引擎设置", openSettings);
        if (openOcrSettings is not null)
        {
            _ocrSettings = Add(buttons, "OcrPackSettings", "导入 OCR ZIP…", openOcrSettings);
            _ocrSettings.Visibility = Visibility.Collapsed;
        }
        var body = new Grid(); body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1.3, GridUnitType.Star) });
        Grid.SetRow(body, 1); root.Children.Add(body);
        var preview = new ScrollViewer { Content = new Image { Source = image, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Top },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(0, 0, 12, 0) };
        body.Children.Add(preview);
        var text = new Grid(); text.RowDefinitions.Add(new() { Height = GridLength.Auto }); text.RowDefinitions.Add(new());
        text.RowDefinitions.Add(new() { Height = GridLength.Auto }); text.RowDefinitions.Add(new());
        Grid.SetColumn(text, 1); body.Children.Add(text);
        text.Children.Add(new TextBlock { Text = "识别文字（可选择、复制及修正）", Margin = new(0, 0, 0, 6) });
        Grid.SetRow(_sourceText, 1); text.Children.Add(_sourceText);
        var label = new TextBlock { Text = "译文 · 严格离线", Margin = new(0, 10, 0, 6) };
        Grid.SetRow(label, 2); text.Children.Add(label); Grid.SetRow(_translatedText, 3); text.Children.Add(_translatedText);
        var footer = new StackPanel(); footer.Children.Add(_status); footer.Children.Add(_engineLabel);
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        _sourceText.TextChanged += (_, _) => UpdateButtons(); _translatedText.TextChanged += (_, _) => UpdateButtons();
        Loaded += (_, _) => _ = RecognizeAsync();
        Closed += (_, _) => { _closed = true; _lifetime.Cancel(); };
        UpdateButtons();
    }

    private static TextBox TextArea(string name, bool readOnly) => new() { Name = name, IsReadOnly = readOnly,
        TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, AcceptsTab = true,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(8), FontSize = 15 };

    private static Button Add(Panel parent, string name, string text, Action action)
    {
        var button = new Button { Name = name, Content = text, Margin = new(0, 0, 8, 0), Padding = new(10, 6, 10, 6) };
        button.Click += (_, _) => action(); parent.Children.Add(button); return button;
    }

    internal async Task RecognizeAsync()
    {
        if (_busy || _closed) return;
        _busy = true; UpdateButtons(); _status.Text = "正在本机识别文字…";
        var translate = false;
        try
        {
            var result = await _recognize(_image, _lifetime.Token);
            if (_closed) return;
            if (_ocrSettings is not null) _ocrSettings.Visibility = result.NeedsOcrPack ? Visibility.Visible : Visibility.Collapsed;
            if (!result.Ok) { _status.Text = result.Error ?? "离线文字识别未能完成。"; return; }
            _engineLabel.Text = "识别引擎：" + result.Language;
            _sourceText.Text = result.Text; _translatedText.Clear();
            _status.Text = string.IsNullOrWhiteSpace(result.Text) ? "未识别到文字，请选择清晰的文字区域后重试。" : "识别完成，可选择、修正或复制文字。";
            translate = _translateImmediately && !string.IsNullOrWhiteSpace(result.Text);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { if (!_closed) _status.Text = ex.Message; }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
        if (translate && !_closed) await TranslateAsync();
    }

    internal async Task TranslateAsync()
    {
        if (_busy || _closed || string.IsNullOrWhiteSpace(_sourceText.Text)) return;
        if (_translate is null) { _status.Text = "使用翻译功能必须先下载并安装翻译引擎，请打开翻译引擎设置。"; return; }
        _busy = true; UpdateButtons(); _status.Text = "正在本机翻译…";
        try
        {
            var text = await _translate(_sourceText.Text, _lifetime.Token);
            if (!_closed) { _translatedText.Text = text; _status.Text = "离线翻译完成。"; }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { if (!_closed) _status.Text = ex.Message; }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
    }

    internal async Task CopyAsync(bool translated = false)
    {
        if (_busy || _closed) return;
        var source = translated ? _translatedText : _sourceText;
        var text = source.SelectionLength == 0 ? source.Text : source.SelectedText;
        if (string.IsNullOrWhiteSpace(text)) return;
        _busy = true; UpdateButtons();
        try { await _copy(text); if (!_closed) _status.Text = "已复制。"; }
        catch (Exception ex) when (CaptureCoordinator.Expected(ex)) { if (!_closed) _status.Text = ex.Message; }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
    }

    private static Task CopyTextAsync(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException)
        { throw new InvalidOperationException("剪贴板正被占用，请稍后重试。"); }
        return Task.CompletedTask;
    }

    private void UpdateButtons()
    {
        _retry.IsEnabled = !_busy; _sourceText.IsReadOnly = _busy;
        _translation.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(_sourceText.Text);
        _copySource.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(_sourceText.Text);
        _copyTranslation.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(_translatedText.Text);
    }
}
