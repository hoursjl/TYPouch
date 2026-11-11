namespace TYSearch.Translate;

public interface ITranslator
{
    TranslationChannel Channel { get; }
    bool IsAvailable { get; }
    Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken);
}
