using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using TYPouch.Translate;

namespace TYPouch.App.Services;

// Read the official web page; no API keys, proxy endpoints, or clipboard access.
public sealed class WebPageTranslator : IWebTranslator, IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _profileDirectory;
    private HwndSource? _source;
    private CoreWebView2Controller? _controller;
    private CoreWebView2Environment? _environment;
    private bool _disposed;

    public WebPageTranslator(string profileDirectory) => _profileDirectory = profileDirectory;

    public async Task<TranslationResult> TranslateAsync(string text, Language source, Language target,
        WebTranslationProvider provider, CancellationToken cancellationToken)
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var channel = provider switch { WebTranslationProvider.Bing => TranslationChannel.BingWeb,
            WebTranslationProvider.Baidu => TranslationChannel.BaiduWeb, _ => TranslationChannel.GoogleWeb };
        string name = provider switch { WebTranslationProvider.Bing => "必应", WebTranslationProvider.Baidu => "百度", _ => "Google" };
        TranslationResult Failure(string message) => new() { Ok = false, Error = message, Channel = channel, DetectedSource = source, Target = target };
        if (string.IsNullOrWhiteSpace(text) || text.Length > 5000) return Failure("在线翻译每次支持 1–5000 字符，请分段查询。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        bool acquired = false;
        var clock = Stopwatch.StartNew();
        try
        {
            await _gate.WaitAsync(timeout.Token); acquired = true;
            var web = await EnsureBrowserAsync();
            timeout.Token.ThrowIfCancellationRequested();
            var navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string destination = BuildUrl(text, source, target, provider);
            ulong? navigationId = null;
            void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args)
            { if (args.Uri == destination && navigationId is null) navigationId = args.NavigationId; }
            void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            { if (navigationId == args.NavigationId) navigation.TrySetResult(args.IsSuccess); }
            web.NavigationStarting += Starting;
            web.NavigationCompleted += Completed;
            try
            {
                web.Navigate(destination);
                if (!await navigation.Task.WaitAsync(timeout.Token)) return Failure($"{name}网页连接失败，可点击图标重试。");
            }
            finally { web.NavigationStarting -= Starting; web.NavigationCompleted -= Completed; }
            string? previous = null;
            long changed = 0;
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                string json = await web.ExecuteScriptAsync(ExtractionScript(provider)).WaitAsync(timeout.Token);
                if (json.Length > 262144) return Failure($"{name}网页结果异常，请缩短文本后重试。");
                using var parsed = JsonDocument.Parse(json);
                if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = parsed.RootElement;
                    if (root.GetProperty("blocked").GetBoolean()) return Failure($"{name}网页需要验证或暂不可用，请稍后点击图标重试。");
                    string? input = root.GetProperty("source").GetString();
                    string? translated = root.GetProperty("text").GetString();
                    // Loading dots are not a translation, even when a slow page leaves them stable.
                    bool hasContent = !string.IsNullOrWhiteSpace(translated?.Replace(".", "").Replace("…", ""));
                    if (Normalize(input) == Normalize(text) && hasContent && translated!.Length <= 65536)
                    {
                        if (previous != translated) { previous = translated; changed = clock.ElapsedMilliseconds; }
                        else if (clock.ElapsedMilliseconds - changed >= 800)
                            return new() { Ok = true, Text = translated, Channel = channel, DetectedSource = source, Target = target, ElapsedMs = clock.ElapsedMilliseconds };
                    }
                    else { previous = null; changed = clock.ElapsedMilliseconds; }
                }
                await Task.Delay(200, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_disposed)
        { return Failure($"{name}网页翻译超时，请检查网络后点击图标重试。"); }
        catch (OperationCanceledException) { throw; }
        catch (WebView2RuntimeNotFoundException)
        { return Failure("未找到 Microsoft Edge WebView2 运行库，请安装后重试；本地译文仍可使用。"); }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or JsonException or UnauthorizedAccessException)
        { return Failure($"{name}网页翻译暂不可用，请点击图标重试。"); }
        finally
        {
            if (acquired)
            {
                // Retire the old document before another request can inspect a result.
                if (!_disposed) { try { _controller?.CoreWebView2.Stop(); _controller?.CoreWebView2.Navigate("about:blank"); } catch (Exception e) when (e is COMException or InvalidOperationException) { ResetBrowser(); } }
                _gate.Release();
            }
        }
    }

    internal static string BuildUrl(string text, Language source, Language target, WebTranslationProvider provider)
    {
        string from = source == Language.Chinese ? "zh" : "en", to = target == Language.English ? "en" : "zh";
        string encoded = Uri.EscapeDataString(text);
        if (provider == WebTranslationProvider.Bing)
            return $"https://www.bing.com/translator?from={(from == "zh" ? "zh-Hans" : from)}&to={(to == "zh" ? "zh-Hans" : to)}&text={encoded}";
        return provider == WebTranslationProvider.Baidu
            ? $"https://fanyi.baidu.com/mtpe-individual/transText?lang={from}2{to}&query={encoded}"
            : $"https://translate.google.com/?sl={from}&tl={(to == "zh" ? "zh-CN" : to)}&text={encoded}&op=translate";
    }

    internal static string ExtractionScript(WebTranslationProvider provider) => provider == WebTranslationProvider.Bing ? """
        (() => {
          if (!['www.bing.com','cn.bing.com','bing.com'].includes(location.hostname)) return {source:'',text:'',blocked:true};
          const input = document.querySelector('#tta_input_ta');
          const source = input?.value || input?.innerText || '';
          const output = document.querySelector('#tta_output_ta');
          const text = (output?.value || output?.innerText || '').trim();
          const blocked = !!document.querySelector('iframe[src*="captcha"], #b_captcha, #captcha');
          return {source,text,blocked};
        })()
        """ : provider == WebTranslationProvider.Google ? """
        (() => {
          if (location.hostname !== 'translate.google.com') return {source:'',text:'',blocked:true};
          const source = document.querySelector('textarea.er8xn')?.value || '';
          const text = [...document.querySelectorAll('.ryNqvb')].map(node => node.innerText).join('\n').trim();
          const blocked = !!document.querySelector('iframe[src*="recaptcha"], form[action*="sorry"]');
          return {source,text,blocked};
        })()
        """ : """
        (() => {
          if (location.hostname !== 'fanyi.baidu.com') return {source:'',text:'',blocked:true};
          const source = document.querySelector('[contenteditable="true"]')?.innerText || '';
          const text = document.querySelector('#machineResContent #trans-selection')?.innerText.trim() || '';
          const blocked = !!document.querySelector('iframe[src*="captcha"], #vcode-spin:not([style*="display: none"])');
          return {source,text,blocked};
        })()
        """;

    private async Task<CoreWebView2> EnsureBrowserAsync()
    {
        if (_controller is not null) return _controller.CoreWebView2;
        _source ??= new HwndSource(new HwndSourceParameters("TYPouchWebTranslation")
        { Width = 1280, Height = 900, WindowStyle = unchecked((int)0x80000000) });
        _environment ??= await CoreWebView2Environment.CreateAsync(null, _profileDirectory,
            new CoreWebView2EnvironmentOptions("--disk-cache-size=16777216"));
        if (_disposed) throw new OperationCanceledException(_stop.Token);
        var options = _environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        var controller = await _environment.CreateCoreWebView2ControllerAsync(_source.Handle, options);
        if (_disposed) { controller.Close(); throw new OperationCanceledException(_stop.Token); }
        _controller = controller;
        controller.Bounds = new System.Drawing.Rectangle(0, 0, 1280, 900);
        // The native parent is never shown or activated.
        controller.IsVisible = true;
        var web = controller.CoreWebView2;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.Settings.IsStatusBarEnabled = false;
        web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        web.NewWindowRequested += (_, args) => args.Handled = true;
        web.DownloadStarting += (_, args) => args.Cancel = true;
        web.ScriptDialogOpening += (_, _) => { };
        web.Settings.AreDefaultScriptDialogsEnabled = false;
        return web;
    }
    private static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    private void ResetBrowser() { _controller?.Close(); _controller = null; }
    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true; _stop.Cancel(); ResetBrowser(); _source?.Dispose(); _source = null;
    }
}
