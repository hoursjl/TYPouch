namespace TYSearch.Core.Searching;

/// <summary>Immutable snapshot of backend availability.</summary>
public sealed record IndexStatus(IndexProviderState State, string? Detail, string? EngineVersion)
{
    public static IndexStatus Unavailable(string? detail = null) =>
        new(IndexProviderState.Unavailable, detail, null);

    public static IndexStatus Ready(string engineVersion) =>
        new(IndexProviderState.Ready, null, engineVersion);
}
