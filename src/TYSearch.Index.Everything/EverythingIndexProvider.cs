using TYSearch.Core.Searching;
using TYSearch.Index.Everything.Ipc;

namespace TYSearch.Index.Everything;

/// <summary>Everything 1.4 WM_COPYDATA IPC implementation of <see cref="IIndexProvider"/>.</summary>
public sealed class EverythingIndexProvider : IIndexProvider
{
    private readonly EverythingIpcWorker _worker = new();
    private readonly object _statusLock = new();
    private IndexStatus _status = IndexStatus.Unavailable("not probed yet");
    private bool _disposed;

    public EverythingIndexProvider()
    {
        _worker.Start();
    }

    public IndexStatus CurrentStatus
    {
        get { lock (_statusLock) { return _status; } }
    }

    public event EventHandler<IndexStatus>? StatusChanged;

    public Task<IndexStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        return _worker.InvokeAsync(() =>
        {
            string? version = _worker.ProbeVersion();
            IndexStatus next = version is null
                ? IndexStatus.Unavailable("Everything IPC window not found")
                : IndexStatus.Ready(version);
            SetStatus(next);
            return next;
        }, cancellationToken);
    }

    public async Task<SearchBatch> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            byte[] reply = await _worker.InvokeAsync(
                () => _worker.Query(query, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (CurrentStatus.State != IndexProviderState.Ready)
            {
                await ProbeAsync(cancellationToken).ConfigureAwait(false);
            }
            return EverythingResultParser.Parse(reply, query.Offset, query.Text);
        }
        catch (EngineNotAvailableException)
        {
            SetStatus(IndexStatus.Unavailable("Everything IPC window not found"));
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;
        _worker.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    private void SetStatus(IndexStatus next)
    {
        lock (_statusLock)
        {
            if (_status == next)
            {
                return;
            }
            _status = next;
        }
        StatusChanged?.Invoke(this, next);
    }
}

