using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed partial class FlyingMouseDragCopy
{
    private async Task StartCopyAsync(DragClaim claim)
    {
        if (!Host || !_dropping || _copyStarted || _drag?.Id != claim.Id || _operation is not { } operation) return;
        _copyStarted = true;
        var drag = _drag; string target = _dropTarget;
        var token = operation.Token;
        using var lease = await Task.Run(() => _cache.Allocate(), token);
        // A completed allocation can return after its drag was canceled and replaced.
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(operation, _operation) || _drag?.Id != claim.Id || _dropTarget != target) return;
        ClipboardBundle bundle;
        if (drag.Source == _controller.LocalId) bundle = await SourceBundleAsync(operation);
        else
        {
            string transferTicket = NewTicket();
            var download = new TaskCompletionSource<ClipboardBundle>(TaskCreationOptions.RunContinuationsAsynchronously); _download = download;
            _incoming = new(drag.Source, new(drag.Id, transferTicket, drag.Length, drag.Hash));
            _downloadDirectory = lease.Path;
            await Send(drag.Source, "drag-fetch", new DragClaim(drag.Id, transferTicket), token);
            if (!ReferenceEquals(operation, _operation)) return;
            bundle = await download.Task.WaitAsync(TimeSpan.FromMinutes(10), token);
        }
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(operation, _operation) || _drag?.Id != claim.Id || _dropTarget != target) return;
        Notice("正在复制拖放文件");
        if (target == _controller.LocalId)
        {
            if (_destination is not { } destination || destination.Id != claim.Id || destination.Ticket != claim.Ticket) throw new AuthenticationException();
            _destination = null;
            using (destination.Pin) await Task.Run(() => FlyingMouseDragFiles.CopyTo(bundle, destination.Path, token), token);
            if (!ReferenceEquals(operation, _operation)) return;
            await Broadcast("drag-finished", new DragEnd(claim.Id), token);
            if (ReferenceEquals(operation, _operation)) { Log(FlyingMouseEvent.DragCopied); Clear(); Notice("跨机复制完成"); }
        }
        else
        {
            await Send(target, "drag-receive", new DragReceive(drag.Id, claim.Ticket, bundle.Length, bundle.Hash), token);
            await SendBundleAsync(target, claim, bundle, token);
        }
    }
    private string _downloadDirectory = "";
    private async Task ListenAsync(CancellationToken token)
    {
        var listener = _listener!;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(token);
                if (_controller.Adapter?.Contains(((IPEndPoint)socket.Client.RemoteEndPoint!).Address) != true) { socket.Dispose(); continue; }
                if (Interlocked.Increment(ref _dataHandshakes) > 4) { Interlocked.Decrement(ref _dataHandshakes); socket.Dispose(); continue; }
                _ = DispatchDataAsync(socket, token);
            }
        }
        catch (Exception e) when (Error(e)) { if (!token.IsCancellationRequested) { Log(FlyingMouseEvent.DragFailed, e); Notice("跨机拖放监听中断"); } }
    }
    private async Task SendBundleAsync(string peer, DragClaim claim, ClipboardBundle bundle, CancellationToken token)
    {
        if (_desktop is IFlyingMouseNativeDragDesktop)
        { await SendResumableAsync(peer, "drag-data", claim, bundle, token); return; }
        var address = _controller.ClipboardAddress(peer) ?? throw new IOException("拖放目标已断线。");
        using var socket = new TcpClient(new IPEndPoint(_controller.Adapter!.Address, 0));
        await socket.ConnectAsync(address, DataPort, token);
        using var channel = await FlyingMouseChannel.OpenDataAsync(socket, _controller.Identity!, Host, false, token);
        if (channel.PeerFingerprint != peer) throw new AuthenticationException("拖放目标身份无效。");
        await channel.SendAsync("drag-data", new DragReceive(claim.Id, claim.Ticket, bundle.Length, bundle.Hash), token);
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(token); ready.CancelAfter(TimeSpan.FromSeconds(5));
        if ((await channel.ReceiveAsync(ready.Token)).Kind != "drag-data-ready") throw new AuthenticationException("拖放接收授权无效。");
        // Native member-source relay uses this sender too; never hash bulk data on the UI.
        await Task.Run(async () =>
        {
            await using var input = new FileStream(bundle.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            await FlyingMouseClipboard.CopyAsync(input, channel.BulkStream, bundle.Length, token);
            await channel.BulkStream.FlushAsync(token);
        }, token);
    }
    private async Task SendResumableAsync(string peer, string kind, DragClaim claim, ClipboardBundle bundle, CancellationToken token)
    {
        var operation = _operation;
        using var cacheRead = _cache.Hold(Path.GetDirectoryName(bundle.Path)!);
        await Task.Run(() => FlyingMouseDragTransfer.SendAsync(async stop =>
        {
            var endpoint = await _ui.InvokeAsync(() => (
                Remote: _controller.ClipboardAddress(peer) ?? throw new IOException("拖放目标已断线。"),
                Local: _controller.Adapter!.Address));
            var socket = new TcpClient(new IPEndPoint(endpoint.Local, 0));
            try
            {
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(stop); connect.CancelAfter(TimeSpan.FromSeconds(12));
                await socket.ConnectAsync(endpoint.Remote, DataPort, connect.Token).ConfigureAwait(false);
                var channel = await FlyingMouseChannel.OpenDataAsync(socket, _controller.Identity!, Host, false, connect.Token).ConfigureAwait(false);
                if (channel.PeerFingerprint == peer) return channel;
                channel.Dispose(); throw new AuthenticationException("拖放目标身份无效。");
            }
            catch { socket.Dispose(); throw; }
        }, kind, new(claim.Id, claim.Ticket, bundle.Length, bundle.Hash), bundle.Path, token,
        (attempt, error) => _ui.BeginInvoke(() =>
        {
            if (!ReferenceEquals(operation, _operation) || token.IsCancellationRequested) return;
            _controller.Diagnostics?.Write(FlyingMouseEvent.DragRetry, new() { Operation = claim.Id, Count = attempt }, error: error);
            Notice($"连接中断 · 正在重试 {attempt}/7");
        })), token);
    }
    private FlyingMouseDragTransfer.Receiver? _relayTransfer;
    private async Task ReceiveRelayAsync(FlyingMouseChannel channel, DragReceive claim, CancellationToken token)
    {
        CancellationTokenSource? operation = null;
        FlyingMouseDragTransfer.Receiver? transfer = null;
        string path = "";
        await _ui.InvokeAsync(() =>
        {
            if (!Host || !(Live || PendingTransfer) || _operation is null || _incoming is not { } incoming ||
                incoming.Peer != channel.PeerFingerprint || incoming.Receive.Id != claim.Id || incoming.Receive.Ticket != claim.Ticket ||
                _controller.ClipboardAddress(incoming.Peer)?.Equals(channel.PeerAddress) != true ||
                !(incoming.Receive.Length == 0 && incoming.Receive.Hash == "" || incoming.Receive == claim) ||
                _relayTransfer is { } prior && !prior.Matches(claim)) return;
            operation = _operation; transfer = _relayTransfer ??= new(claim); path = Path.Combine(_downloadDirectory, "bundle.zip");
        });
        if (operation is null || transfer is null) throw new AuthenticationException("拖放中转授权无效。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, operation.Token);
        try
        {
            using var cacheRead = _cache.Hold(Path.GetDirectoryName(path)!);
            await Task.Run(() => transfer.ReceiveAsync(channel, path, stop.Token,
                copied => _ui.BeginInvoke(() =>
                {
                    if (ReferenceEquals(operation, _operation) && _nativeVisit is { Released: true } && !operation.IsCancellationRequested)
                        ((IFlyingMouseNativeDragDesktop)_desktop).NativeTransferProgress(copied, claim.Length);
                })), stop.Token);
            await _ui.InvokeAsync(() =>
            {
                if (!ReferenceEquals(operation, _operation) || operation.IsCancellationRequested) return;
                Log(FlyingMouseEvent.DragVerified);
                _download?.TrySetResult(new ClipboardBundle(claim.Id, ClipboardKind.Files, path, claim.Length, claim.Hash));
            });
        }
        catch (Exception e) when (FlyingMouseDragTransfer.Transient(e, operation.Token))
        {
            await _ui.InvokeAsync(() =>
            {
                if (!ReferenceEquals(operation, _operation)) return;
                Log(FlyingMouseEvent.DragRetry, e); Notice("连接中断 · 等待续传");
                if (_nativeVisit is { Released: true }) ((IFlyingMouseNativeDragDesktop)_desktop).NativeProgress("连接中断 · 等待续传");
            });
        }
        catch (Exception e) when (Error(e))
        {
            await _ui.InvokeAsync(() =>
            { if (ReferenceEquals(operation, _operation)) { Log(FlyingMouseEvent.DragFailed, e); Cancel(); Notice("拖放中转校验或接收失败"); } });
        }
    }
    private async Task DispatchDataAsync(TcpClient socket, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        bool handshaking = true;
        bool diagnostic = false;
        try
        {
            using var greeting = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            greeting.CancelAfter(TimeSpan.FromSeconds(5));
            using var channel = await FlyingMouseChannel.OpenDataAsync(socket, _controller.Identity!, Host, true, greeting.Token).ConfigureAwait(false);
            var frame = await channel.ReceiveAsync(greeting.Token).ConfigureAwait(false);

            // Dispatch authenticated frames before reserving a drag transfer slot.
            Interlocked.Decrement(ref _dataHandshakes);
            handshaking = false;
            diagnostic = frame.Kind == FlyingMouseOnlineDiagnostics.RequestKind;
            if (diagnostic)
            {
                int active = Interlocked.Increment(ref _diagnosticConnections);
                try
                {
                    if (active != 1) return;
                    greeting.CancelAfter(TimeSpan.FromSeconds(5));
                    await _controller.OnlineDiagnostics.ServeAsync(channel, frame, greeting.Token).ConfigureAwait(false);
                }
                finally { Interlocked.Decrement(ref _diagnosticConnections); }
                return;
            }

            int transfers = Interlocked.Increment(ref _connections);
            try
            {
                if (transfers <= 2)
                    await ReceiveBundleAsync(channel, frame, deadline.Token, greeting.Token).ConfigureAwait(false);
            }
            finally { Interlocked.Decrement(ref _connections); }
        }
        catch (Exception error) when (Error(error))
        {
            if (!diagnostic && !token.IsCancellationRequested) Log(FlyingMouseEvent.DragFailed, error);
        }
        finally
        {
            if (handshaking) Interlocked.Decrement(ref _dataHandshakes);
            socket.Dispose();
        }
    }

    private async Task ReceiveBundleAsync(FlyingMouseChannel channel, FlyingMouseFrame frame, CancellationToken token, CancellationToken greeting)
    {
        Destination? destination = null;
        CancellationTokenSource? claimedOperation = null;
        try
        {
            if (frame.Kind == "drag-native-data")
            { await ReceiveNativeAsync(channel, frame.Body, token); return; }
            var claim = frame.Body.Deserialize<DragReceive>() ?? throw new InvalidDataException();
            if (!ValidReceive(claim)) throw new InvalidDataException("拖放数据大小或摘要无效。");
            if (frame.Kind == "drag-data" && Host && _desktop is IFlyingMouseNativeDragDesktop)
            { await ReceiveRelayAsync(channel, claim, token); return; }
            Incoming? incoming = null; CancellationToken operationToken = default; string directory = "";
            // The control offer can be in the UI queue while the independent TLS handshake completes.
            for (int attempt = 0; attempt < 50 && incoming is null; attempt++)
            {
                await _ui.InvokeAsync(() =>
                {
                    var candidate = _incoming;
                    if (frame.Kind != "drag-data" || !Live || _controller.DragCancellationRequested || candidate is null || _operation is null ||
                        candidate.Peer != channel.PeerFingerprint || candidate.Receive.Id != claim.Id || candidate.Receive.Ticket != claim.Ticket ||
                        _controller.ClipboardAddress(candidate.Peer)?.Equals(channel.PeerAddress) != true ||
                        !(candidate.Receive.Length == 0 && candidate.Receive.Hash == "" ||
                        candidate.Receive.Length == claim.Length && candidate.Receive.Hash.Equals(claim.Hash, StringComparison.OrdinalIgnoreCase))) return;
                    if (!Host && (_destination is null || _destination.Id != claim.Id || _destination.Ticket != claim.Ticket || Environment.TickCount64 >= _destination.Expires)) return;
                    incoming = candidate with { Receive = claim }; _incoming = null; operationToken = _operation.Token;
                    claimedOperation = _operation;
                    if (Host) directory = _downloadDirectory;
                    else { destination = _destination; _destination = null; }
                });
                if (incoming is null) await Task.Delay(40, greeting);
            }
            if (incoming is null) throw new AuthenticationException("拖放接收票据已过期或被使用。");
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, operationToken);
            using var lease = await Task.Run(() => _cache.Allocate(), operation.Token);
            if (!Host) directory = lease.Path;
            string path = Path.Combine(directory, "bundle.zip");
            await channel.SendAsync("drag-data-ready", new { }, operation.Token);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                string hash = await Task.Run(() => FlyingMouseClipboard.CopyAsync(channel.BulkStream, output,
                    incoming.Receive.Length, operation.Token), operation.Token);
                if (!hash.Equals(incoming.Receive.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("拖放文件校验失败。");
            }
            var bundle = new ClipboardBundle(claim.Id, ClipboardKind.Files, path, incoming.Receive.Length, incoming.Receive.Hash);
            if (Host)
            {
                await _ui.InvokeAsync(() =>
                { if (_drag?.Id == claim.Id && !operation.IsCancellationRequested) _download?.TrySetResult(bundle); });
            }
            else
            {
                operation.Token.ThrowIfCancellationRequested();
                await Task.Run(() => FlyingMouseDragFiles.CopyTo(bundle, destination!.Path, operation.Token), operation.Token);
                await _ui.InvokeAsync(() =>
                {
                    if (Id != claim.Id) return;
                    Log(FlyingMouseEvent.DragCopied); Clear(); Notice("跨机复制完成");
                });
                await Send(channel.PeerFingerprint, "drag-finished", new DragEnd(claim.Id));
            }
        }
        catch (Exception e) when (Error(e))
        {
            Log(FlyingMouseEvent.DragFailed, e);
            if (claimedOperation is not null) await _ui.InvokeAsync(() =>
            { if (ReferenceEquals(claimedOperation, _operation)) Cancel(); });
        }
        finally { destination?.Pin.Dispose(); }
    }
}
