using System.IO;
using System.Security.Cryptography;
using System.Windows.Threading;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed partial class FlyingMouseClipboard
{
    private sealed record FileDemand(string Peer, ClipboardPasteRequest Notice, uint Sequence, CancellationTokenSource Stop)
    {
        internal bool Offered;
    }
    private sealed record FileConsumer(ClipboardPasteRequest Notice, CancellationTokenSource Stop)
    {
        internal int Attempt;
    }

    private ClipboardSnapshot? _fileSnapshot;
    private FileDemand? _fileDemand;
    private CancellationTokenSource? _fileBuild;
    private CancellationTokenSource? _fileListRead;
    private readonly Dictionary<string, FileConsumer> _fileConsumers = [];

    private bool StartFilePaste(PasteBatch batch)
    {
        if (_preparation is not { Source: not null }) return true;
        if (!_active || _receivedPaste is not null || batch.Sequence != _clipboard.Sequence || !ReferenceEquals(_pasteBatch, batch)) return false;
        batch.Operation = Guid.NewGuid();
        batch.Stop = CancellationTokenSource.CreateLinkedTokenSource(_sessionStop!.Token);
        ShowFileProgress(batch, 0, 0, "等待源电脑准备文件", true);
        if (_latest is { Kind: ClipboardKind.Files } archive)
            _ui.BeginInvoke(() => Safe(() => DeliverFileArchiveAsync(batch, archive)));
        else EnsureFileDemand();
        return true;
    }

    private void EnsureFileDemand()
    {
        if (_fileDemand is not null || _preparation is not { Source: { } peer } pending) return;
        var notice = new ClipboardPasteRequest(_session, pending.Notice.Id, pending.Notice.Clock, Guid.NewGuid());
        var demand = new FileDemand(peer, notice, _observed, CancellationTokenSource.CreateLinkedTokenSource(_revisionStop!.Token));
        var token = demand.Stop.Token;
        _fileDemand = demand;
        Safe(async () =>
        {
            try
            {
                Log(FlyingMouseEvent.ClipboardDemandSent, peer: peer, operation: notice.Id);
                await SendAsync(peer, "clipboard-paste", notice, _network?.Token ?? default);
                await Task.Delay(TimeSpan.FromMinutes(10), token);
                if (ReferenceEquals(_fileDemand, demand) && !demand.Offered) FailFileDemand("源电脑准备文件超时，请重新粘贴");
            }
            catch (Exception e) when (ClipboardError(e))
            {
                if (ReferenceEquals(_fileDemand, demand)) FailFileDemand("无法请求剪贴板文件，请重新粘贴");
            }
        });
    }

    private void HandleFileDemand(string peer, string kind, ClipboardPasteRequest notice)
    {
        if (notice.Session != _session || notice.Operation == Guid.Empty || !Allowed(ClipboardKind.Files) ||
            !PeerAllows(peer, ClipboardKind.Files) || !_peers[peer].RequestFiles) return;
        if (kind == "clipboard-paste-end")
        {
            if (_fileDemand is { } upstream && upstream.Peer == peer && upstream.Notice == notice)
                FailFileDemand("源电脑无法提供剪贴板文件，请重新粘贴");
            else if (_fileConsumers.TryGetValue(peer, out var existing) && existing.Notice == notice)
                RemoveFileConsumer(peer, existing);
            return;
        }
        if (_preparation is not { } pending || pending.Notice.Id != notice.Id || pending.Notice.Clock != notice.Clock ||
            _clipboard.Sequence != (pending.Source is null ? _retrySequence : _observed) || pending.Source == peer ||
            pending.Source is not null && !_controller.Preferences.Host)
        {
            Log(FlyingMouseEvent.ClipboardDemandRejected, peer: peer, reason: FlyingMouseReason.Stale, operation: notice.Id);
            SendFileEnd(peer, notice);
            return;
        }
        if (_fileConsumers.TryGetValue(peer, out var previous))
        {
            if (previous.Notice == notice) return;
            previous.Stop.Cancel();
            previous.Stop.Dispose();
        }
        var consumer = new FileConsumer(notice, CancellationTokenSource.CreateLinkedTokenSource(_revisionStop!.Token));
        _fileConsumers[peer] = consumer;
        Log(FlyingMouseEvent.ClipboardDemandReceived, peer: peer, operation: notice.Id);
        Safe(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(25), consumer.Stop.Token);
            RemoveFileConsumer(peer, consumer);
        });
        if (_latest is { Kind: ClipboardKind.Files } archive) OfferFileArchive(peer, consumer, archive);
        else if (pending.Source is not null) EnsureFileDemand();
        else if (_fileBuild is null) BuildFileArchive(notice.Id);
    }

    private async Task<ClipboardSnapshot?> ReadDemandedFilesAsync(uint expected, CancellationTokenSource build)
    {
        var token = build.Token;
        _fileListRead = build;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var (snapshot, sequence) = await _clipboard.ReadVersionedAsync(expected, token);
                    if (token.IsCancellationRequested || _clipboard.Sequence != sequence || snapshot is not { Kind: ClipboardKind.Files }) return null;
                    _observed = _retrySequence = sequence;
                    return snapshot;
                }
                catch (System.Runtime.InteropServices.ExternalException) when (attempt < 7)
                { await Task.Delay(100, token); }
            }
        }
        finally { if (ReferenceEquals(_fileListRead, build)) _fileListRead = null; }
    }

    private void BuildFileArchive(Guid id)
    {
        var build = CancellationTokenSource.CreateLinkedTokenSource(_revisionStop!.Token);
        var token = build.Token;
        _fileBuild = build;
        Safe(async () =>
        {
            try
            {
                var snapshot = _fileSnapshot ?? await (_shellFileList ?? ReadDemandedFilesAsync(_retrySequence, build));
                if (!ReferenceEquals(_fileBuild, build) || token.IsCancellationRequested) return;
                if (snapshot is null) { FailFileConsumers(); Poll(); return; }
                using var lease = await Task.Run(() => _cache.Allocate(), token);
                var archive = await Task.Run(() => ClipboardBundle.Create(snapshot, lease.Path, token) with { Id = id }, token);
                if (!ReferenceEquals(_fileBuild, build) || token.IsCancellationRequested) return;
                if (_clipboard.Sequence != _observed) { FailFileConsumers(); return; }
                _latest = archive;
                lease.Keep = true;
                foreach (var (peer, consumer) in _fileConsumers.ToArray()) OfferFileArchive(peer, consumer, archive);
            }
            catch (Exception e) when (ClipboardError(e))
            {
                if (ReferenceEquals(_fileBuild, build)) FailFileConsumers();
                if (!token.IsCancellationRequested) Log(FlyingMouseEvent.ClipboardFailed, error: e);
            }
            finally
            {
                if (ReferenceEquals(_fileBuild, build)) _fileBuild = null;
                build.Dispose();
            }
        });
    }

    private void OfferFileArchive(string peer, FileConsumer consumer, ClipboardBundle archive)
    {
        var notice = consumer.Notice;
        var offer = new ClipboardOffer(notice.Session, archive.Id, ClipboardKind.Files, archive.Length, archive.Hash, notice.Clock, true, notice.Operation);
        Safe(async () =>
        {
            var token = consumer.Stop.Token;
            try
            {
                await SendAsync(peer, "clipboard-offer", offer, _network?.Token ?? default);
                Log(FlyingMouseEvent.ClipboardOffered, offer, peer);
            }
            catch (Exception e) when (ClipboardError(e))
            {
                if (!token.IsCancellationRequested)
                {
                    Log(FlyingMouseEvent.ClipboardFailed, offer, peer, error: e);
                    RemoveFileConsumer(peer, consumer);
                }
            }
        });
    }

    private bool ScheduleFileRetry(ClipboardIncoming incoming, FileDemand? demand, long transferred, Exception? error = null)
    {
        if (incoming.Offer.Kind != ClipboardKind.Files || !incoming.Offer.RetryFiles || incoming.Attempt >= MaxFileRetries ||
            demand is null || !ReferenceEquals(demand, _fileDemand) || !_active || !MatchesFilePasteSequence(incoming.Sequence) ||
            incoming.Revision != _revision) return false;
        // Preserve the paste destination and authorize only the new data connection.
        var retry = incoming with { Attempt = incoming.Attempt + 1, Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
        _incoming = retry;
        Log(FlyingMouseEvent.ClipboardFailed, incoming.Offer, incoming.Peer,
            error is null ? FlyingMouseReason.Timeout : FlyingMouseReason.Network, error, transferred: transferred);
        ReportProgress(incoming, transferred, "连接中断 · 正在重试", true);
        RequestBundle(retry);
        return true;
    }

    private void AcceptFileOffer(string peer, ClipboardOffer offer)
    {
        if (_fileDemand is not { Offered: false } demand || demand.Peer != peer || demand.Notice.Id != offer.Id ||
            demand.Notice.Clock != offer.Clock || demand.Notice.Operation != offer.Operation || !MatchesFilePasteSequence(demand.Sequence)) return;
        demand.Offered = true;
        _incoming = new(peer, offer, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), demand.Sequence, _revision);
        if (_pasteBatch is { Stop.IsCancellationRequested: false } batch)
        {
            batch.Transfer = _incoming;
            Notice("正在接收剪贴板文件");
        }
        Log(FlyingMouseEvent.ClipboardRequested, offer, peer);
        RequestBundle(_incoming);
    }

    private void AcceptFileArchive(FileDemand demand, ClipboardIncoming incoming, string path, FlyingMouseClipboardCache.Lease lease)
    {
        if (!ReferenceEquals(_fileDemand, demand) || incoming.Revision != _revision || !MatchesFilePasteSequence(incoming.Sequence) ||
            !PeerAllows(demand.Peer, ClipboardKind.Files) || !Allowed(ClipboardKind.Files)) return;
        var archive = new ClipboardBundle(incoming.Offer.Id, ClipboardKind.Files, path, incoming.Offer.Length, incoming.Offer.Hash);
        if (_pasteBatch is { Stop.IsCancellationRequested: false } batch)
        {
            batch.Transfer = incoming;
            Safe(() => DeliverFileArchiveAsync(batch, archive));
        }
        if (_fileConsumers.Count != 0)
        {
            _latest = archive;
            lease.Keep = true;
            foreach (var (peer, consumer) in _fileConsumers.ToArray()) OfferFileArchive(peer, consumer, archive);
        }
        EndFileDemand();
    }

    private async Task DeliverFileArchiveAsync(PasteBatch batch, ClipboardBundle archive)
    {
        if (_receivedPaste is not null || !CanDeliverFilePaste(batch)) return;
        // Verified bytes belong to the accepted paste even when a later copy changes the clipboard.
        _receivedPaste = batch;
        batch.Extracting = true;
        using var hold = _cache.Hold(Path.GetDirectoryName(archive.Path)!);
        var token = batch.Stop!.Token;
        try
        {
            ShowFileProgress(batch, archive.Length, archive.Length, "正在校验和解包", true);
            using var lease = await Task.Run(() => _cache.Allocate(), token);
            var snapshot = await Task.Run(() => ClipboardBundle.Extract(archive.Path, Path.Combine(lease.Path, "items"), ClipboardKind.Files, token, allowShortcuts: true), token);
            if (!CanDeliverFilePaste(batch)) return;
            if (batch.Destination is not null) ShowFileProgress(batch, archive.Length, archive.Length, "正在写入粘贴目录", true);
            lease.Keep = batch.Ready.TrySetResult(new(batch.Sequence, lease.Path, snapshot.Paths, Published: false));
            await (batch.Delivery ?? Task.CompletedTask).WaitAsync(token);
        }
        catch (Exception e) when (ClipboardError(e) && token.IsCancellationRequested) { }
        catch (Exception e) when (ClipboardError(e))
        {
            Log(FlyingMouseEvent.ClipboardFailed, batch.Transfer?.Offer, error: e);
            Notice("无法解包或交付剪贴板文件，请重新粘贴");
        }
        finally
        {
            batch.Ready.TrySetResult(null);
            batch.Stop?.Dispose();
        }
    }

    private bool CanDeliverFilePaste(PasteBatch batch) => !_disposed && batch.Stop?.IsCancellationRequested != true &&
        (ReferenceEquals(_receivedPaste, batch) || ReferenceEquals(_pasteBatch, batch) && MatchesFilePasteSequence(batch.Sequence));

    private void ShowFileProgress(PasteBatch batch, long copied, long total, string stage, bool indeterminate)
    {
        if (!CanDeliverFilePaste(batch) || batch.Operation == Guid.Empty) return;
        _progressOperation = batch.Operation;
        FileProgressChanged?.Invoke(new(batch.Operation, copied, total, stage, indeterminate));
    }

    internal void CancelFileProgress(Guid operation)
    {
        if (_progressOperation != operation || (_receivedPaste ?? _pasteBatch) is not { } batch || batch.Operation != operation) return;
        AbortFilePaste(batch);
        if (_fileConsumers.Count == 0) EndFileDemand();
        Notice("已取消跨机粘贴");
    }

    private void AbortFilePaste(PasteBatch batch)
    {
        batch.Stop?.Cancel();
        if (batch.Ready.Task.IsCompletedSuccessfully && batch.Ready.Task.Result is { Published: false } staged)
            _ = Task.Run(() => ReclaimFiles(staged));
        if (batch.Ready.Task.IsCompletedSuccessfully && batch.Ready.Task.Result is { Published: true } published)
            Safe(() => ClearCancelledFilesAsync(published));
        batch.Ready.TrySetResult(null);
        FinishFilePaste(batch);
    }

    private async Task ClearCancelledFilesAsync(InstalledFiles published)
    {
        for (int attempt = 0; attempt < 8 && !_disposed && ReferenceEquals(_installedFiles, published); attempt++)
        {
            if (!IsPublishedClipboardCurrent(published)) break;
            if (TryClearPublishedClipboard(published))
            {
                _observed = _retrySequence = _clipboard.Sequence;
                ForgetInstalled(published);
                await Task.Run(() => ReclaimFiles(published));
                return;
            }
            await Task.Delay(100);
        }
        await Task.Run(() => _cache.ReclaimAfterReadGrace(published.Directory));
    }

    private void FinishFilePaste(PasteBatch batch)
    {
        if (batch.Operation == Guid.Empty) return;
        if (ReferenceEquals(_receivedPaste, batch)) _receivedPaste = null;
        if (_progressOperation == batch.Operation) EndProgress();
        if (ReferenceEquals(_pasteBatch, batch))
        {
            _pasteBatch = null;
            if (_active && _preparation is { Source: not null } && _clipboard.Sequence == _observed && _installedFiles is null)
                _pasteBatch = new(_observed);
        }
        if (!batch.Extracting) batch.Stop?.Dispose();
    }

    private void EndFileDemand()
    {
        if (_fileDemand is not { } demand) return;
        _fileDemand = null;
        if (_incoming?.Offer.Operation == demand.Notice.Operation) _incoming = null;
        demand.Stop.Cancel();
        demand.Stop.Dispose();
        SendFileEnd(demand.Peer, demand.Notice);
    }

    private void SendFileEnd(string peer, ClipboardPasteRequest notice)
    {
        if (_network is { IsCancellationRequested: false } network)
            Safe(() => SendAsync(peer, "clipboard-paste-end", notice, network.Token));
    }

    private void FailFileDemand(string status)
    {
        EndFileDemand();
        FailFileConsumers();
        if (_pasteBatch is { Stop.IsCancellationRequested: false } batch && !batch.Extracting) AbortFilePaste(batch);
        Notice(status);
    }

    private void RemoveFileConsumer(string peer, FileConsumer consumer)
    {
        if (!_fileConsumers.TryGetValue(peer, out var current) || !ReferenceEquals(current, consumer)) return;
        _fileConsumers.Remove(peer);
        consumer.Stop.Cancel();
        consumer.Stop.Dispose();
        if (_fileConsumers.Count != 0) return;
        StopFileBuild();
        if (_latest is { Kind: ClipboardKind.Files } archive)
        {
            _latest = null;
            _ = Task.Run(() => _cache.Retire(Path.GetDirectoryName(archive.Path)!));
        }
        if (_pasteBatch?.Stop is null) EndFileDemand();
    }

    private void StopFileBuild()
    {
        var build = _fileBuild;
        _fileBuild = null;
        if (ReferenceEquals(_fileListRead, build)) _fileListRead = null;
        build?.Cancel();
    }

    private void FailFileConsumers()
    {
        foreach (var (peer, consumer) in _fileConsumers.ToArray())
        {
            SendFileEnd(peer, consumer.Notice);
            RemoveFileConsumer(peer, consumer);
        }
    }

    private void ResetFileDemand(bool keepReceivedPaste)
    {
        if (!keepReceivedPaste && _receivedPaste is { } received) AbortFilePaste(received);
        if (_pasteBatch is { Stop.IsCancellationRequested: false } pending && !ReferenceEquals(pending, _receivedPaste))
            AbortFilePaste(pending);
        EndFileDemand();
        FailFileConsumers();
        _fileSnapshot = null;
    }
}
