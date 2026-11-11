namespace TYSearch.Core.Searching;

/// <summary>Local search backend abstraction. Implementations must be thread-safe.</summary>
public interface IIndexProvider : IAsyncDisposable
{
    IndexStatus CurrentStatus { get; }

    event EventHandler<IndexStatus>? StatusChanged;

    /// <summary>Detect the backend and refresh <see cref="CurrentStatus"/>.</summary>
    Task<IndexStatus> ProbeAsync(CancellationToken cancellationToken = default);

    /// <summary>Run one query; canceled when the token trips or a newer query supersedes it.</summary>
    Task<SearchBatch> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default);
}
