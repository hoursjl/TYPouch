using System.IO;
using System.Security.Authentication;
using System.Text.Json;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

// The UI publishes authority; steady-state input never waits for its dispatcher.
public sealed partial class FlyingMouseController
{
    internal object InputGate { get; } = new();
    private sealed record SendRoute(FlyingMousePeer Peer, Guid Group, long Version, string Digest,
        Guid Epoch, string Target, long Generation, bool Keyboard, CancellationToken Token)
    {
        internal FlyingMousePointerWatchdog? PointerWatchdog { get; } = Peer.ConfirmsPointerProgress ? new() : null;
    }
    private sealed record ReceiveRoute(FlyingMousePeer Peer, ControlLease Lease);
    private sealed record PointerProgress(Guid Epoch, long Sequence, bool PermissionRestricted);
    internal bool RemoteInputPermissionRestricted { get; private set; }

    internal void SetRemoteInputPermissionRestricted(bool restricted)
    {
        if (RemoteInputPermissionRestricted == restricted) return;
        RemoteInputPermissionRestricted = restricted;
        Diagnostics?.Write(FlyingMouseEvent.InputPermissionChanged, new() { Generation = RouteGeneration, Value = restricted ? 1 : 0 }, FlyingMouseReason.PermissionChanged);
        var lease = _receiveRoute?.Lease;
        _ui.BeginInvoke(() =>
        {
            lock (InputGate)
            {
                if (lease is null || !ReferenceEquals(lease, _receiveRoute?.Lease) || RemoteInputPermissionRestricted != restricted) return;
                Status = restricted ? "管理员窗口限制远端输入 · 保留当前控制目标" : "主机正在控制本机";
                Notify();
            }
        });
    }
    private long _appliedPointerSequence;
    private SendRoute? _sendRoute;
    private ReceiveRoute? _receiveRoute;
    private sealed record ControlPresence(string Target, Guid Epoch, string Digest, bool Sharing, bool Switching);
    private ControlPresence _controlPresence = new("", Guid.Empty, "", false, false);
    private long _blockedGeneration = -1;
    private long _authorityRevision;
    internal event Action? InputRevoked;
    internal Func<bool>? VerifyRemotePointer { get; set; }
    internal bool InputBlocked { get { lock (InputGate) return _blockedGeneration == RouteGeneration; } }

    internal FlyingMousePointerWatchdog? PointerWatchdog => _sendRoute?.PointerWatchdog;

