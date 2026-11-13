using System.IO;
using System.Threading;
using TYSearch.Core.Lan;

namespace TYSearch.App.Lan;

public sealed partial class LanController
{
    private readonly List<LanOutboxItem> _outbox = new();
    private readonly SemaphoreSlim _outboxGate = new(1, 1);
    private readonly Dictionary<string, CancellationTokenSource> _preparingFiles = new();
    private readonly HashSet<string> _queueClaims = new();
    private readonly HashSet<string> _queueNetworkStarted = new();
    private bool _outboxBlocked;

    private void RestoreOutbox()
    {
        try
        {
            _outbox.AddRange(_storage.LoadOutbox());
            foreach (var item in _outbox)
            {
                var old = Records.FirstOrDefault(r => r.Id == item.Record.Id && r.Outgoing && r.IsFile);
                if (old is not null) Records.Remove(old);
                item.Record.State = item.AttemptStarted ? "Unknown" : "OfflineQueued";
                item.Record.LocalQueuePending = true;
                Records.Add(item.Record);
            }
        }
        catch (Exception ex) when (Expected(ex) || ex is System.Text.Json.JsonException)
        {
            _outboxBlocked = true;
            _notice = "本机文件队列无法读取，已暂停排队及自动发送；原文件已保留，请人工处理：" + _storage.OutboxPath;
        }
    }

