using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed record DragIcon(string Extension, bool Folder);
internal sealed record DragOffer(Guid Id, string Source, string Digest, Guid Epoch, DragIcon[] Icons, int Count, long Length, string Hash);
internal sealed record DragResolve(Guid Id, string Digest, Guid Epoch, long Sequence, string Target);
internal sealed record DragClaim(Guid Id, string Ticket, bool DirectoryCopy = false);
internal sealed record DragReceive(Guid Id, string Ticket, long Length, string Hash);
internal sealed record DragEnd(Guid Id, bool Resume = false, bool Native = false);

internal interface IFlyingMouseDragDesktop : IDisposable
{
    bool LeftDown { get; }
    void Watch(bool enabled, Func<string[], DragDropEffects, Task<bool>> offer, Action leave);
    Task<bool> ReleaseSourceAsync(Guid id);
    void Preview(DragOffer? offer, bool visible);
    FlyingMouseDropPoint? Capture(int? x = null, int? y = null);
    string? Resolve(FlyingMouseDropPoint? point);
    void Resume(string[] paths, DragDropEffects effects);
}

// The UI owns drag authorization. File bytes use an independent bounded TLS channel.
internal sealed partial class FlyingMouseDragCopy : IDisposable
{
    internal const int DataPort = 49274;
    private readonly FlyingMouseController _controller;
    private readonly Dispatcher _ui;
    private readonly IFlyingMouseDragDesktop _desktop;
    private readonly FlyingMouseClipboardCache _cache;
    private readonly DispatcherTimer _deadline;
    private readonly HashSet<Guid> _retired = [];
    private readonly Queue<Guid> _retiredOrder = [];
    private CancellationTokenSource? _network, _operation;
    private TcpListener? _listener;
    private Source? _source;
    private DragOffer? _drag;
    private Destination? _destination;
    private Incoming? _incoming;
    private TaskCompletionSource<bool>? _ready;
    private TaskCompletionSource<ClipboardBundle>? _download;
    private bool _preparing, _activated, _handoff, _leftSource, _dropping, _disposed, _copyStarted;
    private int _connections, _dataHandshakes, _diagnosticConnections;
    private string _networkAddress = "";
    private long _expires;
    private object? _connectionSession;
    private (Guid Id, int X, int Y)? _pendingDrop;
    internal string Status { get; private set; } = "";
    internal event Action? Changed;
    internal event Action<string>? DeliveryFailed;
    internal bool Active => _activated;
    internal Guid Id => _drag?.Id ?? _source?.Offer.Id ?? Guid.Empty;
    private sealed record Source(DragOffer Offer, FlyingMouseDragFiles Files, string[] Paths, DragDropEffects Effects, FlyingMouseClipboardCache.Lease Lease)
    { internal Task<ClipboardBundle>? Bundle; }
    private sealed record Destination(Guid Id, string Ticket, string Path, IDisposable Pin, long Expires);
    private sealed record Incoming(string Peer, DragReceive Receive);

