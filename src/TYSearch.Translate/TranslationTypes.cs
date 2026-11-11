namespace TYSearch.Translate;

public enum TranslationChannel { OfflineModel, None }

public enum Language { Unknown, English, Chinese }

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
}
