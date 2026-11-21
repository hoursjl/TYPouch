namespace TYPouch.Translate;

public interface ITranslator
{
    TranslationChannel Channel { get; }
    bool IsAvailable { get; }
    Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken);
    Task WarmUpAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
