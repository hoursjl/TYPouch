namespace TYSearch.Core.Searching;

/// <summary>One page of hits plus backend totals.</summary>
public sealed record SearchBatch(
    IReadOnlyList<SearchHit> Hits,
    uint TotalItems,
    uint TotalFolders,
    uint TotalFiles,
    uint Offset,
    string RawQuery)
{
    public static SearchBatch Empty(SearchQuery query) =>
        new(Array.Empty<SearchHit>(), 0, 0, 0, query.Offset, query.Text);
}
