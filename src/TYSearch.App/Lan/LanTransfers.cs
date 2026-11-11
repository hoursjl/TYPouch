using System.IO;
using System.Threading;
using System.Windows.Threading;
using TYSearch.Core.Lan;

namespace TYSearch.App.Lan;

public sealed partial class LanController
{
    private readonly SemaphoreSlim _sendSlots = new(4);
    private readonly Dictionary<LanRecord, TaskCompletionSource<ReceiveDecision?>> _incomingOffers = new();
    public int PendingFiles => _incomingOffers.Count;
    public int SelectedPendingFiles => _incomingOffers.Keys.Count(r => SelectedMatches(r) && r.CanReceive);
    public IEnumerable<LanRecord> PendingForSelected() => _incomingOffers.Keys.Where(r => SelectedMatches(r) && r.CanReceive).ToArray();

    private void RefreshTransferViews(bool refreshLists = true)
    {
        if (refreshLists) { RecordsView.Refresh(); TasksView.Refresh(); }
        foreach (var device in Devices)
        {
            var aliases = Devices.Where(d => SameClient(d, device)).Select(d => d.Id).ToHashSet();
            var unread = Records.Count(r => (aliases.Contains(r.PeerId) || SameAddress(device, r.PeerAddress))
                && !r.Outgoing && !r.IsFile && r.State != "Read");
            if (device.UnreadCount != unread) { device.UnreadCount = unread; device.Refresh(); }
        }
        Changed(nameof(PendingFiles)); Changed(nameof(SelectedPendingFiles));
        ChangedState?.Invoke();
    }