    private Task EnqueueFilesAsync(string[] roots, bool forced, LanPeer peer)
    {
        _dispatcher.VerifyAccess();
        if (_disposed) throw new ObjectDisposedException(nameof(LanController));
        if (!Enabled) throw new InvalidOperationException("请先开启局域网功能。");
        if (_outboxBlocked) throw new InvalidOperationException("本机文件队列已暂停，请先处理队列保存或读取错误。");
        if (forced && !peer.CanForceSend) throw new InvalidOperationException("该客户端不支持免确认主动发送，请使用普通发送。");
        if (roots.Length == 0) return Task.CompletedTask;
        var reserved = _outbox.Select(i => i.Record.Id).Concat(_preparingFiles.Keys).Concat(_transfers.Keys).Distinct().Count();
        if (roots.Length > 64 - reserved) throw new InvalidOperationException("文件任务已达64个，请等待或取消已有任务。");
        if (roots.Any(path => Records.Any(r => r.Outgoing && r.IsFile && r.Active && r.PeerId == peer.Id &&
                r.Protocol == peer.Protocol && string.Equals(r.SourcePath, path, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("该文件已经在此联系人的传输列表中。");
        // Reserve the entire batch before any asynchronous preparation can yield.
        var preparations = roots.Select(path =>
        {
            var record = NewRecord(peer, true);
            record.IsFile = true; record.Forced = forced; record.SourcePath = path;
            record.FileName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)); record.State = "Preparing";
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _preparingFiles.Add(record.Id, cts); AddRecord(record);
            return (record, cts);
        }).ToArray();
        return Task.WhenAll(preparations.Select(p => PrepareQueuedFileAsync(p.record, p.cts, peer)));
    }

    private async Task PrepareQueuedFileAsync(LanRecord record, CancellationTokenSource cts, LanPeer peer)
    {
        try
        {
            var manifest = await Task.Run(() => TransferManifest.FromPaths(new[] { record.SourcePath! }), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            record.TotalBytes = manifest.TotalBytes;
            var item = new LanOutboxItem { Record = record, Peer = peer, Entries = manifest.Entries.ToList() };
            await _outboxGate.WaitAsync(cts.Token);
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                if (_outboxBlocked) throw new InvalidOperationException("本机文件队列已暂停。");
                var next = _outbox.Append(item).ToArray();
                await Task.Run(() => _storage.SaveOutbox(next));
                _outbox.Add(item); record.LocalQueuePending = true; record.State = "OfflineQueued";
            }
            finally { _outboxGate.Release(); }
            if (cts.IsCancellationRequested && !_disposed) await CancelQueuedFileAsync(record);
            else Notice = "文件已保存到本机待发队列；目标上线并开启局域网服务后自动发送。";
        }
        catch (OperationCanceledException) { if (!_outbox.Any(i => i.Record.Id == record.Id)) record.State = "Canceled"; }
        catch (Exception ex) when (Expected(ex))
        {
            record.State = "Failed"; record.FailureReason = ex.Message;
            Notice = "文件未能排队：" + ex.Message;
            throw;
        }
        finally
        {
            _preparingFiles.Remove(record.Id); cts.Dispose(); record.Refresh(); RefreshTransferViews();
            await TrySaveJournalAsync(); PumpFileQueue();
        }
    }

    private LanPeer? QueueTarget(LanOutboxItem item) => Devices.FirstOrDefault(d => d.Online &&
        d.Id == item.Peer.Id && d.Peer.Protocol == item.Peer.Protocol)?.Peer;
    private bool QueueServiceReady(LanProtocol protocol) => !_disposed && _node is not null && (protocol switch
    { LanProtocol.Native => true, LanProtocol.Nwt => _nwt is not null, LanProtocol.Ipmsg => _ipmsg is not null, _ => false });

    private void PumpFileQueue()
    {
        if (_disposed || _outboxBlocked) return;
        foreach (var item in _outbox.Where(i => !i.AttemptStarted).ToArray())
        {
            if (!QueueServiceReady(item.Peer.Protocol) || QueueTarget(item) is null || !_queueClaims.Add(item.Record.Id)) continue;
            _ = DispatchQueuedFileAsync(item);
        }
    }

    private async Task DispatchQueuedFileAsync(LanOutboxItem item)
    {
        var record = item.Record;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _transfers.Add(record.Id, cts);
        bool slot = false, attempted = false;
        try
        {
            await _sendSlots.WaitAsync(cts.Token); slot = true;
            var manifest = await Task.Run(item.VerifySource, cts.Token);
            await _outboxGate.WaitAsync(cts.Token);
            LanPeer? peer;
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                peer = QueueTarget(item);
                if (!_outbox.Contains(item) || _outboxBlocked || peer is null || !QueueServiceReady(peer.Protocol)) return;
                // Persist uncertainty before the first network operation, never after it.
                item.AttemptStarted = true;
                try { await Task.Run(() => _storage.SaveOutbox(_outbox.ToArray())); }
                catch { item.AttemptStarted = false; throw; }
                cts.Token.ThrowIfCancellationRequested();
                if (!QueueServiceReady(peer.Protocol)) return;
                // Disk persistence can yield long enough for a queued directory to change.
                manifest = await Task.Run(item.VerifySource, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (!QueueServiceReady(peer.Protocol)) return;
                attempted = true; _queueNetworkStarted.Add(record.Id);
                record.State = "Queued"; record.Refresh();
            }
            finally { _outboxGate.Release(); }
            if (peer.Protocol == LanProtocol.Nwt) await _nwt!.SendFilesAsync(peer, manifest, record.Id, cts.Token);
            else if (peer.Protocol == LanProtocol.Ipmsg) await _ipmsg!.SendFilesAsync(peer, manifest, record.Id, cts.Token);
            else await _node!.SendFilesAsync(peer, manifest, record.Forced, record.Id, cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (attempted && record.State is not ("Completed" or "SenderCanceled" or "ReceiverCanceled")) record.State = "Unknown";
        }
        catch (TransferRejectedException) { record.State = "Rejected"; }
        catch (Exception ex) when (Expected(ex))
        {
            if (record.State is not ("Completed" or "SenderCanceled" or "ReceiverCanceled")) record.State = attempted ? "Unknown" : "Failed";
            record.FailureReason = ex.Message; Notice = "文件传输：" + ex.Message;
            // A failed durable claim must not be retried by the timer.
            if (!attempted && record.State == "Failed") item.AttemptStarted = true;
        }
        finally
        {
            Tick();
            if (attempted && record.State == "Canceled") record.State = "Unknown";
            if (!attempted && item.AttemptStarted && record.State is "OfflineQueued" or "Queued" or "Unknown")
                await ResetUnstartedAttemptAsync(item);
            _transfers.Remove(record.Id); _queueClaims.Remove(record.Id); _queueNetworkStarted.Remove(record.Id);
            if (slot) _sendSlots.Release();
            if (item.AttemptStarted && record.State is "Queued" or "OfflineQueued") record.State = "Unknown";
            if (record.State is "Completed" or "DataSent" or "Rejected" or "Skipped" or "SenderCanceled" or "ReceiverCanceled" or "Failed")
                await RetireQueueItemAsync(item);
            record.Refresh(); RefreshTransferViews(); await TrySaveJournalAsync();
        }
    }

    private async Task ResetUnstartedAttemptAsync(LanOutboxItem item)
    {
        await _outboxGate.WaitAsync();
        try
        {
            if (!_outbox.Contains(item)) return;
            // A service pause before network I/O can safely restore the local pending state.
            item.AttemptStarted = false;
            await Task.Run(() => _storage.SaveOutbox(_outbox.ToArray()));
            item.Record.State = "OfflineQueued";
        }
        catch (Exception ex) when (Expected(ex))
        {
            item.AttemptStarted = true; item.Record.State = "Unknown";
            BlockOutbox("未发送任务的恢复状态保存失败", ex);
        }
        finally { _outboxGate.Release(); }
    }

    private async Task RetireQueueItemAsync(LanOutboxItem item)
    {
        await _outboxGate.WaitAsync();
        try
        {
            if (!_outbox.Contains(item)) return;
            // History is a display projection; preserve the attempt if its terminal result cannot be saved.
            await SaveJournalAsync();
            var next = _outbox.Where(i => i != item).ToArray();
            await Task.Run(() => _storage.SaveOutbox(next));
            _outbox.Remove(item);
            item.Record.LocalQueuePending = false;
        }
        catch (Exception ex) when (Expected(ex)) { BlockOutbox("队列结果保存失败", ex); }
        finally { _outboxGate.Release(); }
    }

    private async Task<bool> CancelQueuedFileAsync(LanRecord record)
    {
        if (_queueNetworkStarted.Contains(record.Id)) return false;
        if (!_preparingFiles.ContainsKey(record.Id) && !_outbox.Any(i => i.Record.Id == record.Id)) return false;
        if (_preparingFiles.TryGetValue(record.Id, out var preparation)) preparation.Cancel();
        if (_transfers.TryGetValue(record.Id, out var transfer)) transfer.Cancel();
        await _outboxGate.WaitAsync();
        try
        {
            bool uncertain = record.State == "Unknown";
            var next = _outbox.Where(i => i.Record.Id != record.Id).ToArray();
            if (next.Length != _outbox.Count)
            {
                await Task.Run(() => _storage.SaveOutbox(next));
                _outbox.RemoveAll(i => i.Record.Id == record.Id);
            }
            record.LocalQueuePending = false;
            if (record.State != "Completed") record.State = uncertain ? "QueueRemoved" : "SenderCanceled";
            record.Refresh(); RefreshTransferViews();
            await TrySaveJournalAsync();
        }
        catch (Exception ex) when (Expected(ex)) { BlockOutbox("取消未能保存，重启后任务可能仍待发", ex); }
        finally { _outboxGate.Release(); }
        return true;
    }

    private void BlockOutbox(string action, Exception ex)
    {
        _outboxBlocked = true;
        Notice = action + "；本次运行已暂停自动发送：" + ex.Message;
    }
}