    private void PublishInputRoute()
    {
        lock (InputGate)
        {
            Volatile.Write(ref _controlPresence, new(CurrentTarget, _epoch, Layout?.Digest ?? "", Sharing && !InputBlocked, Switching));
            if (_blockedGeneration == RouteGeneration) { _sendRoute = null; _receiveRoute = null; return; }
            if (Sharing && !Switching && Layout is { } layout && CurrentTarget != LocalId &&
                _networkStop is { } stop && _peers.TryGetValue(CurrentTarget, out var peer))
            {
                if (_sendRoute is not { } old || old.Generation != RouteGeneration || old.Peer != peer || old.Keyboard != Preferences.Keyboard)
                    _sendRoute = new(peer, layout.GroupId, layout.Version, layout.Digest, _epoch,
                        CurrentTarget, RouteGeneration, Preferences.Keyboard, stop.Token);
            }
            else _sendRoute = null;
            Volatile.Write(ref _receiveRoute, !Preferences.Host && CurrentTarget == LocalId && _lease is { } lease && Layout is { } incoming &&
                _peers.TryGetValue(incoming.Host, out var host) ? new(host, lease) : null);
        }
    }
    private void NotifyRouteChanged()
    {
        lock (InputGate) { PublishInputRoute(); RouteChanged?.Invoke(); }
    }
    internal void BlockInput()
    {
        lock (InputGate)
        {
            _authorityRevision++;
            Volatile.Write(ref _controlPresence, new(CurrentTarget, _epoch, Layout?.Digest ?? "", false, Switching));
            _blockedGeneration = RouteGeneration; _sendRoute = null; Volatile.Write(ref _receiveRoute, null);
            _appliedPointerSequence = 0; RemoteInputPermissionRestricted = false;
            EndAdministratorRelay();
            _lease?.Revoke();
            InputRevoked?.Invoke();
            // Release before posting UI work, including when delayed clipboard rendering blocks UI.
            ReleaseInput?.Invoke();
        }
    }
    internal bool InputTimedOut()
    {
        lock (InputGate)
        {
            long now = Environment.TickCount64;
            return (_receiveRoute is { } receiver && !receiver.Lease.IsLive(now)) ||
                (_sendRoute is { } sender && now - Interlocked.Read(ref sender.Peer.Seen) >= 2500);
        }
    }
    private PointerProgress? GetPointerProgress(FlyingMousePeer peer)
    {
        lock (InputGate)
            return _receiveRoute?.Peer == peer ? new(_epoch, _appliedPointerSequence, RemoteInputPermissionRestricted) : null;
    }
    private void BlockPeerInput(FlyingMousePeer peer)
    {
        lock (InputGate)
            if (_sendRoute?.Peer == peer || _receiveRoute?.Peer == peer) BlockInput();
    }
    private bool HandleFastFrame(FlyingMousePeer peer, FlyingMouseFrame frame)
    {
        if (frame.Kind == "admin-input-pulse")
        {
            lock (InputGate)
            {
                if (_administratorRelay is not null && _receiveRoute is { } route && route.Peer == peer &&
                    route.Lease.IsLive(Environment.TickCount64) && frame.Body.Deserialize<AdministratorInputProof>() is { } proof &&
                    proof.Input is null && proof.Epoch == _epoch && proof.Recipient == LocalId)
                    DeliverAdministratorProof(proof, false);
            }
            return true;
        }
        if (frame.Kind == "drag-resolve")
        {
            lock (InputGate)
            {
                if (!Preferences.Host && _receiveRoute is { } route && route.Peer == peer && route.Lease.IsLive(Environment.TickCount64) &&
                    frame.Body.GetProperty("Epoch").GetGuid() == _epoch && frame.Body.GetProperty("Digest").GetString() == Layout?.Digest &&
                    frame.Body.GetProperty("Sequence").GetInt64() == route.Lease.LastSequence && frame.Body.GetProperty("Target").GetString() == LocalId)
                    CaptureDragDrop?.Invoke(peer.Channel.PeerFingerprint, frame.Body);
            }
            return true;
        }
        if (frame.Kind == "heartbeat")
        {
            lock (InputGate)
            {
                long now = Environment.TickCount64;
                Interlocked.Exchange(ref peer.Seen, now);
                // Only movement applied by the current destination can confirm progress.
                if (_sendRoute is { PointerWatchdog: { } watchdog } sender && sender.Peer == peer &&
                    frame.Body.TryGetProperty("PointerProgress", out var progress) && progress.ValueKind == JsonValueKind.Object &&
                    progress.TryGetProperty("Epoch", out var epoch) && epoch.ValueKind == JsonValueKind.String &&
                    epoch.TryGetGuid(out var confirmedEpoch) && confirmedEpoch == sender.Epoch &&
                    progress.TryGetProperty("Sequence", out var sequence) && sequence.ValueKind == JsonValueKind.Number &&
                    sequence.TryGetInt64(out long applied) && applied >= 0 && applied <= _inputSequence)
                {
                    watchdog.RecordPermissionRestricted(progress.TryGetProperty("PermissionRestricted", out var restricted) &&
                        restricted.ValueKind == JsonValueKind.True);
                    watchdog.RecordApplied(applied);
                }
                if (_receiveRoute is { } route && route.Peer == peer)
                {
                    if (frame.Body.TryGetProperty("Control", out var control) && control.ValueKind == JsonValueKind.Object)
                    {
                        var authority = control.Deserialize<ControlPresence>() ?? throw new InvalidDataException();
                        if (!authority.Sharing || !authority.Switching)
                        {
                            if (authority.Sharing && authority.Target == LocalId && authority.Epoch == _epoch && authority.Digest == Layout?.Digest)
                                route.Lease.Heartbeat(now);
                            else
                            {
                                // Connection liveness cannot preserve authority the host already retired.
                                BlockInput(); _lease = null; RouteGeneration++;
                                long generation = RouteGeneration;
                                Log(FlyingMouseEvent.InputFailed, peer.Channel.PeerFingerprint, FlyingMouseReason.Stale);
                                _ui.BeginInvoke(() =>
                                {
                                    if (generation != RouteGeneration || _lease is not null) return;
                                    Status = "已连接 · 等待主机切换"; NotifyRouteChanged(); Notify();
                                });
                            }
                        }
                    }
                    else route.Lease.Heartbeat(now);
                }
                if (!Preferences.Host && Layout?.Host == peer.Channel.PeerFingerprint &&
                    frame.Body.TryGetProperty("AutomaticEdgeSwitch", out var automatic) &&
                    automatic.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    int threshold = _hostEdgeSwitchThreshold;
                    if (frame.Body.TryGetProperty("EdgeSwitchThreshold", out var limit) &&
                        limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out int advertised))
                        threshold = advertised;
                    ApplyHostEdgeSettings(automatic.GetBoolean(), threshold, peer.Channel.PeerFingerprint);
                }
            }
            if (frame.Body.TryGetProperty("Height", out var position) && position.TryGetDouble(out var height) && double.IsFinite(height))
                Volatile.Write(ref peer.Height, Math.Clamp(height, 0, 1));
            return true;
        }
        if (frame.Kind != "input") return false;
        var input = frame.Body.Deserialize<ControlInput>() ?? throw new InvalidDataException();
        lock (InputGate)
        {
            if (_receiveRoute is not { } route || route.Peer != peer ||
                !route.Lease.Accept(peer.Channel.PeerFingerprint, input, Environment.TickCount64))
                throw new AuthenticationException("输入会话、序号或布局无效。");
            LogDiagnosticButton(FlyingMouseEvent.InputButtonReceived, input, RouteGeneration);
            // Revoke/release uses the same gate, so no injected down can follow its release.
            // Local keyboard consent can change without interrupting mouse control or sequencing.
            if ((input.Kind != InputKind.Key || Preferences.Keyboard) && InjectInput is { } inject)
            {
                inject(input);
                if (input.Kind == InputKind.Move && !RemoteInputPermissionRestricted) _appliedPointerSequence = input.Sequence;
            }
            else if (input.Kind == InputKind.Key && _administratorRelay is not null)
                RelayInputToAdministratorHost(input, false);
            if (input.Sequence == 1)
            {
                Log(FlyingMouseEvent.FirstInputReceived, peer.Channel.PeerFingerprint);
                var accepted = route.Lease;
                // Publish once, and never let a delayed UI callback revive an old grant.
                _ui.BeginInvoke(() =>
                {
                    lock (InputGate)
                    {
                        if (!ReferenceEquals(_lease, accepted) || !accepted.IsLive(Environment.TickCount64) || InputBlocked || RemoteInputPermissionRestricted) return;
                        Status = "主机正在控制本机"; Notify();
                    }
                });
            }
        }
        Interlocked.Exchange(ref peer.Seen, Environment.TickCount64);
        return true;
    }
    private void ApplyHostEdgeSettings(bool enabled, int threshold, string host, bool fromGrant = false)
    {
        threshold = Math.Clamp(threshold, 10, 300);
        if (!fromGrant && enabled == _hostAutomaticEdgeSwitch && threshold == _hostEdgeSwitchThreshold) return;
        _hostEdgeSwitchThreshold = threshold;
        _hostAutomaticEdgeSwitch = enabled;
        Diagnostics?.Write(FlyingMouseEvent.HostEdgeSettingsReceived, new()
        {
            Generation = RouteGeneration, Peer = host, Flags = (enabled ? 1 : 0) | (fromGrant ? 2 : 0),
            Count = threshold
        });
        if (!fromGrant) _ui.BeginInvoke(() => { if (!_disposed) Changed?.Invoke(); });
    }

    internal async Task ReportRemoteEdgeAsync(ControlInput input, GestureDirection direction, double height)
    {
        ReceiveRoute? route;
        lock (InputGate) route = _receiveRoute;
        if (route is null || !_hostAutomaticEdgeSwitch || !route.Lease.IsLive(Environment.TickCount64) || input.Epoch != _epoch) return;
        try
        {
            Log(FlyingMouseEvent.EdgeSwitchRequested, route.Peer.Channel.PeerFingerprint);
            await route.Peer.Channel.SendAsync("edge-switch", new EdgeSwitchRequest(input.Epoch, input.LayoutDigest,
                LocalId, direction, height), _networkStop?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (Expected(e)) { Log(FlyingMouseEvent.NetworkFailed, error: e); }
    }
    public async Task SendInputAsync(ControlInput input, long generation)
    {
        SendRoute? route;
        lock (InputGate) route = _sendRoute;
        if (route is null || route.Generation != generation) return;
        try
        {
            await route.Peer.Channel.SendInputAsync(() =>
            {
                lock (InputGate)
                {
                    // Validate after acquiring the writer; queued input cannot cross a revoke or switch.
                    if (!ReferenceEquals(_sendRoute, route) || route.Generation != generation ||
                        (input.Kind == InputKind.Key && !route.Keyboard) || VerifyRemotePointer?.Invoke() == false) return null;
                    var authorized = input with { GroupId = route.Group, LayoutVersion = route.Version, LayoutDigest = route.Digest,
                        Epoch = route.Epoch, Target = route.Target, Sequence = ++_inputSequence };
                    LogDiagnosticButton(FlyingMouseEvent.InputButtonAuthorized, authorized, generation);
                    return authorized with { AdministratorProof = SignAdministratorEvent(route.Peer, route.Epoch,
                        AdministratorInputEvent.FromControlInput(authorized)) };
                }
            }, route.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (Expected(e))
        {
            lock (InputGate)
            {
                if (!ReferenceEquals(_sendRoute, route)) return;
                BlockInput();
            }
            await _ui.InvokeAsync(() =>
            {
                if (RouteGeneration != route.Generation) return;
                Log(FlyingMouseEvent.InputFailed, error: e); RecoverInput("输入通道中断 · 等待自动恢复", FlyingMouseReason.Network);
            });
        }
    }
    private void LogDiagnosticButton(FlyingMouseEvent kind, ControlInput input, long generation)
    {
        if (input.Kind != InputKind.Button || Diagnostics is not { Profile: FlyingMouseLogProfile.Test } diagnostics) return;
        diagnostics.Write(kind, new()
        {
            Session = input.Epoch, Target = input.Target, Generation = generation,
            Value = input.Sequence, Flags = input.Code | (input.Up ? 0x100 : 0)
        });
    }
}