    private async Task<ReceiveDecision?> ReceiveOfferAsync(TransferOffer offer, CancellationToken token)
    {
        LanRecord? record = null;
        var completion = new TaskCompletionSource<ReceiveDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _dispatcher.InvokeAsync(() =>
        {
            Seen(offer.Sender);
            record = Records.FirstOrDefault(r => !r.Outgoing && r.IsFile && r.Id == offer.Id && r.PeerId == offer.Sender.Id);
            if (record is null)
            {
                record = NewRecord(offer.Sender, false); record.Id = offer.Id; record.IsFile = true;
                record.FileName = string.Join("、", offer.Manifest.Entries.Where(e => !e.RelativePath.Contains('/')).Select(e => e.RelativePath));
                record.TotalBytes = offer.Manifest.TotalBytes; record.State = "Waiting"; AddRecord(record);
            }
            record.Offer = offer; record.PendingReceive = true;
            _incomingOffers.Add(record, completion); record.Refresh(); RefreshTransferViews();
            LastNotificationPeerId = offer.Sender.Id;
            Notification?.Invoke("收到文件", $"{offer.Sender.Name} · {record.FileName} · 等待保存");
        });
        using var cancellation = token.Register(() => completion.TrySetCanceled(token));
        try { return await completion.Task; }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (record is null) return;
                _incomingOffers.Remove(record); record.PendingReceive = false;
                record.Refresh(); RefreshTransferViews();
            });
        }
    }

    public bool RespondToOffer(LanRecord record, ReceiveDecision? decision)
    {
        if (!record.CanReceive || !_incomingOffers.TryGetValue(record, out var pending)) return false;
        if (!pending.TrySetResult(decision)) return false;
        record.FileNoticeSeen = true;
        record.PendingReceive = false; record.State = decision is null ? "Rejected" : decision.Skip ? "Skipped" : "Accepted";
        record.Refresh(); RefreshTransferViews(); return true;
    }

    private async Task SendRootAsync(string path, bool forced, LanPeer peer)
    {
        if (Records.Any(r => r.Outgoing && r.IsFile && r.Active && r.PeerId == peer.Id && string.Equals(r.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
        { Notice = "该文件已经在此联系人的传输列表中。"; return; }
        if (_transfers.Count >= 64) { Notice = "文件任务已达64个，请等待或取消已有任务。"; return; }
        var record = NewRecord(peer, true); record.IsFile = true; record.Forced = forced;
        record.SourcePath = path; record.FileName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)); record.State = "Queued";
        AddRecord(record);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _transfers[record.Id] = cts;
        bool slot = false;
        try
        {
            var manifest = await Task.Run(() => TransferManifest.FromPaths(new[] { path }), cts.Token);
            record.TotalBytes = manifest.TotalBytes; record.Refresh();
            await SaveJournalAsync();
            await _sendSlots.WaitAsync(cts.Token); slot = true;
            if (peer.Protocol == LanProtocol.Nwt)
            {
                if (forced) throw new InvalidOperationException("该客户端尚未开放免确认主动发送，请使用普通发送。");
                var adapter = _nwt ?? throw new InvalidOperationException("内网通兼容服务尚未启用。");
                await adapter.SendFilesAsync(peer, manifest, record.Id, cts.Token);
            }
            else if (peer.Protocol == LanProtocol.Ipmsg)
            {
                if (forced) throw new InvalidOperationException("该客户端不支持免确认主动发送，请使用普通发送。");
                var adapter = _ipmsg ?? throw new InvalidOperationException("第三方兼容服务尚未启用。");
                await adapter.SendFilesAsync(peer, manifest, record.Id, cts.Token);
            }
            else
            {
                var node = _node ?? throw new InvalidOperationException("局域网服务已暂停。");
                await node.SendFilesAsync(peer, manifest, forced, record.Id, cts.Token);
            }
        }
        catch (OperationCanceledException) { if (record.State is not ("Completed" or "SenderCanceled" or "ReceiverCanceled")) record.State = "Canceled"; }
        catch (TransferRejectedException) { record.State = "Rejected"; }
        catch (Exception ex) when (Expected(ex))
        {
            Tick(); if (record.State is not ("Completed" or "Unknown" or "SenderCanceled" or "ReceiverCanceled")) record.State = "Failed";
            record.FailureReason = ex.Message; Notice = "文件传输：" + ex.Message;
        }
        finally
        {
            _transfers.Remove(record.Id); if (slot) _sendSlots.Release();
            Tick(); record.Refresh(); RefreshTransferViews(); await TrySaveJournalAsync();
        }
    }

    private async Task CancelFileAsync(LanRecord record)
    {
        try
        {
            var peer = Devices.FirstOrDefault(d => d.Id == record.PeerId)?.Peer;
            if (record.Protocol == LanProtocol.Native && peer is not null && _node is not null &&
                !await _node.CancelTransferAsync(peer, record.Id, record.Outgoing, _lifetime.Token))
            { Notice = "文件已进入最终保存阶段，正在确认结果。"; return; }
            if (record.Protocol == LanProtocol.Nwt && _nwt?.CancelTransfer(record.Id) == false)
            { Notice = "文件已进入最终保存阶段，正在确认结果。"; return; }
            if (_transfers.TryGetValue(record.Id, out var cancellation)) cancellation.Cancel();
            if (record.Protocol == LanProtocol.Ipmsg) _ipmsg?.CancelTransfer(record.Id);
            if (record.State != "Completed") record.State = record.Outgoing ? "SenderCanceled" : "ReceiverCanceled";
            record.Refresh(); RefreshTransferViews(); await TrySaveJournalAsync();
        }
        catch (Exception ex) when (Expected(ex)) { Notice = "取消传输：" + ex.Message; }
    }

    public void RememberWindowSize(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 320 || height < 240) return;
        Preferences.WindowWidth = width; Preferences.WindowHeight = height; _storage.SavePreferences(Preferences);
    }

    public async Task ForceFileAsync(LanRecord record)
    {
        if (!record.CanActivate || _node is null) return;
        var peer = Devices.FirstOrDefault(d => d.Id == record.PeerId)?.Peer ?? throw new InvalidOperationException("无法定位目标设备。");
        if (await _node.PromoteTransferAsync(peer, record.Id, _lifetime.Token))
        { record.Forced = true; record.Refresh(); Notice = "已主动发送到对方预设目录。"; }
        else Notice = "对方已经处理此邀请，按当前接收选择继续。";
    }

    public Task RetryFileAsync(LanRecord record)
    {
        if (!record.CanRetry) throw new InvalidOperationException("原文件不可用或任务仍在进行。");
        var peer = Devices.FirstOrDefault(d => d.Id == record.PeerId && d.Online)?.Peer ?? throw new InvalidOperationException("对方当前不在线。");
        return SendFilesAsync(new[] { record.SourcePath! }, record.Forced && peer.CanForceSend, peer);
    }
}