    internal FlyingMouseDragCopy(FlyingMouseController controller, Dispatcher ui, string cache, IFlyingMouseDragDesktop? desktop = null)
    {
        _controller = controller; _ui = ui; _cache = new(cache);
        controller.DragCache = _cache; controller.ConfigureCaches();
        _desktop = desktop ?? new FlyingMouseDragVisuals(controller, ui);
        controller.Changed += Refresh; controller.DragMessage += Handle;
        controller.PrepareDragSwitch = PrepareSwitchAsync;
        controller.CommitDragDrop = DropAsync;
        controller.CaptureDragDrop = CaptureRemoteDrop;
        controller.CancelDrag = CancelFromInput;
        _deadline = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
        {
            if (_operation is not null && (_operation.IsCancellationRequested || Environment.TickCount64 >= _expires)) Cancel();
        }, ui);
        _ = Task.Run(_cache.Prune); Refresh();
    }
    private bool Host => _controller.Preferences.Host;
    private bool Automatic => Host ? _controller.Preferences.AutomaticEdgeSwitch : _controller.HostAutomaticEdgeSwitch;
    private bool OwnsPointer => Host ? _controller.Sharing && _controller.CurrentTarget == _controller.LocalId : _controller.Receiving;
    private bool Live => !_disposed && _controller.Enabled && _controller.GroupSharing && _controller.LayoutReady && Automatic;
    // A released copy can outlive an input lease, but never a disabled feature, revoked pairing or changed layout.
    private bool PendingTransfer => !_disposed && _dropping && _controller.Enabled && _controller.DragTransferAllowed && Automatic &&
        ReferenceEquals(_connectionSession, _controller.ConnectionSession) && _operation?.IsCancellationRequested == false &&
        _drag is { } offered && offered.Digest == _controller.Layout?.Digest &&
        (Host ? new[] { offered.Source, _dropTarget }.Where(peer => peer != _controller.LocalId)
            .All(peer => _controller.Trusted.Any(trust => trust.Fingerprint == peer))
            : _controller.Trusted.Any(trust => trust.Fingerprint == _controller.Layout.Host));
    private bool LeftHeld => _controller.InputLeftHeld?.Invoke() ?? _desktop.LeftDown;
    private void Notice(string text) { Status = text; Changed?.Invoke(); }
    private void Log(FlyingMouseEvent kind, Exception? error = null) => _controller.Diagnostics?.Write(kind,
        new() { Operation = Id, Local = _controller.LocalId, Target = _controller.CurrentTarget, Count = _drag?.Count ?? 0,
            Value = _drag?.Length ?? 0, Session = _controller.InputEpoch }, error: error);
    private Task Send<T>(string peer, string kind, T body, CancellationToken token = default) =>
        _controller.SendClipboardAsync(peer, kind, body, token.CanBeCanceled ? token : _network?.Token ?? default);
    private async Task Broadcast<T>(string kind, T body, CancellationToken token = default)
    { foreach (string peer in _controller.ClipboardPeers) { token.ThrowIfCancellationRequested(); await Send(peer, kind, body, token); } }
    private void BeginOperation()
    {
        _operation?.Cancel(); _operation = new(); _operation.CancelAfter(TimeSpan.FromMinutes(10));
        _connectionSession = _controller.ConnectionSession;
        _expires = Environment.TickCount64 + 600000; _deadline.Start();
        _controller.DragCancellationRequested = false;
    }
    private void Refresh()
    {
        if (_disposed) return;
        string address = _controller.Enabled ? _controller.Adapter?.Address.ToString() ?? "" : "";
        if (address != _networkAddress)
        {
            _network?.Cancel(); _listener?.Stop(); _listener = null; _network = null; _networkAddress = address;
            if (address.Length > 0)
            {
                _network = new();
                try { _listener = new(_controller.Adapter!.Address, DataPort); _listener.Start(2); _ = ListenAsync(_network.Token); }
                catch (Exception e) when (Error(e)) { _listener?.Stop(); _listener = null; Log(FlyingMouseEvent.DragFailed, e); Notice("跨机拖放端口不可用"); }
            }
        }
        if ((!Live && !PendingTransfer || _drag is { } drag && drag.Digest != _controller.Layout?.Digest) && Id != Guid.Empty) Cancel();
        if (Host && _activated && _dropping && _desktop is not IFlyingMouseNativeDragDesktop && !_controller.Switching && _controller.CurrentTarget != _dropTarget)
        { Cancel(); return; }
        if (Host && _activated && !_dropping && !_controller.Switching)
        {
            if (_controller.CurrentTarget != _drag?.Source) _leftSource = true;
            else if (_leftSource) { Cancel(resume: true); return; }
        }
        _desktop.Watch(Live && _listener is not null && OwnsPointer && !_activated && !_dropping, OfferAsync, Leave);
        _desktop.Preview(_drag, _activated && (_nativeVisit is { Released: true } ||
            (!_dropping || _desktop is IFlyingMouseNativeDragDesktop) && OwnsPointer && !_controller.Switching));
        RefreshNative();
        if (Host && !_controller.Switching && _pendingDrop is { } pending)
        {
            // A physical release during the grant handshake belongs to its final target.
            _pendingDrop = null;
            Safe(() => DropAsync(pending.Id, pending.X, pending.Y));
        }
    }
    internal async Task<bool> OfferAsync(string[] paths, DragDropEffects effects)
    {
        if (!Live || !OwnsPointer || _preparing || _activated || _dropping || _listener is null || (effects & DragDropEffects.Copy) == 0) return false;
        Clear(); BeginOperation(); _preparing = true;
        var operation = _operation!; var token = operation.Token;
        FlyingMouseClipboardCache.Lease? lease = null;
        FlyingMouseDragFiles? files = null;
        try
        {
            var epoch = _controller.InputEpoch; string digest = _controller.Layout!.Digest;
            // Capture names and read handles only; file bytes stay untouched until left release.
            lease = await Task.Run(() => _cache.Allocate(), token);
            files = await Task.Run(() => FlyingMouseDragFiles.Capture(paths, token), token);
            if (!ReferenceEquals(operation, _operation) || !Live || !OwnsPointer || epoch != _controller.InputEpoch || digest != _controller.Layout?.Digest) return false;
            var icons = paths.Take(3).Select(path => new DragIcon(Directory.Exists(path) ? "" : Path.GetExtension(path), Directory.Exists(path))).ToArray();
            var offer = new DragOffer(Guid.NewGuid(), _controller.LocalId, digest, epoch, icons, paths.Length, 0, "");
            _source = new(offer, files, paths.ToArray(), effects, lease); lease = null; files = null;
            _controller.DragSourceArmed = true; _controller.DragId = offer.Id;
            if (Host) _drag = offer; else await Send(_controller.Layout.Host, "drag-arm", offer, token);
            if (!ReferenceEquals(operation, _operation)) return false;
            Notice("拖动文件 · 越过边沿切换，Esc 取消"); Log(FlyingMouseEvent.DragArmed); return true;
        }
        catch (Exception e) when (Error(e)) { if (ReferenceEquals(operation, _operation)) { Log(FlyingMouseEvent.DragFailed, e); Cancel(); } return false; }
        finally { files?.Dispose(); lease?.Dispose(); if (ReferenceEquals(operation, _operation)) _preparing = false; }
    }
    private void Leave()
    {
        if (_activated) return;
        Guid id = Id;
        if (!Host && id != Guid.Empty && _controller.Layout is { } layout) Safe(() => Send(layout.Host, "drag-disarm", new DragEnd(id)));
        Clear();
    }
    private async Task<bool> PrepareSwitchAsync()
    {
        if (!Host || !Live || _handoff || _dropping || !LeftHeld || _controller.DragCancellationRequested) return false;
        if (_activated) return true;
        if (_drag is not { } drag || drag.Source != _controller.CurrentTarget || drag.Digest != _controller.Layout?.Digest || drag.Epoch != _controller.InputEpoch) return false;
        var operation = _operation!;
        try
        {
            // Repeated edge requests must wait for the source OLE cancellation acknowledgement.
            _activated = _handoff = true; _controller.DragInProgress = true; _controller.DragId = drag.Id;
            if (drag.Source == _controller.LocalId)
            {
                if (!await _desktop.ReleaseSourceAsync(drag.Id)) throw new IOException("源文件拖放未能接管。");
            }
            else
            {
                var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); _ready = ready;
                await Send(drag.Source, "drag-activate", new DragEnd(drag.Id), operation.Token);
                if (!ReferenceEquals(operation, _operation)) return false;
                if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(3), operation.Token)) throw new IOException("源文件拖放已结束。");
            }
            if (!ReferenceEquals(operation, _operation)) return false;
            if (!LeftHeld || operation.IsCancellationRequested) { Cancel(); return false; }
            await Broadcast("drag-state", drag, operation.Token);
            if (!ReferenceEquals(operation, _operation)) return false;
            Notice("跨机拖动中 · Esc 取消，返回源电脑取消"); Log(FlyingMouseEvent.DragActivated); Refresh(); return true;
        }
        catch (Exception e) when (Error(e))
        { if (ReferenceEquals(operation, _operation)) { Log(FlyingMouseEvent.DragFailed, e); Cancel(); } return false; }
        finally { if (ReferenceEquals(operation, _operation)) _handoff = false; }
    }
    private void Handle(string peer, string kind, JsonElement body)
    {
        if (!Live && !PendingTransfer) return;
        Safe(async () =>
        {
            if (kind is "drag-native-request" or "drag-native-finished")
            { await HandleNativeAsync(peer, kind, body); return; }
            if (kind == "drag-arm")
            {
                var offer = body.Deserialize<DragOffer>() ?? throw new InvalidDataException();
                if (!Host || offer.Source != peer || _controller.CurrentTarget != peer || offer.Epoch != _controller.InputEpoch || !Valid(offer) || _activated || _dropping) return;
                Clear(); BeginOperation(); _drag = offer; _controller.DragSourceArmed = true; _controller.DragId = offer.Id;
                Log(FlyingMouseEvent.DragArmed);
            }
            else if (kind == "drag-disarm")
            {
                var end = body.Deserialize<DragEnd>()!;
                if (Host && !_activated && _drag?.Source == peer && _drag.Id == end.Id) Clear();
            }
            else if (kind == "drag-activate")
            {
                var end = body.Deserialize<DragEnd>()!;
                if (Host || peer != _controller.Layout?.Host || _source?.Offer.Id != end.Id || !OwnsPointer || _operation?.IsCancellationRequested != false) return;
                _activated = true;
                var operation = _operation;
                bool ready = await _desktop.ReleaseSourceAsync(end.Id);
                if (!ReferenceEquals(operation, _operation) || Id != end.Id) return;
                await Send(peer, "drag-ready", new { end.Id, Ready = ready });
                if (!ready && ReferenceEquals(operation, _operation)) Clear();
            }
            else if (kind == "drag-ready")
            {
                if (Host && _drag?.Source == peer && _drag.Id == body.GetProperty("Id").GetGuid()) _ready?.TrySetResult(body.GetProperty("Ready").GetBoolean());
            }
            else if (kind == "drag-state")
            {
                var offer = body.Deserialize<DragOffer>()!;
                if (Host || peer != _controller.Layout?.Host || !Valid(offer)) return;
                if (_source?.Offer.Id != offer.Id) { Clear(); BeginOperation(); }
                _drag = offer; _activated = true; _controller.DragId = offer.Id; _controller.DragInProgress = true; Refresh();
            }
            else if (kind == "drag-destination")
            {
                var claim = body.Deserialize<DragClaim>()!;
                if (Host && _dropping && _drag?.Id == claim.Id && _dropTarget == peer && ValidTicket(claim.Ticket))
                    await StartCopyAsync(claim);
            }
            else if (kind == "drag-fetch")
            {
                var claim = body.Deserialize<DragClaim>()!;
                if (!Host && peer == _controller.Layout?.Host && _activated && _source?.Offer.Id == claim.Id && ValidTicket(claim.Ticket))
                {
                    _dropping = true; _dropTarget = peer; _controller.DragDropPending = true;
                    await SendBundleAsync(peer, claim, await SourceBundleAsync(_operation!), _operation!.Token);
                }
            }
            else if (kind == "drag-receive")
            {
                var receive = body.Deserialize<DragReceive>()!;
                if (!Host && peer == _controller.Layout?.Host && _destination is { } destination && destination.Id == receive.Id &&
                    destination.Ticket == receive.Ticket && Environment.TickCount64 < destination.Expires && ValidReceive(receive) &&
                    _drag is { } offered && offered.Id == receive.Id && MatchesOffer(offered, receive)) _incoming = new(peer, receive);
            }
            else if (kind is "drag-cancel" or "drag-finished")
            {
                var end = body.Deserialize<DragEnd>()!;
                if (end.Id != Id || Host && _drag?.Source != peer && _dropTarget != peer || !Host && peer != _controller.Layout?.Host) return;
                var operation = _operation;
                if (Host && kind == "drag-finished") { await Broadcast("drag-finished", end); Notice(end.Native ? "文件已交给目标应用" : "跨机复制完成"); }
                else if (Host) { Cancel(); return; }
                if (!ReferenceEquals(operation, _operation) || Id != end.Id) return;
                var source = _source;
                Clear();
                if (kind == "drag-cancel" && end.Resume && source is not null) _desktop.Resume(source.Paths, source.Effects);
            }
        });
    }
    private bool Valid(DragOffer offer) => offer.Id != Guid.Empty && !_retired.Contains(offer.Id) && offer.Digest == _controller.Layout?.Digest && offer.Epoch != Guid.Empty &&
        _controller.Layout.Devices.Any(device => device.Fingerprint == offer.Source) && offer.Count is > 0 and <= ClipboardBundle.MaxEntries &&
        offer.Icons is { Length: > 0 and <= 3 } && offer.Icons.All(icon => icon is not null && icon.Extension is { Length: <= 240 } &&
            (icon.Extension.Length == 0 || icon.Extension[0] == '.') && !icon.Extension.Any(c => c < 32 || "/\\:".Contains(c))) &&
        (offer.Length == 0 && offer.Hash == "" || ValidReceive(new(offer.Id, "", offer.Length, offer.Hash)));
    private static bool MatchesOffer(DragOffer offer, DragReceive receive) => ValidReceive(receive) &&
        (offer.Length == 0 && offer.Hash == "" || offer.Length == receive.Length && offer.Hash.Equals(receive.Hash, StringComparison.OrdinalIgnoreCase));
    private static bool ValidReceive(DragReceive receive) => receive.Length is > 0 &&
        receive.Hash is { Length: 64 } && receive.Hash.All(Uri.IsHexDigit);
    private static bool ValidTicket(string ticket) => ticket is { Length: 64 } && ticket.All(Uri.IsHexDigit);
    private static string NewTicket() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private string _dropTarget = "";
    internal async Task DropAsync(Guid id, int x, int y)
    {
        if (!Host || !Live || !_activated || _dropping || _drag?.Id != id || _controller.DragCancellationRequested) return;
        if (_controller.Switching)
        {
            _pendingDrop ??= (id, x, y);
            return;
        }
        if (_desktop is IFlyingMouseNativeDragDesktop)
        { await DropNativeAsync(id, x, y); return; }
        _dropping = true; _controller.DragInProgress = false; _controller.DragSourceArmed = false; _dropTarget = _controller.CurrentTarget;
        Refresh();
        if (_dropTarget == _drag.Source) { Cancel(resume: true); return; }
        var resolve = new DragResolve(id, _drag.Digest, _controller.InputEpoch, _controller.InputSequence, _dropTarget);
        if (_dropTarget == _controller.LocalId) ResolveDrop(resolve, _desktop.Capture(x, y));
        else await Send(_dropTarget, "drag-resolve", resolve);
        // Only authorization is queued here; archive transfer never holds the input worker.
    }
    private void CaptureRemoteDrop(string peer, JsonElement body)
    {
        var resolve = body.Deserialize<DragResolve>()!;
        if (_desktop is IFlyingMouseNativeDragDesktop)
        {
            // Preserve the hit target before a busy UI dispatcher can process another window change.
            var hit = _desktop.Capture();
            if (_nativeVisit is { } visit && visit.Id == resolve.Id) visit.Session?.CaptureRelease(hit?.X, hit?.Y);
            _ui.BeginInvoke(() =>
            {
                if (peer == _controller.Layout?.Host && resolve.Epoch == _controller.InputEpoch && resolve.Target == _controller.LocalId &&
                    resolve.Digest == _drag?.Digest && resolve.Id == Id) ReleaseNative(resolve.Id, hit);
            });
            return;
        }
        var point = _desktop.Capture();
        _ui.BeginInvoke(() =>
        {
            if (peer == _controller.Layout?.Host && resolve.Epoch == _controller.InputEpoch && resolve.Target == _controller.LocalId)
                ResolveDrop(resolve, point);
        });
    }
    private void ResolveDrop(DragResolve resolve, FlyingMouseDropPoint? point)
    {
        if (!Live || !_activated || _drag?.Id != resolve.Id || _drag.Digest != resolve.Digest || _destination is not null || _controller.DragCancellationRequested) return;
        try
        {
            string? path = _desktop.Resolve(point);
            if (path is null) { Cancel(); Notice("请在桌面或资源管理器文件夹中松开鼠标"); return; }
            var destination = new Destination(resolve.Id, NewTicket(), path, FlyingMouseDragFiles.PinDirectory(path), Environment.TickCount64 + 600000);
            _destination = destination; _dropping = true; _controller.DragInProgress = false; _desktop.Preview(null, false);
            var claim = new DragClaim(resolve.Id, destination.Ticket);
            Log(FlyingMouseEvent.DragDestination);
            if (Host) Safe(() => StartCopyAsync(claim)); else Safe(() => Send(_controller.Layout!.Host, "drag-destination", claim));
        }
        catch (Exception e) when (Error(e)) { Log(FlyingMouseEvent.DragFailed, e); Cancel(); }
    }
    private void CancelFromInput()
    {
        _controller.DragCancellationRequested = true;
        _operation?.Cancel();
        _ui.BeginInvoke(DispatcherPriority.Send, () => Cancel());
    }
    private void Cancel(bool resume = false)
    {
        Guid id = Id; string? host = _controller.Layout?.Host; var source = _source;
        if (id != Guid.Empty) Log(FlyingMouseEvent.DragCancelled);
        Clear();
        if (id != Guid.Empty)
        {
            var end = new DragEnd(id, resume);
            if (Host) Safe(() => Broadcast("drag-cancel", end));
            else if (host is not null && _network is not null) Safe(() => Send(host, "drag-cancel", end));
            Notice(resume ? "已返回源电脑 · 跨机复制已取消" : "跨机复制已取消");
        }
        if (resume && source is not null) _desktop.Resume(source.Paths, source.Effects);
    }
    private void Clear()
    {
        ClearNative();
        Guid retired = Id;
        if (retired != Guid.Empty && _retired.Add(retired)) _retiredOrder.Enqueue(retired);
        while (_retiredOrder.Count > 256) _retired.Remove(_retiredOrder.Dequeue());
        _operation?.Cancel(); _operation = null; _deadline.Stop(); _ready?.TrySetCanceled(); _ready = null; _download?.TrySetCanceled(); _download = null;
        _destination?.Pin.Dispose(); _destination = null; _incoming = null;
        var source = _source; _source = null;
        _drag = null; _activated = _handoff = _preparing = _leftSource = _dropping = _copyStarted = false; _dropTarget = "";
        _pendingDrop = null;
        _controller.DragSourceArmed = _controller.DragInProgress = _controller.DragDropPending = false; _controller.DragId = Guid.Empty;
        _desktop.Preview(null, false);
        if (source is not null) _ = DisposeSourceAsync(source);
    }
    private Task<ClipboardBundle> SourceBundleAsync(CancellationTokenSource operation)
    {
        var source = _source ?? throw new IOException("源文件已过期。");
        // One immutable archive is shared by the authenticated relay after a confirmed drop.
        return source.Bundle ??= Task.Run(() => source.Files.Archive(source.Lease.Path, operation.Token), operation.Token);
    }
    private static async Task DisposeSourceAsync(Source source)
    {
        try { if (source.Bundle is { } archive) await archive.ConfigureAwait(false); }
        catch (Exception e) when (Error(e)) { }
        finally { source.Files.Dispose(); await Task.Run(source.Lease.Dispose).ConfigureAwait(false); }
    }
    private void Safe(Func<Task> action) => _ = GuardAsync(action, _operation);
    private async Task GuardAsync(Func<Task> action, CancellationTokenSource? operation)
    {
        try { await action(); }
        catch (Exception e) when (Error(e))
        {
            Log(FlyingMouseEvent.DragFailed, e);
            if (!_disposed) await _ui.InvokeAsync(() =>
            {
                if (!ReferenceEquals(operation, _operation) || operation is null) return;
                Cancel(); Notice(e is OperationCanceledException ? "跨机复制已取消" : "跨机复制未完成");
            });
        }
    }
    private static bool Error(Exception e) => FlyingMouseController.Expected(e) || e is System.Runtime.InteropServices.ExternalException or System.Security.SecurityException;
    public void Dispose()
    {
        if (_disposed) return;
        Clear(); _disposed = true; _network?.Cancel(); _listener?.Stop();
        _controller.Changed -= Refresh; _controller.DragMessage -= Handle;
        _controller.PrepareDragSwitch = null; _controller.CommitDragDrop = null; _controller.CaptureDragDrop = null; _controller.CancelDrag = null;
        _desktop.Dispose();
    }
}
