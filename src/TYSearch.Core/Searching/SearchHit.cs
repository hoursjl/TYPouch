namespace TYSearch.Core.Searching;

/// <summary>One indexed file or folder hit.</summary>
public sealed record SearchHit
{
    public required string FullPath { get; init; }

    public required string Name { get; init; }

    public required string Directory { get; init; }

    public required bool IsFolder { get; init; }
}
