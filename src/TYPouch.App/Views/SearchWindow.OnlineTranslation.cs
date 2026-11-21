using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using TYPouch.App.Config;
using TYPouch.App.Services;
using TYPouch.Translate;

namespace TYPouch.App.Views;

public partial class SearchWindow
{
    private IWebTranslator? _webTranslator;
    private readonly Dictionary<WebTranslationProvider, TranslationResult> _onlineResults = [];
    private readonly Dictionary<WebTranslationProvider, CancellationTokenSource> _onlineRequests = [];
    private long _onlineGeneration;

    internal void AttachWebTranslator(IWebTranslator translator) => _webTranslator = translator;

    private async void OnOnlineTranslation(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<WebTranslationProvider>(tag, out var provider)
            || string.IsNullOrWhiteSpace(_translateSource) || _onlineResults.ContainsKey(provider) || _onlineRequests.ContainsKey(provider)) return;
        string source = _translateSource;
        long generation = _onlineGeneration;
        var inputLanguage = LanguageDetector.Detect(source);
        var targetLanguage = LanguageDetector.DefaultTarget(inputLanguage);
        var panel = provider switch { WebTranslationProvider.Bing => BingTranslationPanel, WebTranslationProvider.Baidu => BaiduTranslationPanel, _ => GoogleTranslationPanel };
        var output = provider switch { WebTranslationProvider.Bing => BingTranslationText, WebTranslationProvider.Baidu => BaiduTranslationText, _ => GoogleTranslationText };
        var button = provider switch { WebTranslationProvider.Bing => BingTranslateButton, WebTranslationProvider.Baidu => BaiduTranslateButton, _ => GoogleTranslateButton };
        panel.Visibility = Visibility.Visible;
        output.Text = "翻译中…";
        button.IsEnabled = false;
        var cancellation = new CancellationTokenSource();
        _onlineRequests[provider] = cancellation;
        bool Current() => generation == _onlineGeneration && _translateSource == source && CurrentRoute().Route == TYPouch.Core.Routing.InputRoute.Translate;
        long started = Stopwatch.GetTimestamp();
        try
        {
            _webTranslator ??= new WebPageTranslator(Path.Combine(AppPaths.Current.DataDirectory, "web-translation"));
            var result = await _webTranslator.TranslateAsync(source, inputLanguage, targetLanguage, provider, cancellation.Token);
            if (!Current() || cancellation.IsCancellationRequested) return;
            bool ok = result.Ok && !string.IsNullOrWhiteSpace(result.Text);
            output.Text = ok ? result.Text : result.Error ?? "查询失败，请点击图标重试。";
            if (ok) _onlineResults[provider] = result;
            _diagnosticLog?.QueueWrite(ok ? AppLogEvent.OnlineTranslationCompleted : AppLogEvent.OnlineTranslationFailed,
                ok ? AppLogLevel.Debug : AppLogLevel.Warning, elapsed: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                detail: (int)provider);
        }
        catch (OperationCanceledException)
        { if (Current()) output.Text = "查询已取消，可点击图标重试。"; }
        catch (Exception error)
        {
            if (Current()) output.Text = "网页翻译暂不可用，请点击图标重试。";
            _diagnosticLog?.QueueWrite(AppLogEvent.OnlineTranslationFailed, AppLogLevel.Warning, error.HResult,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, (int)provider);
        }
        finally
        {
            if (_onlineRequests.GetValueOrDefault(provider) == cancellation) _onlineRequests.Remove(provider);
            if (generation == _onlineGeneration) button.IsEnabled = true;
            cancellation.Dispose();
        }
    }

    private void CancelOnlineRequests()
    { foreach (var request in _onlineRequests.Values.ToArray()) request.Cancel(); }

    private void ResetOnlineTranslations()
    {
        _onlineGeneration++;
        CancelOnlineRequests(); _onlineRequests.Clear(); _onlineResults.Clear();
        BingTranslationPanel.Visibility = BaiduTranslationPanel.Visibility = GoogleTranslationPanel.Visibility = Visibility.Collapsed;
        BingTranslationText.Text = BaiduTranslationText.Text = GoogleTranslationText.Text = "";
        BingTranslateButton.IsEnabled = BaiduTranslateButton.IsEnabled = GoogleTranslateButton.IsEnabled = true;
    }
}
