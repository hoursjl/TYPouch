namespace TYPouch.Translate;

public enum TranslationChannel { OfflineModel, None, BaiduWeb, GoogleWeb, BingWeb }

public enum WebTranslationProvider { Baidu, Google, Bing }

public interface IWebTranslator
{
    Task<TranslationResult> TranslateAsync(string text, Language source, Language target,
        WebTranslationProvider provider, CancellationToken cancellationToken);
}

public enum Language { Unknown, English, Chinese }

public enum TranslationWorkerError { Unknown, Memory, Dependency, Access, Processing, Encoding, Request, File, NativeCrash, InstructionSet, Architecture, QueueTimeout, LoadTimeout, InferenceTimeout }

public sealed record TranslationRequest
{
    public required string Text { get; init; }
    public Language Source { get; init; } = Language.Unknown;
    public Language Target { get; init; } = Language.Unknown;
}

public sealed record TranslationResult
{
    public required bool Ok { get; init; }
    public string? Text { get; init; }
    public Language DetectedSource { get; init; }
    public Language Target { get; init; }
    public TranslationChannel Channel { get; init; }
    public long ElapsedMs { get; init; }
    public string? Error { get; init; }
    public int? WorkerExitCode { get; init; }
    public TranslationWorkerError? WorkerError { get; init; }
}
