using System.Diagnostics;

namespace TYPouch.Translate;

// Translation has a single local inference path; installation is a separate explicit action.
public sealed class TranslationService : IDisposable
{
    private readonly ITranslator _offline;
    public ModelManager Models { get; }
    public event Action<TranslationChannel, long, bool>? Completed;
    public event Action<TranslationResult>? Finished;
    public TranslationService(ModelManager? models = null, ITranslator? offline = null)
    {
        Models = models ?? new ModelManager();
        _offline = offline ?? new CTranslate2Translator(Models);
    }
    public Task<TranslationResult> TranslateAsync(string text, Language? targetOverride = null, CancellationToken cancellationToken = default)
    {
        var source = LanguageDetector.Detect(text);
        return TranslateRequestAsync(new TranslationRequest { Text = text, Source = source, Target = targetOverride ?? LanguageDetector.DefaultTarget(source) }, cancellationToken);
    }
    public Task WarmUpAsync(CancellationToken cancellationToken = default) => _offline.WarmUpAsync(cancellationToken);
    private async Task<TranslationResult> TranslateRequestAsync(TranslationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TranslationResult Failed(string error) => new() { Ok = false, Channel = TranslationChannel.None,
            Error = error, DetectedSource = request.Source, Target = request.Target };
        if (string.IsNullOrWhiteSpace(request.Text)) return Failed("请输入需要翻译的内容。");
        if (request.Text.Length > 12000) return Failed("文本过长，请分段翻译（每次最多 12000 字符）。");
        var clock = Stopwatch.StartNew();
        TranslationResult result;
        try
        {
            result = _offline.IsAvailable ? await _offline.TranslateAsync(request, cancellationToken).ConfigureAwait(false)
                : Failed("尚未安装离线翻译组件，请打开「设置 → 翻译」，选择对应语言方向并导入离线 ZIP，或下载模型。");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Access failures must still reach the normal bounded diagnostic observers.
            result = Failed("本地模型或运行库访问被拒绝，请检查文件权限或重新导入。")
                with { Channel = _offline.Channel, WorkerError = TranslationWorkerError.Access };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            result = Failed("本地翻译引擎暂时不可用，请在设置中检查模型。");
        }
        // An engine may ignore cancellation; never publish its late completion.
        cancellationToken.ThrowIfCancellationRequested();
        result = result with { ElapsedMs = clock.ElapsedMilliseconds };
        Finished?.Invoke(result);
        Completed?.Invoke(result.Channel, result.ElapsedMs, result.Ok);
        return result;
    }
    public Task<TranslationResult> ReverseAsync(TranslationResult previous, string originalText, CancellationToken cancellationToken = default)
        => TranslateRequestAsync(new TranslationRequest { Text = previous.Text ?? originalText, Source = previous.Target,
            Target = previous.DetectedSource == Language.Unknown ? LanguageDetector.DefaultTarget(previous.Target) : previous.DetectedSource }, cancellationToken);
    public TranslationResult Reverse(TranslationResult previous, string originalText) => ReverseAsync(previous, originalText).GetAwaiter().GetResult();
    public void Dispose() => (_offline as IDisposable)?.Dispose();
}
