using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Windows;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed partial class FlyingMouseDragCopy
{
    private sealed class NativeVisit(Guid id, string ticket, CancellationToken token)
    {
        internal readonly Guid Id = id;
        internal readonly string Ticket = ticket;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal readonly TaskCompletionSource<string[]> Files = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IFlyingMouseNativeDragSession? Session;
        internal FlyingMouseClipboardCache.Lease? Lease;
        internal Task? Staging;
        internal FlyingMouseDragTransfer.Receiver? Transfer;
        internal bool Claimed, Released;
        internal string? Directory;
    }
    private sealed record NativeOutgoing(DragClaim Claim, CancellationTokenSource Stop);
    private readonly Dictionary<string, NativeOutgoing> _nativeOutgoing = [];
    private readonly HashSet<string> _nativeUsedTickets = [];
    private NativeVisit? _nativeVisit;
    private Task<ClipboardBundle>? _nativeBundle;
    private FlyingMouseClipboardCache.Lease? _nativeBundleLease;

    private void RefreshNative()
    {
        if (_desktop is not IFlyingMouseNativeDragDesktop native) return;
        if (Host && !_dropping)
            foreach (string peer in _nativeOutgoing.Keys.Where(peer => peer != _controller.CurrentTarget).ToArray())
            { _nativeOutgoing[peer].Stop.Cancel(); _nativeOutgoing.Remove(peer); }
        bool active = (Live || PendingTransfer) && _activated && (_nativeVisit is { Released: true } || OwnsPointer && !_controller.Switching) && _drag?.Source != _controller.LocalId;
        if (!active) { RetireNativeVisit(); return; }
        if (_nativeVisit is not null || _operation is not { } operation || _drag is not { } drag) return;
        var visit = new NativeVisit(drag.Id, NewTicket(), operation.Token); _nativeVisit = visit;
        try { visit.Session = native.BeginNativeDrag(visit.Files.Task, visit.Stop.Token); }
        catch (Exception e) when (Error(e))
        { Log(FlyingMouseEvent.DragFailed, e); Cancel(); Notice("无法开始本地拖放"); return; }
        _ = ObserveNativeAsync(visit, operation);
        Notice("拖动文件 · 松开后复制，Esc 取消");
        native.NativeProgress("松开后复制");
    }
    private async Task RequestNativeAsync(NativeVisit visit, DragClaim claim)
    {
        try { await Send(_controller.Layout!.Host, "drag-native-request", claim, visit.Stop.Token); }
        catch (Exception e) when (Error(e))
        {
            if (ReferenceEquals(_nativeVisit, visit) && !visit.Stop.IsCancellationRequested)
            { Log(FlyingMouseEvent.DragFailed, e); Cancel(); }
        }
    }
    private async Task HandleNativeAsync(string peer, string kind, JsonElement body)
    {
        if (!Host || _desktop is not IFlyingMouseNativeDragDesktop || !_activated || _operation is not { } operation) return;
        if (kind == "drag-native-request")
        {
            var claim = body.Deserialize<DragClaim>()!;
            // Grant notification can precede the host's grant ACK and final target publication.
            for (int i = 0; i < 200 && !_dropping && _controller.Switching && ReferenceEquals(operation, _operation); i++)
                await Task.Delay(10, operation.Token);
            if (!ReferenceEquals(operation, _operation)) return;
            if (!_dropping || _dropTarget != peer || _drag?.Source == peer || _drag?.Id != claim.Id || !ValidTicket(claim.Ticket) ||
                _nativeUsedTickets.Contains(claim.Ticket) || _nativeUsedTickets.Count >= 256) return;
            _ = ServeNativeAsync(peer, claim, operation);
        }
        else
        {
            var claim = body.Deserialize<DragClaim>()!;
            if (!_dropping || _dropTarget != peer || _drag?.Id != claim.Id ||
                !_nativeOutgoing.TryGetValue(peer, out var outgoing) || outgoing.Claim.Ticket != claim.Ticket) return;
            await Broadcast("drag-finished", new DragEnd(claim.Id, Native: !claim.DirectoryCopy), operation.Token);
            if (ReferenceEquals(operation, _operation)) { Log(FlyingMouseEvent.DragCopied); Clear(); Notice(DeliveryStatus(claim.DirectoryCopy)); }
        }
    }
    private async Task ServeNativeAsync(string peer, DragClaim claim, CancellationTokenSource operation)
    {
        if (!ReferenceEquals(operation, _operation) || _drag?.Id != claim.Id || peer != _dropTarget) return;
        if (_nativeOutgoing.TryGetValue(peer, out var previous)) previous.Stop.Cancel();
        var outgoing = new NativeOutgoing(claim, peer == _controller.LocalId && _nativeVisit is { } local
            ? CancellationTokenSource.CreateLinkedTokenSource(operation.Token, local.Stop.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(operation.Token));
        _nativeUsedTickets.Add(claim.Ticket); _nativeOutgoing[peer] = outgoing;
        try
        {
            _nativeBundle ??= GetNativeBundleAsync(operation);
            var bundle = await _nativeBundle.WaitAsync(outgoing.Stop.Token);
            if (!ReferenceEquals(operation, _operation) || _dropTarget != peer) return;
            if (peer == _controller.LocalId)
            {
                if (_nativeVisit is not { } visit || visit.Id != claim.Id || visit.Ticket != claim.Ticket) return;
                using var cacheRead = _cache.Hold(Path.GetDirectoryName(bundle.Path)!);
                visit.Claimed = true;
                visit.Staging = CompleteNativeReceiveAsync(bundle, visit, operation);
                await visit.Staging;
            }
            else await SendNativeBundleAsync(peer, claim, bundle, outgoing.Stop.Token);
        }
        catch (Exception e) when (Error(e))
        {
            if (!outgoing.Stop.IsCancellationRequested && ReferenceEquals(operation, _operation) && _dropTarget == peer)
            { Log(FlyingMouseEvent.DragFailed, e); Cancel(); Notice("拖放文件准备失败"); }
        }
    }
    private async Task<ClipboardBundle> GetNativeBundleAsync(CancellationTokenSource operation)
    {
        var drag = _drag ?? throw new OperationCanceledException();
        if (drag.Source == _controller.LocalId) return await SourceBundleAsync(operation);
        var lease = await Task.Run(() => _cache.Allocate(), operation.Token);
        if (!ReferenceEquals(operation, _operation)) { await Task.Run(lease.Dispose); throw new OperationCanceledException(); }
        _nativeBundleLease = lease;
        string ticket = NewTicket();
        var download = new TaskCompletionSource<ClipboardBundle>(TaskCreationOptions.RunContinuationsAsynchronously);
        _download = download; _downloadDirectory = lease.Path;
        _incoming = new(drag.Source, new(drag.Id, ticket, drag.Length, drag.Hash));
        await Send(drag.Source, "drag-fetch", new DragClaim(drag.Id, ticket), operation.Token);
        return await download.Task.WaitAsync(TimeSpan.FromMinutes(10), operation.Token);
    }
    private async Task SendNativeBundleAsync(string peer, DragClaim claim, ClipboardBundle bundle, CancellationToken token)
    {
        await SendResumableAsync(peer, "drag-native-data", claim, bundle, token);
    }
    private async Task ReceiveNativeAsync(FlyingMouseChannel channel, JsonElement body, CancellationToken token)
    {
        var receive = body.Deserialize<DragReceive>() ?? throw new InvalidDataException();
        NativeVisit? visit = null;
        await _ui.InvokeAsync(() =>
        {
            if (Host || !(Live || PendingTransfer) || channel.PeerFingerprint != _controller.Layout?.Host ||
                _controller.ClipboardAddress(channel.PeerFingerprint)?.Equals(channel.PeerAddress) != true || !ValidReceive(receive) ||
                _drag is not { } drag || drag.Id != receive.Id || !MatchesOffer(drag, receive) ||
                _nativeVisit is not { Released: true } current || current.Id != receive.Id || current.Ticket != receive.Ticket ||
                current.Transfer is { } transfer && !transfer.Matches(receive)) return;
            current.Transfer ??= new(receive); current.Claimed = true; visit = current;
        });
        if (visit is null) throw new AuthenticationException("拖放接收授权无效。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, visit.Stop.Token);
        bool received = false;
        try
        {
            // One reservation and one partial archive survive a broken data socket.
            if (visit.Lease is null)
            {
                var allocated = await Task.Run(() => _cache.Allocate(), stop.Token);
                if (stop.IsCancellationRequested || !ReferenceEquals(_nativeVisit, visit)) { allocated.Dispose(); return; }
                if (visit.Lease is null) visit.Lease = allocated; else allocated.Dispose();
            }
            using var cacheRead = _cache.Hold(visit.Lease.Path);
            string path = Path.Combine(visit.Lease.Path, "bundle.zip");
            await Task.Run(() => visit.Transfer!.ReceiveAsync(channel, path, stop.Token,
                copied => _ui.BeginInvoke(() =>
                {
                    if (ReferenceEquals(_nativeVisit, visit) && !visit.Stop.IsCancellationRequested && !visit.Files.Task.IsCompleted)
                        ((IFlyingMouseNativeDragDesktop)_desktop).NativeTransferProgress(copied, receive.Length);
                })), stop.Token);
            received = true;
            var bundle = new ClipboardBundle(receive.Id, ClipboardKind.Files, path, receive.Length, receive.Hash);
            await (await _ui.InvokeAsync(() => ReferenceEquals(_nativeVisit, visit) && _operation is { } operation && !visit.Stop.IsCancellationRequested
                ? visit.Staging ??= CompleteNativeReceiveAsync(bundle, visit, operation) : Task.CompletedTask));
        }
        catch (Exception e) when (!received && FlyingMouseDragTransfer.Transient(e, visit.Stop.Token))
        {
            await _ui.InvokeAsync(() => { if (ReferenceEquals(_nativeVisit, visit))
            { Log(FlyingMouseEvent.DragRetry, e); ((IFlyingMouseNativeDragDesktop)_desktop).NativeProgress("连接中断 · 等待续传"); } });
        }
        catch (Exception e) when (Error(e))
        {
            visit.Files.TrySetException(e);
            if (!visit.Stop.IsCancellationRequested) await _ui.InvokeAsync(() =>
            { if (ReferenceEquals(_nativeVisit, visit)) { Log(FlyingMouseEvent.DragFailed, e); Cancel(); Notice("拖放文件准备失败"); } });
        }
    }
    private async Task CompleteNativeReceiveAsync(ClipboardBundle bundle, NativeVisit visit, CancellationTokenSource operation)
    {
        var token = visit.Stop.Token;
        if (visit.Directory is { } directory)
        {
            try
            {
                ((IFlyingMouseNativeDragDesktop)_desktop).NativeProgress("正在复制到目录");
                await Task.Run(() =>
                {
                    // Commit to the recorded path even after Explorer has closed or navigated away.
                    using var pin = FlyingMouseDragFiles.PinDirectory(directory);
                    FlyingMouseDragFiles.CopyTo(bundle, directory, token);
                }, token);
            }
            catch (Exception e) when (Error(e))
            {
                if (IsCurrentVisit(visit, operation))
                    FailDelivery(e is DirectoryNotFoundException || !Directory.Exists(directory)
                        ? "目标目录已不存在" : "无法完成目标目录复制，请检查权限或剩余空间", e);
                return;
            }
            if (IsCurrentVisit(visit, operation)) await FinishNativeAsync(visit, operation, directoryCopy: true);
            return;
        }
        if (visit.Lease is null)
        {
            var lease = await Task.Run(() => _cache.Allocate(), token);
            if (!IsCurrentVisit(visit, operation)) { await Task.Run(lease.Dispose); return; }
            visit.Lease = lease;
        }
        string output = Path.Combine(visit.Lease.Path, "files");
        var snapshot = await Task.Run(() => ClipboardBundle.Extract(bundle.Path, output, ClipboardKind.Files, token), token);
        if (!IsCurrentVisit(visit, operation)) return;
        Log(FlyingMouseEvent.DragVerified);
        ((IFlyingMouseNativeDragDesktop)_desktop).NativeProgress("正在交给应用"); Notice("正在交给目标应用");
        visit.Files.TrySetResult(snapshot.Paths);
    }
    private Task DropNativeAsync(Guid id, int x, int y)
    {
        _dropping = true; _dropTarget = _controller.CurrentTarget; _controller.DragSourceArmed = false;
        _controller.DragInProgress = false; _controller.DragDropPending = true;
        if (_dropTarget == _drag?.Source) { Cancel(resume: true); return Task.CompletedTask; }
        if (_dropTarget == _controller.LocalId)
        { var point = _desktop.Capture(x, y); _nativeVisit?.Session?.CaptureRelease(x, y); ReleaseNative(id, point); }
        else
        {
            var resolve = new DragResolve(id, _drag!.Digest, _controller.InputEpoch, _controller.InputSequence, _dropTarget);
            var token = _operation!.Token;
            // Queue authorization in order, but never hold the input worker for a network write.
            Safe(() => Send(resolve.Target, "drag-resolve", resolve, token));
        }
        return Task.CompletedTask;
    }
    private void ReleaseNative(Guid id, FlyingMouseDropPoint? captured)
    {
        RefreshNative();
        if (_nativeVisit is not { } visit || visit.Id != id || !OwnsPointer || _controller.Switching) return;
        _controller.DragInProgress = false; _controller.DragDropPending = true;
        if (visit.Released) return;
        _dropping = true; _dropTarget = _controller.LocalId;
        visit.Released = true;
        visit.Session!.CaptureRelease();
        if (visit.Session.DropPosition is { } point)
        {
            captured ??= _desktop.Capture(point.X, point.Y);
            visit.Directory = _desktop.Resolve(captured);
            if (captured?.ShellView == true && visit.Directory is null)
            {
                FailDelivery("无法读取拖放的目标目录，请在可写文件夹中重试");
                return;
            }
            ((IFlyingMouseNativeDragDesktop)_desktop).NativeReleased(point.X, point.Y);
        }
        if (visit.Directory is null) visit.Session.Release();
        var claim = new DragClaim(id, visit.Ticket);
        // Authorization begins file transfer only after the destination captured the release.
        if (Host) _ = ServeNativeAsync(_controller.LocalId, claim, _operation!);
        else _ = RequestNativeAsync(visit, claim);
        ((IFlyingMouseNativeDragDesktop)_desktop).NativeProgress("正在准备");
        Notice("正在等待拖放文件 · Esc 取消");
    }
    private async Task ObserveNativeAsync(NativeVisit visit, CancellationTokenSource operation)
    {
        try
        {
            var effect = await visit.Session!.Completion;
            if (!IsCurrentVisit(visit, operation)) return;
            if (effect != DragDropEffects.Copy || !visit.Released || !visit.Files.Task.IsCompletedSuccessfully || visit.Lease is null)
            {
                FailDelivery(visit.Session.Failure ?? "目标应用未接收文件", retry: visit);
                return;
            }
            await FinishNativeAsync(visit, operation, directoryCopy: false);
        }
        catch (Exception e) when (Error(e))
        {
            if (IsCurrentVisit(visit, operation)) FailDelivery("目标应用拖放未完成", e, visit);
        }
    }
    private bool IsCurrentVisit(NativeVisit visit, CancellationTokenSource operation) =>
        ReferenceEquals(_nativeVisit, visit) && ReferenceEquals(operation, _operation) && !visit.Stop.IsCancellationRequested;
    private static string DeliveryStatus(bool directoryCopy) => directoryCopy ? "跨机复制完成" : "文件已交给目标应用";
    private async Task FinishNativeAsync(NativeVisit visit, CancellationTokenSource operation, bool directoryCopy)
    {
        try
        {
            if (Host) await Broadcast("drag-finished", new DragEnd(visit.Id, Native: !directoryCopy), operation.Token);
            else await Send(_controller.Layout!.Host, "drag-native-finished", new DragClaim(visit.Id, visit.Ticket, directoryCopy), operation.Token);
        }
        catch (Exception e) when (Error(e)) { Log(FlyingMouseEvent.DragFailed, e); }
        if (IsCurrentVisit(visit, operation)) { Log(FlyingMouseEvent.DragCopied); Clear(); Notice(DeliveryStatus(directoryCopy)); }
    }
    private void FailDelivery(string message, Exception? error = null, NativeVisit? retry = null)
    {
        Log(FlyingMouseEvent.DragFailed, error);
        FlyingMouseClipboardCache.Lease? lease = null;
        if (retry?.Files.Task.IsCompletedSuccessfully == true && retry.Session?.Completion is { } completed &&
            (completed.IsFaulted || completed.IsCompletedSuccessfully && completed.Result == DragDropEffects.None))
        {
            // Keep the verified local files independently of the cross-machine session.
            lease = retry.Lease;
            retry.Lease = null;
        }
        Cancel(); Notice(message);
        if (lease is null) DeliveryFailed?.Invoke(message);
        else
        {
            try { FlyingMouseDialogs.RetryDrop(message, retry!.Files.Task.Result, lease); }
            catch (Exception e) when (Error(e)) { lease.Dispose(); DeliveryFailed?.Invoke(message); }
        }
    }
    private void RetireNativeVisit()
    {
        var visit = _nativeVisit; _nativeVisit = null;
        if (visit is null) return;
        visit.Stop.Cancel(); visit.Files.TrySetCanceled(); visit.Session?.Dispose();
        if (visit.Lease is { } lease) _ = Task.Run(() => RetireNativeFilesAsync(visit, lease));
    }
    private static async Task RetireNativeFilesAsync(NativeVisit visit, FlyingMouseClipboardCache.Lease lease)
    {
        try
        {
            if (visit.Staging is { } staging) await staging.ConfigureAwait(false);
        }
        catch (Exception e) when (Error(e)) { }
        try
        {
            // Only an accepted native drop needs files after the transfer ends.
            if (visit.Session?.Completion is { } completion && await completion.ConfigureAwait(false) == DragDropEffects.Copy)
            {
                lease.CompleteDelivery();
            }
        }
        catch (Exception e) when (Error(e)) { }
        finally { lease.Dispose(); }
    }
    private void ClearNative()
    {
        RetireNativeVisit();
        foreach (var outgoing in _nativeOutgoing.Values) outgoing.Stop.Cancel();
        _nativeOutgoing.Clear(); _nativeUsedTickets.Clear(); _nativeBundle = null;
        _relayTransfer = null;
        if (_nativeBundleLease is { } lease) _ = Task.Run(lease.Dispose);
        _nativeBundleLease = null;
    }
}
