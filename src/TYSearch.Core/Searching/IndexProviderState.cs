namespace TYSearch.Core.Searching;

/// <summary>High-level availability of the local index backend.</summary>
public enum IndexProviderState
{
    /// <summary>Backend window/service is not present.</summary>
    Unavailable,

    /// <summary>Backend present but index/database not ready yet.</summary>
    Starting,

    /// <summary>Backend answers version exchange and serves queries.</summary>
    Ready,

    /// <summary>Backend reported a rebuild in progress.</summary>
    Rebuilding,

    /// <summary>Backend present but the last operation failed.</summary>
    Faulted
}
