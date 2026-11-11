namespace TYSearch.Web;

// A search engine is a named URL template. Query text is encoded and inserted
// at the {q} (or legacy %s) placeholder when a search runs.
public sealed record SearchEngine
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string UrlTemplate { get; init; }
    public string? IconPath { get; init; }
    public bool Enabled { get; init; } = true;
    public bool IsBuiltIn { get; init; }
    public int ShortcutIndex { get; init; }
}
