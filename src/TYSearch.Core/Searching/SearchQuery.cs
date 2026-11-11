namespace TYSearch.Core.Searching;

/// <summary>One search request mapped onto the Everything query grammar.</summary>
public sealed record SearchQuery
{
    public string Text { get; init; } = string.Empty;

    public bool MatchCase { get; init; }

    public bool MatchWholeWord { get; init; }

    public bool Regex { get; init; }

    /// <summary>Include the full path in matching, not only the name.</summary>
    public bool MatchPath { get; init; }

    /// <summary>Zero-based result offset for paging.</summary>
    public uint Offset { get; init; }

    /// <summary>Maximum hits returned in one batch.</summary>
    public uint MaxResults { get; init; } = 200;
}
