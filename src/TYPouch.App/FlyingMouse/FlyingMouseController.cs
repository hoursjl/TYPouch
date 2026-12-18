using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows.Threading;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

public sealed record FlyingMousePairPrompt(string Name, string Fingerprint, string Code, bool Host, bool Reconnect);
internal sealed class FlyingMousePeer(FlyingMouseChannel channel)
{
    internal FlyingMouseChannel Channel { get; } = channel;
    internal long Seen = Environment.TickCount64;
    internal string ReadyDigest = "";
    internal TaskCompletionSource<bool>? GrantAck;
    internal bool ConfirmsPointerProgress;
    internal AdministratorInputSender? AdministratorSender;
    internal TaskCompletionSource<bool>? ReleaseAck;
    internal bool Paused;
    internal double Height = .5;
    internal int PendingUi;
}
internal sealed record LayoutAck(long Version, string Digest);
internal sealed record ControlGrant(Guid Epoch, string Digest, string Target, bool Keyboard, double Height, GestureDirection Direction, bool AutomaticEdgeSwitch = false, int EdgeSwitchThreshold = 40,
    ClipboardPreparation? Clipboard = null);
internal sealed record EdgeSwitchRequest(Guid Epoch, string Digest, string Target, GestureDirection Direction, double Height);

// UI owns configuration; immutable input routes synchronize through InputGate.
public sealed partial class FlyingMouseController : IDisposable
{
    private readonly Dispatcher _ui;
    private readonly FlyingMouseStore _store;
    private readonly Dictionary<string, FlyingMousePeer> _peers = [];
    private readonly Dictionary<string, FlyingMouseCandidate> _candidates = [];
    private readonly HashSet<string> _connecting = [];
    private CancellationTokenSource? _networkStop;
    private CancellationTokenSource? _transportStop;
    private bool _networkChecking;
    private long _nextNetworkCheck;
    private FlyingMouseNetwork? _discovery;
    private TcpListener? _listener;
    private FlyingMouseIdentity? _identity;
    private FlyingMouseAdapter? _adapter;
    private LayoutPublication? _publication;
    private ControlLease? _lease;
    private Guid _epoch;
    private long _inputSequence;
    private bool _pairing, _switching, _disposed;
    private bool _automaticHold, _automaticQueued, _automaticRunning;
    private long _nextLayoutResync;
    private bool _recovering;
    internal bool InputRecoveryPending => Volatile.Read(ref _recovering);
    private bool _appliedKeyboard;
    private bool _settingsApplying, _settingsPending, _settingsHolding;
    private volatile bool _hostAutomaticEdgeSwitch;
    private volatile int _hostEdgeSwitchThreshold = 40;
    internal int HostEdgeSwitchThreshold => _hostEdgeSwitchThreshold;
    internal bool HostAutomaticEdgeSwitch => _hostAutomaticEdgeSwitch;
    private int _handshakes;
    private readonly DispatcherTimer _heartbeat;
    internal FlyingMouseDiagnostics? Diagnostics { get; set; }
    internal FlyingMouseOnlineDiagnostics OnlineDiagnostics { get; }
    internal void Log(FlyingMouseEvent kind, string peer = "", FlyingMouseReason reason = FlyingMouseReason.None, Exception? error = null, long elapsed = 0)
        => Diagnostics?.Write(kind, new() { Local = LocalId, Peer = peer, Target = CurrentTarget, Session = _epoch,
            Generation = RouteGeneration, Layout = Layout?.Version ?? 0, Elapsed = elapsed,
            Flags = (Preferences.Host ? 1 : 0) | (Sharing ? 2 : 0) | (Receiving ? 4 : 0) | (Preferences.Keyboard ? 8 : 0) |
                (Preferences.ClipboardContent ? 16 : 0) | (Preferences.ClipboardFiles ? 32 : 0) }, reason, error);
    public FlyingMousePreferences Preferences => _store.Preferences;
    public IReadOnlyList<FlyingMouseTrust> Trusted => _store.State.Peers.ToArray();
    public IReadOnlyList<FlyingMouseCandidate> Candidates => _candidates.Values.OrderBy(c => c.Name).ToArray();
    public SignedLayout? Layout => _store.State.Layout;
    public string LocalId => _identity?.Fingerprint ?? "";
    public string CurrentTarget { get; private set; } = "";
    public string Status { get; private set; } = "未启用";
    public string ClipboardStatus { get; internal set; } = "剪贴板未共享";
    internal Action? DeliverClipboardFiles { get; set; }
    internal Func<bool>? TryPasteClipboardFiles { get; set; }
    internal FlyingMouseClipboardCache? ClipboardCache { get; set; }
    internal FlyingMouseClipboardCache? DragCache { get; set; }

    internal void ConfigureCaches()
    {
        ConfigureCache(ClipboardCache, "clipboard");
        ConfigureCache(DragCache, "drag");
    }

    private void ConfigureCache(FlyingMouseClipboardCache? cache, string name)
    {
        if (cache is null) return;
        static string ManagedRoot(string directory, string kind) => System.IO.Path.Combine(directory, "TYPouch-FlyingMouse", kind);
        string root = string.IsNullOrWhiteSpace(Preferences.CacheDirectory)
            ? cache.DefaultRoot : ManagedRoot(Preferences.CacheDirectory, name);
        cache.SetRoot(root, (Preferences.PreviousCacheDirectories ?? []).Select(directory => ManagedRoot(directory, name)));
    }

    internal void SetCacheDirectory(string directory)
    {
        string old = Preferences.CacheDirectory;
        if (string.Equals(old, directory, StringComparison.OrdinalIgnoreCase)) return;
        string[] previous = Preferences.PreviousCacheDirectories ?? [];
        Preferences.CacheDirectory = directory;
        Preferences.PreviousCacheDirectories = string.IsNullOrEmpty(old) ? previous : [.. previous.Append(old).Distinct(StringComparer.OrdinalIgnoreCase)];
        try { _store.SavePreferences(); }
        catch
        {
            Preferences.CacheDirectory = old;
            Preferences.PreviousCacheDirectories = previous;
            throw;
        }
        ConfigureCaches();
    }
    public event Action? ClipboardStatusChanged;
    internal void UpdateClipboardStatus(string status) { ClipboardStatus = status; ClipboardStatusChanged?.Invoke(); }
    public bool Enabled => _networkStop is not null;
    internal object? ConnectionSession => _networkStop;
    internal object? TransportSession => _transportStop;
    internal bool DragTransferAllowed => !_automaticHold;
    public bool Sharing { get; private set; }
    public bool GroupSharing { get; private set; }
    public bool Receiving { get { lock (InputGate) return CurrentTarget == LocalId && _lease?.IsLive(Environment.TickCount64) == true; } }
    public long RouteGeneration { get; private set; }
    public bool Switching => _switching || _settingsHolding || _groupSwitching;
    public bool MemberPaused { get; private set; }
    public bool IndicatorVisible
    {
        get
        {
            if (!Preferences.ShowControlIndicator || !Enabled) return false;
            // The indicator must be able to expire while UI or native release work is busy.
            var presence = Volatile.Read(ref _controlPresence);
            var receiver = Volatile.Read(ref _receiveRoute);
            return Preferences.Host ? presence.Sharing && !presence.Switching && presence.Target == LocalId
                : receiver?.Lease.IsLive(Environment.TickCount64) == true;
        }
    }
    public bool LayoutReady => _store.State.LayoutEffective && _store.State.Pending is null && Layout is not null &&
        Layout.Devices.Any(d => d.Fingerprint == LocalId) &&
        (!Preferences.Host || Layout.ActiveGroup == ActiveGroup && Layout.Devices.Select(d => d.Fingerprint).SequenceEqual(ActiveOrder)) &&
        (!Preferences.Host || Layout.Devices.Where(d => d.Fingerprint != LocalId).All(d => _peers.TryGetValue(d.Fingerprint, out var p) && p.ReadyDigest == Layout.Digest));
    public event Action? Changed;
    public event Action? RouteChanged;
    public event Action? ReleaseInput;
    public event Action<double, GestureDirection>? EnterTarget;
    public event Action<ControlInput>? InjectInput;
    internal event Action<string, string, JsonElement>? ClipboardMessage;
    internal Func<string, CancellationToken, Task<ClipboardPreparation?>>? PrepareClipboardHandoff;
    internal event Action<string, string, JsonElement>? DragMessage;
    internal volatile bool DragSourceArmed, DragInProgress, DragDropPending;
    internal Func<Task<bool>>? PrepareDragSwitch;
    internal Func<Guid, int, int, Task>? CommitDragDrop;
    internal Guid DragId;
    internal Func<bool>? InputLeftHeld;
    internal Action? CancelDrag;
    internal Action? RestoreDragButton;
    internal volatile bool DragCancellationRequested;
    internal Action<string, JsonElement>? CaptureDragDrop;
    internal Func<bool>? InputDragNeutral;
    internal Guid InputEpoch => _epoch;
    internal long InputSequence => Interlocked.Read(ref _inputSequence);
    internal void DragNotice(string message) { Status = message; Notify(); }
    internal FlyingMouseIdentity? Identity => _identity;
    internal FlyingMouseAdapter? Adapter => _adapter;
    internal string[] ClipboardPeers => _peers.Keys.Where(id => Preferences.Host ? ActiveMember(id) : ActiveMember(LocalId)).ToArray();
    internal IPAddress? ClipboardAddress(string id) => _peers.GetValueOrDefault(id)?.Channel.PeerAddress;
    internal Task SendClipboardAsync<T>(string id, string kind, T body, CancellationToken token) =>
        _peers.TryGetValue(id, out var peer) ? peer.Channel.SendAsync(kind, body, token) : throw new IOException("剪贴板目标已断线。");
    public Func<double>? PointerHeight { get; set; }
    public Func<bool>? InputReady { get; set; }
    public Func<bool>? InputNeutral { get; set; }
    internal Func<bool>? InputEdgeNeutral { get; set; }
    internal Func<bool>? InputAvailable { get; set; }
    internal Func<CancellationToken, Task<bool>>? RefreshMouseHookBeforeGrant { get; set; }
    public double CurrentHeight => _peers.TryGetValue(CurrentTarget, out var p) ? Volatile.Read(ref p.Height) : PointerHeight?.Invoke() ?? .5;
    public Func<FlyingMousePairPrompt, CancellationToken, Task<bool>>? ConfirmPairingAsync { get; set; }

    public FlyingMouseController(Dispatcher dispatcher, string configDirectory)
    {
        _ui = dispatcher; _store = new(configDirectory); _appliedKeyboard = Preferences.Keyboard;
        OnlineDiagnostics = new(this, dispatcher);
        // Old custom bindings yield their newly reserved group keys to fixed shortcuts.
        bool migrated = false;
        if (FlyingMouseInput.ReservedGroupShortcut(Preferences.SwitchLeftShortcut)) { Preferences.SwitchLeftShortcut = "Ctrl+Alt+Left"; migrated = true; }
        if (FlyingMouseInput.ReservedGroupShortcut(Preferences.SwitchRightShortcut)) { Preferences.SwitchRightShortcut = "Ctrl+Alt+Right"; migrated = true; }
        if (migrated)
        {
            if (Preferences.SwitchLeftShortcut == Preferences.SwitchRightShortcut)
            { Preferences.SwitchLeftShortcut = "Ctrl+Alt+Left"; Preferences.SwitchRightShortcut = "Ctrl+Alt+Right"; }
            _store.SavePreferences();
        }
        _heartbeat = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Send, (_, _) => Tick(), _ui);
        _heartbeat.Stop();
    }
    public bool IsOnline(string id) => id == LocalId || _peers.ContainsKey(id);
    public string ConnectionState(string id) => !Enabled ? "未连接" : !IsOnline(id) ? "离线" :
        _peers.TryGetValue(id, out var peer) && peer.Paused ? "已连接 · 等待输入就绪" : "已连接";
    public string DeviceName(string id) => id == LocalId ? Environment.MachineName + "（本机）" :
        Trusted.FirstOrDefault(p => p.Fingerprint == id)?.Name ?? Layout?.Devices.FirstOrDefault(p => p.Fingerprint == id)?.Name ??
        Layout?.Groups?.SelectMany(g => g.Devices).FirstOrDefault(p => p.Fingerprint == id)?.Name ?? "未连接";
    public string DeviceLabel(string id)
    {
        if (string.IsNullOrEmpty(id)) return "等待连接";
        string? host = Preferences.Host ? LocalId : Layout?.Host ?? Trusted.FirstOrDefault()?.Fingerprint;
        if (id == host) return "主机" + (id == LocalId ? "（本机）" : "");
        // Canonical identity order keeps slave numbers unchanged when cards move.
        var members = (Layout?.Groups?.SelectMany(g => g.Devices).Select(d => d.Fingerprint) ?? Layout?.Devices.Select(d => d.Fingerprint) ?? Trusted.Select(t => t.Fingerprint).Append(LocalId))
            .Concat(Preferences.Host ? Trusted.Select(t => t.Fingerprint) : []).Where(p => p != host && p.Length > 0)
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        int number = Array.IndexOf(members, id) + 1;
        return "从机" + (number > 0 && Layout is not null ? number.ToString() : "") + (id == LocalId ? "（本机）" : "");
    }
    private void Notify() { PublishInputRoute(); Changed?.Invoke(); ScheduleAutomaticSharing(); }
    private void ScheduleAutomaticSharing()
    {
        if (!Enabled || _discovery is null || !Preferences.Host || _automaticHold || _automaticQueued || _automaticRunning || _groupSwitching || _disposed) return;
        _automaticQueued = true;
        _ui.BeginInvoke(async () =>
        {
            _automaticQueued = false;
            await ReconcileSharingAsync();
        });
    }
    private async Task ReconcileSharingAsync()
    {
        if (!Enabled || _discovery is null || !Preferences.Host || _automaticHold || _automaticRunning || _disposed || InputBlocked) return;
        var transport = _transportStop;
        _automaticRunning = true;
        try
        {
            EnsureHostGroups();
            var proposed = _store.State.Pending ?? Layout;
            if (proposed is null || proposed.ActiveGroup != ActiveGroup || !proposed.Devices.Select(p => p.Fingerprint).SequenceEqual(ActiveOrder))
            {
                await PublishLayoutAsync(ActiveOrder);
            }
            if (_store.State.Pending is null && _store.State.LayoutEffective && Layout is { } activeLayout &&
                Environment.TickCount64 >= _nextLayoutResync)
            {
                var missing = _peers.Where(p => ActiveMember(p.Key) && p.Value.ReadyDigest != activeLayout.Digest)
                    .Select(p => p.Value).ToArray();
                if (missing.Length > 0)
                {
                    _nextLayoutResync = Environment.TickCount64 + 2000;
                    foreach (var peer in missing)
                    {
                        try
                        {
                            await peer.Channel.SendAsync("layout-sync", activeLayout, _networkStop!.Token);
                            Log(FlyingMouseEvent.LayoutResyncSent, peer.Channel.PeerFingerprint);
                        }
                        catch (Exception error) when (Expected(error))
                        {
                            Log(FlyingMouseEvent.NetworkFailed, peer.Channel.PeerFingerprint, error: error);
                        }
                    }
                }
            }
            if (ReferenceEquals(transport, _transportStop) && !_automaticHold && !Sharing && Enabled && Trusted.Count > 0 && LayoutReady &&
                _peers.Where(p => ActiveMember(p.Key)).All(p => !p.Value.Paused) && InputReady?.Invoke() == true && InputNeutral?.Invoke() == true && InputAvailable?.Invoke() != false && !InputBlocked)
                await BeginSharingAsync();
        }
        catch (Exception e) when (Expected(e))
        {
            Log(FlyingMouseEvent.SwitchFailed, error: e);
            if (Enabled && ReferenceEquals(_transportStop, transport) && !_automaticHold) RecoverInput("正在恢复连接", FlyingMouseReason.RouteFailed);
        }
        finally { _automaticRunning = false; }
    }
    public void InputBecameReady() => ScheduleAutomaticSharing();
    public async Task ResumeSharingAsync()
    {
        if (!Enabled || InputReady?.Invoke() != true) throw new InvalidOperationException("请等待输入组件就绪；必要时关闭并重新启用飞鼠。");
        _automaticHold = false;
        if (!Preferences.Host) ResumeMember();
        else await ReconcileSharingAsync();
    }
    public async Task ApplySettingsAsync()
    {
        _settingsPending = true;
        if (_settingsApplying) { _store.SavePreferences(); return; }
        _settingsApplying = true;
        var session = _networkStop;
        // Only a pending switch needs a handoff hold; ordinary saves keep input flowing.
        if (_switching) { _settingsHolding = true; NotifyRouteChanged(); }
        long generation = -1;
        try
        {
            while (_settingsPending)
            {
                _settingsPending = false;
                if (generation < 0 && _switching)
                { await Task.Delay(10); _settingsPending = true; continue; }
                bool keyboard = Preferences.Keyboard, changed = _appliedKeyboard != keyboard;
                bool renew = changed && Preferences.Host && Sharing && CurrentTarget != LocalId && Layout is not null;
                lock (InputGate)
                {
                    if (changed && !keyboard) ReleaseInput?.Invoke();
                    // Hold the sender until the latest permission has been acknowledged.
                    if (renew && generation < 0) { _switching = true; RouteGeneration++; generation = RouteGeneration; NotifyRouteChanged(); }
                }
                SavePreferences();
                if (renew && _peers.TryGetValue(CurrentTarget, out var peer))
                {
                    _epoch = Guid.NewGuid(); _inputSequence = 0;
                    peer.GrantAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await peer.Channel.SendAsync("grant", new ControlGrant(_epoch, Layout!.Digest, CurrentTarget, keyboard, CurrentHeight, GestureDirection.None, Preferences.AutomaticEdgeSwitch, Preferences.EdgeSwitchThreshold), _networkStop!.Token);
                    await peer.GrantAck.Task.WaitAsync(TimeSpan.FromSeconds(2), _networkStop.Token);
                    if (!Sharing || generation != RouteGeneration || InputBlocked) break;
                }
                _appliedKeyboard = keyboard;
                if (keyboard != Preferences.Keyboard) _settingsPending = true;
            }
        }
        catch (Exception e) when (Expected(e))
        {
            Log(FlyingMouseEvent.InputFailed, error: e);
            if (Enabled && ReferenceEquals(_networkStop, session) && generation == RouteGeneration)
                RecoverInput("权限正在重新同步", FlyingMouseReason.PermissionChanged);
        }
        finally
        {
            lock (InputGate)
            {
                _settingsApplying = false;
                _settingsHolding = false;
                if (generation >= 0)
                {
                    _switching = false;
                    if (ReferenceEquals(_networkStop, session) && generation == RouteGeneration && !InputBlocked) RouteGeneration++;
                }
                NotifyRouteChanged(); Notify();
            }
        }
    }
    public void SavePreferences() { _store.SavePreferences(); Log(FlyingMouseEvent.Preferences); Notify(); }
    public Task StartAsync() => StartAsync(afterInstall: false);

    internal async Task StartAsync(bool afterInstall)
    {
        if (Enabled || _disposed) return;
        try
        {
            _identity ??= new(_store.DirectoryPath);
            lock (InputGate)
            {
                // Disposal seals the old generation; a new session must publish a fresh one.
                BlockInput(); RouteGeneration++; _lease = null;
                _networkStop = new(); CurrentTarget = LocalId; MemberPaused = false; _automaticHold = false; _recovering = false;
                NotifyRouteChanged();
            }
            if (Preferences.Host && _store.State.Layout is null)
            {
                using var key = _identity.Certificate.GetECDsaPrivateKey()!;
                _store.State.Layout = SignedLayout.Create(Guid.NewGuid(), 1, LocalId, [new(LocalId, Environment.MachineName)], key);
                _store.State.LastLayoutVersion = Math.Max(1, _store.State.LastLayoutVersion);
                _store.State.LayoutEffective = true; _store.SaveState();
            }
            // Recover by preparing the same signed version, including after partial commit.
            _publication = Preferences.Host && _store.State.Pending is { } pending ? new(pending) : null;
            if (_publication?.CanCommit == true && _store.State.Pending is { } localOnly)
            {
                _publication.MarkCommitSent(); _store.State.Layout = localOnly; _store.State.Pending = null;
                _store.State.LayoutEffective = true; _store.State.LastLayoutVersion = Math.Max(_store.State.LastLayoutVersion, localOnly.Version); _store.SaveState();
            }
            Preferences.Enabled = true; _store.SavePreferences();
            Status = "已启用 · 正在检查网络";
            Log(FlyingMouseEvent.Started); _heartbeat.Start(); Notify();
            // Recover an existing administrator input binding before the peer needs its first grant.
            _verifyAdministratorInputAfterInstall = afterInstall && !Preferences.Host;
            if (_verifyAdministratorInputAfterInstall && LayoutReady && Layout?.Host is { } host)
                _ = EnrollAdministratorInputForPairAsync(host);
            await CheckNetworkAsync(true);
        }
        catch (Exception e) { Log(FlyingMouseEvent.Stopped, error: e); Stop(); throw; }
    }
    public void Stop()
    {
        OnlineDiagnostics.Reset();
        if (Enabled) Log(FlyingMouseEvent.Stopped);
        _heartbeat.Stop(); _networkStop?.Cancel(); StopTransport("已停止共享");
        _networkStop = null; Status = "未启用"; Notify();
    }
    public void Disable()
    { Stop(); Preferences.Enabled = false; _store.SavePreferences(); }
    public void Disconnect()
    { Disable(); Status = "已断开连接 · 配对保留，启用飞鼠即可重连"; Notify(); }

    private void OnDiscovered(FlyingMouseCandidate candidate)
    {
        if (!Enabled || _transportStop is null) return;
        if (_candidates.Count >= 64 && !_candidates.ContainsKey(candidate.Fingerprint)) return;
        _candidates[candidate.Fingerprint] = candidate; Notify();
        if (Preferences.Host && candidate.Role == "Member" && Trusted.Any(t => t.Fingerprint == candidate.Fingerprint) &&
            !_peers.ContainsKey(candidate.Fingerprint) && !_connecting.Contains(candidate.Fingerprint))
            _ = ConnectSafelyAsync(candidate);
    }
    private async Task ConnectSafelyAsync(FlyingMouseCandidate candidate)
    {
        var transport = _transportStop;
        try { await PairAsync(candidate); }
        catch (Exception e) when (Expected(e))
        {
            if (!ReferenceEquals(transport, _transportStop)) return;
            Log(FlyingMouseEvent.PairFailed, candidate.Fingerprint, error: e); Status = "连接失败 · 正在重试：" + e.Message; Notify();
        }
    }
    public async Task PairAsync(FlyingMouseCandidate candidate)
    {
        if (!Enabled || !Preferences.Host || candidate.Role != "Member" || _adapter?.Contains(candidate.Address) != true ||
            _peers.ContainsKey(candidate.Fingerprint) || !_connecting.Add(candidate.Fingerprint)) return;
        var transport = _transportStop;
        if (transport is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(transport.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        Log(FlyingMouseEvent.PairRequested, candidate.Fingerprint);
        try
        {
            var socket = new TcpClient(new IPEndPoint(_adapter.Address, 0));
            FlyingMouseChannel? channel = null;
            try
            {
                await socket.ConnectAsync(candidate.Address, FlyingMouseNetwork.ControlPort, deadline.Token);
                channel = await FlyingMouseChannel.ConnectAsync(socket, _identity!, "Host", deadline.Token);
                if (channel.PeerFingerprint != candidate.Fingerprint) throw new AuthenticationException("发现身份与连接证书不一致。");
                await AuthorizeAsync(channel, deadline.Token);
            }
            catch (Exception e) { Log(FlyingMouseEvent.PairFailed, candidate.Fingerprint, error: e); if (channel is null) socket.Dispose(); else channel.Dispose(); throw; }
        }
        finally { if (ReferenceEquals(_transportStop, transport)) _connecting.Remove(candidate.Fingerprint); }
    }
    private async Task AcceptAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(token);
                Interlocked.Increment(ref _handshakes);
                if (_adapter?.Contains(((IPEndPoint)socket.Client.RemoteEndPoint!).Address) != true || _handshakes > 3)
                { Interlocked.Decrement(ref _handshakes); socket.Dispose(); continue; }
                _ = AcceptOneAsync(socket, token);
            }
        }
        catch (Exception e) when (Expected(e))
        { if (!token.IsCancellationRequested) await _ui.InvokeAsync(() => { if (!token.IsCancellationRequested) NetworkInterrupted("监听中断 · 正在自动重连", e); }); }
    }
    private async Task AcceptOneAsync(TcpClient socket, CancellationToken token)
    {
        FlyingMouseChannel? channel = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(65));
        try
        {
            channel = await FlyingMouseChannel.AcceptAsync(socket, _identity!, "Member", deadline.Token);
            await (await _ui.InvokeAsync(() => AuthorizeAsync(channel, deadline.Token)));
        }
        catch (Exception e) when (Expected(e))
        {
            Log(FlyingMouseEvent.PairFailed, channel?.PeerFingerprint ?? "", error: e);
            channel?.Dispose(); socket.Dispose();
            if (!token.IsCancellationRequested) await _ui.InvokeAsync(() => { Status = "连接未获授权或已中断"; Notify(); });
        }
        finally { Interlocked.Decrement(ref _handshakes); }
    }
    private async Task AuthorizeAsync(FlyingMouseChannel channel, CancellationToken token)
    {
        if (_pairing || _peers.ContainsKey(channel.PeerFingerprint) || (!Preferences.Host && _peers.Count > 0) ||
            (!Preferences.Host && Trusted.Any(t => t.Fingerprint != channel.PeerFingerprint))) throw new AuthenticationException("本机已有主机，请先撤销旧配对。");
        _pairing = true;
        try
        {
            bool known = Trusted.Any(t => t.Fingerprint == channel.PeerFingerprint);
            await channel.SendAsync("trust-status", new { Known = known }, token);
            var status = await channel.ReceiveAsync(token);
            if (status.Kind != "trust-status") throw new InvalidDataException("配对消息无效。");
            bool remoteKnown = status.Body.GetProperty("Known").GetBoolean();
            bool allow = known && remoteKnown && (Preferences.Host || !Preferences.ConfirmEachConnection);
            if (!allow && ConfirmPairingAsync is { } confirm)
            {
                Status = "等待双端核对验证码并明确授权"; Notify();
                allow = await confirm(new(channel.PeerName, channel.PeerFingerprint, channel.ComparisonCode, Preferences.Host, known && remoteKnown), token);
            }
            await channel.SendAsync("pair-decision", new { Allow = allow }, token);
            var decision = await channel.ReceiveAsync(token);
            token.ThrowIfCancellationRequested();
            if (decision.Kind != "pair-decision" || !allow || !decision.Body.GetProperty("Allow").GetBoolean()) throw new AuthenticationException("配对被拒绝。");
            if (!known)
            {
                if (Trusted.Count >= (Preferences.Host ? 28 : 1)) throw new AuthenticationException("已达到设备数量上限。");
                _store.State.Peers.Add(new(channel.PeerFingerprint, channel.PeerName, channel.PeerCertificate));
                try { if (Preferences.Host) AssignNewMember(channel.PeerFingerprint); _store.SaveState(); } catch { _store.State.Peers.RemoveAll(p => p.Fingerprint == channel.PeerFingerprint); throw; }
            }
            await channel.SendAsync("trust-saved", new { Saved = true }, token);
            if ((await channel.ReceiveAsync(token)).Kind != "trust-saved") throw new AuthenticationException("对端未保存信任。");
            token.ThrowIfCancellationRequested();
            var peer = new FlyingMousePeer(channel); _peers.Add(channel.PeerFingerprint, peer);
            Log(FlyingMouseEvent.PairAccepted, channel.PeerFingerprint); Log(FlyingMouseEvent.Connected, channel.PeerFingerprint);
            _ = ReadPeerAsync(peer, _transportStop!.Token);
            Status = "已配对 · 正在自动同步布局"; Notify();
            if (!Preferences.Host && MemberPaused) await channel.SendAsync("member-pause", new { }, token);
            if (Preferences.Host && _store.State.Pending is { } pending)
                await channel.SendAsync("layout-prepare", pending, token);
            else if (Preferences.Host && Layout is not null && _store.State.LayoutEffective)
                await channel.SendAsync("layout-sync", Layout, token);
        }
        finally { _pairing = false; }
    }
    private async Task ReadPeerAsync(FlyingMousePeer peer, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var heartbeat = HeartbeatPeerAsync(peer, lifetime.Token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var frame = await peer.Channel.ReceiveAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (HandleFastFrame(peer, frame)) continue;
                if (frame.Kind is "clipboard-state" or "clipboard-offer" or "clipboard-fetch" or "clipboard-prepare" or "clipboard-prepare-cancel" or "clipboard-shell-files" or "clipboard-paste" or "clipboard-paste-end")
                {
                    if (Interlocked.Increment(ref peer.PendingUi) > 32) throw new InvalidDataException("控制通知队列已满。");
                    _ = DispatchPeerFrameAsync(peer, frame, lifetime.Token);
                    continue;
                }
                long revision;
                lock (InputGate) revision = _authorityRevision;
                await (await _ui.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (InputGate)
                    {
                        // A queued grant belongs to the authority observed before dispatch.
                        if (frame.Kind == "grant" && revision != _authorityRevision)
                            throw new AuthenticationException("排队的控制授权已撤销。");
                    }
                    return HandleAsync(peer, frame, token);
                })).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (Expected(e)) { Log(FlyingMouseEvent.Disconnected, peer.Channel.PeerFingerprint, error: e); }
        finally
        {
            lifetime.Cancel();
            BlockPeerInput(peer);
            peer.Channel.Dispose();
            await heartbeat.ConfigureAwait(false);
            await _ui.InvokeAsync(() =>
            {
                if (_peers.GetValueOrDefault(peer.Channel.PeerFingerprint) != peer) return;
                _peers.Remove(peer.Channel.PeerFingerprint);
                if (!Preferences.Host || ActiveMember(peer.Channel.PeerFingerprint)) Suspend("电脑已断线 · 等待自动重连", diagnosticReason: FlyingMouseReason.Network, allowAutomaticResume: true);
                Notify();
            });
        }
    }
    private async Task DispatchPeerFrameAsync(FlyingMousePeer peer, FlyingMouseFrame frame, CancellationToken token)
    {
        try
        {
            await (await _ui.InvokeAsync(() => token.IsCancellationRequested ? Task.CompletedTask : HandleAsync(peer, frame, token))).ConfigureAwait(false);
        }
        catch (Exception e) when (Expected(e))
        { BlockPeerInput(peer); peer.Channel.Dispose(); }
        finally { Interlocked.Decrement(ref peer.PendingUi); }
    }
    private async Task HeartbeatPeerAsync(FlyingMousePeer peer, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                await peer.Channel.SendAsync("heartbeat", new { Height = PointerHeight?.Invoke() ?? .5,
                    Control = Preferences.Host ? Volatile.Read(ref _controlPresence) : null,
                     PointerProgress = Preferences.Host ? null : GetPointerProgress(peer),
                    AutomaticEdgeSwitch = Preferences.Host && Preferences.AutomaticEdgeSwitch,
                    EdgeSwitchThreshold = Math.Clamp(Preferences.EdgeSwitchThreshold, 10, 300) }, token).ConfigureAwait(false);
                if (Volatile.Read(ref peer.AdministratorSender) is not null)
                    await peer.Channel.SendAdministratorPulseAsync(() => CreateAdministratorPulse(peer, false), token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (Expected(e))
        { if (!token.IsCancellationRequested) { BlockPeerInput(peer); peer.Channel.Dispose(); } }
    }
    private async Task HandleAsync(FlyingMousePeer peer, FlyingMouseFrame frame, CancellationToken token)
    {
        string id = peer.Channel.PeerFingerprint;
        if (!_peers.TryGetValue(id, out var current) || current != peer || !Trusted.Any(t => t.Fingerprint == id)) throw new AuthenticationException("配对已撤销。");
        if (HandleFastFrame(peer, frame)) return;
        Interlocked.Exchange(ref peer.Seen, Environment.TickCount64);
        switch (frame.Kind)
        {
            case "edge-switch":
                var edge = frame.Body.Deserialize<EdgeSwitchRequest>() ?? throw new InvalidDataException();
                if (!Preferences.Host) throw new AuthenticationException("从机不能处理边沿切换请求。");
                // Return to the reader before switching: release/grant ACKs arrive on this channel.
                _ = _ui.BeginInvoke(async () =>
                {
                    if (_peers.GetValueOrDefault(id) != peer)
                    { Log(FlyingMouseEvent.EdgeSwitchRejected, id, FlyingMouseReason.Stale); return; }
                    if (!Preferences.AutomaticEdgeSwitch || !Sharing || Switching)
                    { Log(FlyingMouseEvent.EdgeSwitchRejected, id, FlyingMouseReason.NotReady); return; }
                    if (CurrentTarget != id || edge.Target != id || edge.Epoch != _epoch || edge.Digest != Layout?.Digest)
                    { Log(FlyingMouseEvent.EdgeSwitchRejected, id, FlyingMouseReason.Stale); return; }
                    if (edge.Direction is not (GestureDirection.Left or GestureDirection.Right) || !double.IsFinite(edge.Height))
                    { Log(FlyingMouseEvent.EdgeSwitchRejected, id, FlyingMouseReason.Boundary); return; }
                    Log(FlyingMouseEvent.EdgeSwitchRequested, id);
                    await SwitchAsync(edge.Direction, Math.Clamp(edge.Height, 0, 1), true);
                });
                return;
            case "clipboard-state": case "clipboard-offer": case "clipboard-fetch": case "clipboard-prepare": case "clipboard-prepare-cancel": case "clipboard-shell-files": case "clipboard-paste": case "clipboard-paste-end":
                if (!LayoutReady || (Preferences.Host ? !ActiveMember(id) : !ActiveMember(LocalId))) return;
                ClipboardMessage?.Invoke(id, frame.Kind, frame.Body); return;
            case "drag-arm": case "drag-disarm": case "drag-activate": case "drag-ready": case "drag-resolve":
            case "drag-destination": case "drag-fetch": case "drag-cancel": case "drag-finished": case "drag-state": case "drag-receive":
            case "drag-native-request": case "drag-native-finished":
                if (!LayoutReady || (Preferences.Host ? !ActiveMember(id) : !ActiveMember(LocalId))) return;
                DragMessage?.Invoke(id, frame.Kind, frame.Body); return;
            case "layout-sync": case "layout-prepare": case "layout-commit": case "layout-effective":
                if (Preferences.Host) throw new AuthenticationException("成员无权发布布局。");
                var incoming = frame.Body.Deserialize<SignedLayout>() ?? throw new InvalidDataException();
                ValidateLayout(incoming, id, peer.Channel.PeerCertificate);
                Log(FlyingMouseEvent.LayoutReceived, id);
                Suspend("布局同步中", false, FlyingMouseReason.LayoutChanged, true);
                if (frame.Kind == "layout-prepare")
                {
                    _store.State.Pending = incoming; _store.SaveState();
                    await peer.Channel.SendAsync("layout-prepared", new LayoutAck(incoming.Version, incoming.Digest), token);
                }
                else
                {
                    if (frame.Kind != "layout-sync" && _store.State.Pending?.Digest != incoming.Digest && Layout?.Digest != incoming.Digest) throw new InvalidDataException("缺少待提交布局。");
                    _store.State.Layout = incoming; _store.State.LayoutEffective = frame.Kind != "layout-commit";
                    if (_store.State.LayoutEffective) _store.State.Pending = null;
                    _store.SaveState();
                    await peer.Channel.SendAsync(frame.Kind == "layout-commit" ? "layout-committed" : "layout-ready", new LayoutAck(incoming.Version, incoming.Digest), token);
                }
                Status = _store.State.LayoutEffective ? "布局已同步 · 等待主机切换" : "布局待同步";
                Notify();
                if (LayoutReady) _ = EnrollAdministratorInputForPairAsync(id);
                return;
            case "layout-prepared": case "layout-committed": case "layout-ready":
                if (!Preferences.Host) throw new AuthenticationException("成员不接受布局确认。");
                var ack = frame.Body.Deserialize<LayoutAck>() ?? throw new InvalidDataException();
                Log(FlyingMouseEvent.LayoutAcknowledged, id);
                if (frame.Kind == "layout-ready")
                {
                    if (Layout is { } active && ack.Version < active.Version) return;
                    if (Layout?.Version != ack.Version || Layout.Digest != ack.Digest) throw new InvalidDataException("布局确认版本无效。");
                    peer.ReadyDigest = ack.Digest; Status = LayoutReady ? "布局已同步 · 正在连接" : "布局待同步"; Notify(); return;
                }
                if (_publication is null || _store.State.Pending is null || !_publication.Acknowledge(id, ack.Version, ack.Digest, frame.Kind == "layout-committed")) return;
                if (frame.Kind == "layout-prepared" && _publication.CanCommit)
                {
                    _publication.MarkCommitSent(); await BroadcastLayoutAsync("layout-commit", _store.State.Pending, token);
                }
                if (frame.Kind == "layout-committed" && _publication.IsEffective)
                {
                    _store.State.Layout = _store.State.Pending; _store.State.Pending = null; _store.State.LayoutEffective = true; _store.SaveState();
                    await BroadcastLayoutAsync("layout-effective", Layout!, token); Status = "布局已提交 · 等待成员就绪"; Notify();
                }
                return;
            case "grant":
                Guid? administratorChallenge;
                var grant = frame.Body.Deserialize<ControlGrant>() ?? throw new InvalidDataException();
                lock (InputGate)
                {
                if (Preferences.Host || MemberPaused || InputBlocked || InputReady?.Invoke() != true || InputAvailable?.Invoke() == false || !LayoutReady || Layout?.Host != id) throw new AuthenticationException("本机未允许输入。");
                if (grant.Digest != Layout.Digest || grant.Target != LocalId || grant.Epoch == Guid.Empty || !double.IsFinite(grant.Height)) throw new AuthenticationException("控制权版本或目标无效。");
                long revision = _authorityRevision + 1;
                BlockInput();
                if (_authorityRevision != revision) throw new InvalidOperationException("控制授权已撤销。");
                // Install the marker before this grant accepts any forwarded paste.
                if (grant.Clipboard is { } clipboardMarker)
                    ClipboardMessage?.Invoke(id, "clipboard-prepare", JsonSerializer.SerializeToElement(clipboardMarker));
                _epoch = grant.Epoch;
                _administratorRelay = FlyingMouseAdministratorRelay.Connect(LocalId, id, out var administratorFailure);
                if (administratorFailure is not null)
                    Log(FlyingMouseEvent.AdministratorPipeConnectFailed, id, error: administratorFailure);
                if (_administratorRelay is not null)
                    Log(FlyingMouseEvent.AdministratorPipeConnected, id);
                administratorChallenge = _administratorRelay?.Challenge;
                ApplyHostEdgeSettings(grant.AutomaticEdgeSwitch, grant.EdgeSwitchThreshold, id, fromGrant: true);
                _lease = new(id, LocalId, Layout.GroupId, Layout.Version, Layout.Digest, grant.Epoch, Environment.TickCount64, grant.Keyboard);
                // Permission renewal keeps the current pointer position.
                if (grant.Direction != GestureDirection.None) EnterTarget?.Invoke(Math.Clamp(grant.Height, 0, 1), grant.Direction);
                if (_authorityRevision != revision) { _lease.Revoke(); throw new InvalidOperationException("控制授权已撤销。"); }
                CurrentTarget = LocalId; Status = RemoteInputPermissionRestricted ? "管理员窗口限制远端输入 · 保留当前控制目标" : "主机已切到本机 · 等待键鼠输入"; RouteGeneration++; NotifyRouteChanged(); Notify();
                Log(FlyingMouseEvent.ControlGranted, id);
                }
                await peer.Channel.SendAsync("grant-ack", new { Epoch = _epoch, ConfirmsPointerProgress = true,
                    AdministratorChallenge = administratorChallenge }, token); return;
            case "grant-ack":
                if (Preferences.Host && frame.Body.GetProperty("Epoch").GetGuid() == _epoch)
                {
                    peer.ConfirmsPointerProgress = frame.Body.TryGetProperty("ConfirmsPointerProgress", out var progress) && progress.ValueKind == JsonValueKind.True;
                    if (peer.GrantAck is { Task.IsCompleted: false } &&
                        frame.Body.TryGetProperty("AdministratorChallenge", out var challenge) &&
                        challenge.ValueKind == JsonValueKind.String && challenge.TryGetGuid(out var nonce) && nonce != Guid.Empty)
                    {
                        Volatile.Write(ref peer.AdministratorSender, new(nonce, _epoch));
                        await peer.Channel.SendAdministratorPulseAsync(() => CreateAdministratorPulse(peer, true), token);
                    }
                    peer.GrantAck?.TrySetResult(true);
                    Log(FlyingMouseEvent.GrantAcknowledged, id);
                }
                return;
            case "target":
                if (Preferences.Host) throw new AuthenticationException("成员不能指定控制目标。");
                string target = frame.Body.GetProperty("Target").GetString() ?? "";
                if (!LayoutReady || Layout?.Devices.Any(d => d.Fingerprint == target) != true) throw new AuthenticationException("目标不属于已生效布局。");
                lock (InputGate)
                {
                    // A target announcement also retires any missed release from an old visit.
                    if (target != LocalId && _lease is not null) { BlockInput(); _lease = null; RouteGeneration++; }
                    CurrentTarget = target; GroupSharing = LayoutReady && !MemberPaused;
                    if (!Receiving) Status = "飞鼠已连接 · 当前控制：" + DeviceTitle(target);
                    NotifyRouteChanged(); Notify();
                }
                return;
            case "release":
                bool automaticRelease = frame.Body.TryGetProperty("Automatic", out var automatic) && automatic.ValueKind == JsonValueKind.True;
                if (automaticRelease && InputEdgeNeutral?.Invoke() != true && !(DragSourceArmed && InputDragNeutral?.Invoke() == true))
                {
                    // The sender retired its old generation; clear downs whose queued ups were retired too.
                    Log(FlyingMouseEvent.EdgeReleaseDeferred, id, FlyingMouseReason.LocalInput);
                    ReleaseInput?.Invoke();
                    await peer.Channel.SendAsync("release-ack", new { Epoch = frame.Body.GetProperty("Epoch").GetGuid(), Accepted = false }, token); return;
                }
                lock (InputGate) { BlockInput(); _lease = null; RouteGeneration++; NotifyRouteChanged(); Notify(); }
                var clipboard = frame.Body.TryGetProperty("PrepareClipboard", out var prepareClipboard)
                    && prepareClipboard.ValueKind == JsonValueKind.True && PrepareClipboardHandoff is { } prepare
                    ? await prepare(id, token) : null;
                await peer.Channel.SendAsync("release-ack", new { Epoch = frame.Body.GetProperty("Epoch").GetGuid(), Clipboard = clipboard }, token); return;
            case "release-ack":
                if (Preferences.Host && frame.Body.GetProperty("Epoch").GetGuid() == _epoch)
                {
                    bool released = !frame.Body.TryGetProperty("Accepted", out var accepted) || accepted.ValueKind == JsonValueKind.True;
                    // Register pending files before unblocking the host's local paste shortcut.
                    if (released && _switching && LayoutReady && ActiveMember(id)
                        && peer.ReleaseAck is { Task.IsCompleted: false } && id == CurrentTarget
                        && frame.Body.TryGetProperty("Clipboard", out var preparation) && preparation.ValueKind == JsonValueKind.Object)
                        ClipboardMessage?.Invoke(id, "clipboard-prepare", preparation);
                    peer.ReleaseAck?.TrySetResult(released);
                    Log(FlyingMouseEvent.ReleaseAcknowledged, id);
                }
                return;
            case "member-pause":
                if (!Preferences.Host) throw new AuthenticationException("角色无效。");
                peer.Paused = true; if (ActiveMember(id)) Suspend(DeviceTitle(id) + "输入暂不可用 · 等待自动恢复", diagnosticReason: FlyingMouseReason.Peer, allowAutomaticResume: true); return;
            case "member-resume":
                if (!Preferences.Host) throw new AuthenticationException("角色无效。");
                peer.Paused = false; Status = DeviceLabel(id) + "已恢复连接"; Notify(); return;
            case "suspend":
                // A host route release does not mean the receiver's input backend failed.
                Suspend("正在与主机重新同步", false, FlyingMouseReason.Peer, true); return;
            case "revoke":
                Log(FlyingMouseEvent.Revoked, id, FlyingMouseReason.Peer);
                bool revokedActive = !Preferences.Host || ActiveMember(id) || _store.State.Pending?.Devices.Any(d => d.Fingerprint == id) == true;
                ForgetPeer(id, revokedActive);
                if (revokedActive) Suspend("对端已撤销配对", diagnosticReason: FlyingMouseReason.Peer, allowAutomaticResume: Preferences.Host);
                peer.Channel.Dispose(); Notify(); return;
            default: throw new InvalidDataException("未知飞鼠控制消息。");
        }
    }
    private void ValidateLayout(SignedLayout incoming, string host, string certificate)
    {
        using var cert = new X509Certificate2(Convert.FromBase64String(certificate));
        using var key = cert.GetECDsaPublicKey()!;
        bool Conflicts(SignedLayout previous) => incoming.GroupId != previous.GroupId || incoming.Version < previous.Version ||
            (incoming.Version == previous.Version && incoming.Digest != previous.Digest);
        if (incoming.Host != host || !incoming.Verify(key) || (incoming.Groups is null && !incoming.Devices.Any(d => d.Fingerprint == LocalId)) ||
            (incoming.Groups?.SelectMany(g => g.Devices) ?? incoming.Devices).Any(d => d.Fingerprint.Length != 64) || (Layout is { } old && Conflicts(old)) ||
            (_store.State.Pending is { } pending && Conflicts(pending)))
            throw new AuthenticationException("布局签名、组或单调版本不匹配。");
    }
    public async Task PublishLayoutAsync(IReadOnlyList<string> order)
    {
        if (!Enabled || !Preferences.Host || _identity is null) throw new InvalidOperationException("只有已启用的主机能发布布局。");
        EnsureHostGroups();
        var permitted = Trusted.Select(t => t.Fingerprint).Append(LocalId).ToHashSet();
        if (order.Count is < 1 or > 8 || order.Count(id => id == LocalId) != 1 || order.Distinct().Count() != order.Count || order.Any(id => !permitted.Contains(id)))
            throw new InvalidOperationException("布局须包含主机且电脑不重复，最多 7 台已配对从机。");
        _store.State.Groups[ActiveGroup] = order.ToArray();
        Suspend("正在同步布局", diagnosticReason: FlyingMouseReason.LayoutChanged, allowAutomaticResume: true);
        using var key = _identity.Certificate.GetECDsaPrivateKey()!;
        // Allocated versions survive aborted publications and revocation after partial commit.
        long version = Math.Max(_store.State.LastLayoutVersion, Math.Max(Layout?.Version ?? 0, _store.State.Pending?.Version ?? 0));
        if (version == long.MaxValue) throw new InvalidOperationException("布局版本已达到上限，请重新建立配对组。");
        var next = SignedLayout.Create(Layout?.GroupId ?? Guid.NewGuid(), version + 1,
            LocalId, order.Select(id => new LayoutDevice(id, id == LocalId ? Environment.MachineName : DeviceName(id))).ToArray(), key,
            DeviceGroups.Select(g => new LayoutGroup(g.Select(id => new LayoutDevice(id, id == LocalId ? Environment.MachineName : DeviceName(id))).ToArray())).ToArray(), ActiveGroup);
        _store.State.LastLayoutVersion = next.Version; _store.State.Pending = next; _store.SaveState(); _publication = new(next);
        Log(FlyingMouseEvent.LayoutPublished);
        foreach (var p in _peers.Values) p.ReadyDigest = "";
        if (_publication.CanCommit)
        {
            _publication.MarkCommitSent(); _store.State.Layout = next; _store.State.Pending = null; _store.State.LayoutEffective = true; _store.SaveState();
            await BroadcastLayoutAsync("layout-sync", next, _networkStop!.Token);
        }
        else await BroadcastLayoutAsync("layout-prepare", next, _networkStop!.Token);
        Status = LayoutReady ? "布局已生效" : "布局待同步 · 等待已配对从机上线后自动同步"; Notify();
    }
    public async Task BeginSharingAsync()
    {
        if (!Enabled || !Preferences.Host || !LayoutReady || InputReady?.Invoke() != true) throw new InvalidOperationException("请先完成全部成员的布局同步，并等待输入组件就绪。");
        if (Sharing && !InputBlocked) return;
        lock (InputGate)
        { _automaticHold = false; Sharing = true; GroupSharing = true; CurrentTarget = LocalId; _epoch = Guid.NewGuid(); _inputSequence = 0; RouteGeneration++; Status = "已就绪 · 当前控制主机"; NotifyRouteChanged(); Notify(); }
        Log(FlyingMouseEvent.SharingStarted);
        await BroadcastActiveAsync("target", new { Target = LocalId }, _networkStop!.Token);
    }
    public async Task SwitchAsync(GestureDirection direction, double height = .5, bool automatic = false)
    {
        long started = Environment.TickCount64;
        Log(FlyingMouseEvent.SwitchRequested);
        if (automatic && !Preferences.AutomaticEdgeSwitch) return;
        if (!Sharing || !LayoutReady || Switching || Layout is null) { Log(FlyingMouseEvent.SwitchBlocked, reason: FlyingMouseReason.NotReady); return; }
        string? target = Layout.Neighbor(CurrentTarget, direction);
        if (target is null || !IsOnline(target) || _peers.GetValueOrDefault(target)?.Paused == true) { Log(FlyingMouseEvent.SwitchBlocked, reason: FlyingMouseReason.Boundary); Status = "相邻电脑离线或输入尚未就绪 · 保持当前电脑"; Notify(); return; }
        bool dragRequest = automatic && (DragSourceArmed || DragInProgress);
        // A failed drag handoff must never fall through to an ordinary pointer switch.
        bool dragging = dragRequest && PrepareDragSwitch is not null && await PrepareDragSwitch();
        if (dragRequest && !dragging) return;
        bool Neutral() => InputNeutral?.Invoke() == true || (dragging && DragInProgress && InputDragNeutral?.Invoke() == true);
        if (!Neutral()) { Log(FlyingMouseEvent.SwitchBlocked, reason: FlyingMouseReason.LocalInput); Status = "请先松开其他鼠标按键和键盘，再切换电脑"; Notify(); return; }
        // Retire the displayed local marker before a remote grant can light its marker.
        lock (InputGate) { if (InputBlocked) return; _switching = true; RouteGeneration++; NotifyRouteChanged(); Notify(); }
        long switchingGeneration = RouteGeneration;
        var session = _networkStop;
        void EnsureCurrentSwitch()
        { if (!Sharing || !Enabled || InputBlocked || switchingGeneration != RouteGeneration || !LayoutReady || !Neutral()) throw new InvalidOperationException("切换已取消或按键状态改变。"); }
        try
        {
            if (_peers.TryGetValue(CurrentTarget, out var previous))
            {
                previous.ReleaseAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await previous.Channel.SendAsync("release", new { Epoch = _epoch, Automatic = automatic, PrepareClipboard = !dragging && Preferences.ClipboardFiles }, _networkStop!.Token);
                if (!await previous.ReleaseAck.Task.WaitAsync(TimeSpan.FromSeconds(2), _networkStop.Token))
                { Log(FlyingMouseEvent.SwitchBlocked, reason: FlyingMouseReason.LocalInput); return; }
            }
            EnsureCurrentSwitch();
            ReleaseInput?.Invoke(); _epoch = Guid.NewGuid(); _inputSequence = 0;
            if (target != LocalId)
            {
                var peer = _peers[target]; peer.GrantAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref peer.AdministratorSender, null);
                bool keyboard = Preferences.Keyboard;
                var clipboard = !dragging && PrepareClipboardHandoff is { } prepare ? await prepare(target, session!.Token) : null;
                EnsureCurrentSwitch();
                if (RefreshMouseHookBeforeGrant is { } refresh)
                {
                    if (!await refresh(session!.Token)) throw new InvalidOperationException("切换前无法刷新鼠标捕获。");
                    EnsureCurrentSwitch();
                    Log(FlyingMouseEvent.InputMouseHookRefreshed, target);
                }
                await peer.Channel.SendAsync("grant", new ControlGrant(_epoch, Layout.Digest, target, keyboard, height, direction, Preferences.AutomaticEdgeSwitch, Preferences.EdgeSwitchThreshold, clipboard), _networkStop!.Token);
                await peer.GrantAck.Task.WaitAsync(TimeSpan.FromSeconds(2), _networkStop.Token);
                // Reconcile queued edits against what the receiver actually acknowledged.
                _appliedKeyboard = keyboard;
            }
            EnsureCurrentSwitch();
            CurrentTarget = target; Status = "共享中 · 当前控制：" + DeviceTitle(target);
            if (target == LocalId)
            {
                // Publish local keyboard ownership before returning the visible pointer.
                NotifyRouteChanged();
                EnterTarget?.Invoke(height, direction);
            }
            await BroadcastActiveAsync("target", new { Target = target }, _networkStop!.Token);
            Log(FlyingMouseEvent.SwitchCompleted, target, elapsed: Environment.TickCount64 - started);
        }
        catch (Exception e) when (Expected(e))
        {
            Log(FlyingMouseEvent.SwitchFailed, target, error: e, elapsed: Environment.TickCount64 - started);
            if (Enabled && ReferenceEquals(_networkStop, session) && switchingGeneration == RouteGeneration) RecoverInput("切换未完成 · 正在恢复连接", FlyingMouseReason.RouteFailed);
        }
        finally { lock (InputGate) { _switching = false; if (ReferenceEquals(_networkStop, session) && switchingGeneration == RouteGeneration && !InputBlocked) RouteGeneration++; NotifyRouteChanged(); Notify(); } }
    }
    public void Suspend(string reason = "输入已返回本机", bool inform = true, FlyingMouseReason diagnosticReason = FlyingMouseReason.User, bool allowAutomaticResume = false)
    {
        if (!allowAutomaticResume) { _automaticHold = true; _recovering = false; }
        if (Sharing || GroupSharing || Receiving) Log(FlyingMouseEvent.Suspended, reason: diagnosticReason);
        lock (InputGate)
        {
            BlockInput();
            Sharing = false; GroupSharing = false; _lease = null; CurrentTarget = LocalId; RouteGeneration++;
            NotifyRouteChanged(); Status = reason;
        }
        if (inform && Enabled) _ = BroadcastSafeAsync("suspend", new { });
        Notify();
    }
    internal void RecoverInput(string reason, FlyingMouseReason diagnosticReason, bool inform = true)
    {
        _recovering = true; _automaticHold = false; MemberPaused = !Preferences.Host;
        Suspend(reason, inform && Preferences.Host, diagnosticReason, true);
        if (inform && MemberPaused && Enabled) _ = BroadcastSafeAsync("member-pause", new { });
    }
    public void ResumeMember()
    {
        if (Preferences.Host || !Enabled) return;
        _recovering = false; MemberPaused = false; Status = "已连接 · 等待主机切换";
        Log(FlyingMouseEvent.MemberResumed);
        _ = BroadcastSafeAsync("member-resume", new { }); Notify();
    }
    public async Task RevokeAsync(string id)
    {
        Log(FlyingMouseEvent.Revoked, id);
        bool active = !Preferences.Host || ActiveMember(id) || _store.State.Pending?.Devices.Any(d => d.Fingerprint == id) == true;
        if (active) Suspend("配对已撤销 · 正在更新布局", diagnosticReason: FlyingMouseReason.LayoutChanged, allowAutomaticResume: true);
        if (_peers.TryGetValue(id, out var peer))
        { try { await peer.Channel.SendAsync("revoke", new { }, _networkStop!.Token); } catch (Exception e) when (Expected(e)) { } peer.Channel.Dispose(); }
        ForgetPeer(id, active); Notify();
    }
    private void ForgetPeer(string id, bool active)
    {
        OnlineDiagnostics.Forget(id);
        if (_administratorEnrollmentRequestedFor == id) _administratorEnrollmentRequestedFor = null;
        _store.State.Peers.RemoveAll(t => t.Fingerprint == id);
        if (active) { _store.State.LayoutEffective = false; _store.State.Pending = null; _publication = null; }
        if (Preferences.Host) EnsureHostGroups(); else _store.State.Layout = null;
        _store.SaveState();
    }
    private async Task BroadcastAsync<T>(string kind, T body, CancellationToken token)
    { foreach (var peer in _peers.Values.ToArray()) await peer.Channel.SendAsync(kind, body, token); }
    private async Task BroadcastLayoutAsync(string kind, SignedLayout layout, CancellationToken token)
    {
        var active = layout.Devices.Select(d => d.Fingerprint).ToHashSet();
        // Only current members participate in the publication handshake.
        await Task.WhenAll(_peers.Where(p => active.Contains(p.Key)).Select(p => p.Value.Channel.SendAsync(kind, layout, token)));
        if (kind is "layout-effective" or "layout-sync" && Layout?.Digest == layout.Digest && _store.State.Pending is null)
            foreach (var peer in _peers.Where(p => !active.Contains(p.Key)).Select(p => p.Value).ToArray())
                _ = SyncInactiveLayoutAsync(peer, layout, token);
    }
    private async Task SyncInactiveLayoutAsync(FlyingMousePeer peer, SignedLayout layout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { await peer.Channel.SendAsync("layout-sync", layout, deadline.Token); }
        catch (Exception error) when (Expected(error)) { Log(FlyingMouseEvent.LayoutReceived, peer.Channel.PeerFingerprint, error: error); }
    }
    private async Task BroadcastActiveAsync<T>(string kind, T body, CancellationToken token)
    { foreach (var peer in _peers.Where(p => ActiveMember(p.Key)).Select(p => p.Value).ToArray()) await peer.Channel.SendAsync(kind, body, token); }
    private async Task BroadcastSafeAsync<T>(string kind, T body)
    { try { await BroadcastAsync(kind, body, _networkStop?.Token ?? CancellationToken.None); } catch (Exception e) when (Expected(e)) { } }
    private void Tick()
    {
        if (!Enabled) return;
        _ = CheckNetworkAsync();
        if (_recovering && InputReady?.Invoke() == true && InputNeutral?.Invoke() == true && InputAvailable?.Invoke() != false)
        {
            _recovering = false;
            if (!Preferences.Host) ResumeMember();
            else { _automaticHold = false; Status = "输入已就绪 · 当前控制主机"; Notify(); }
        }
        long now = Environment.TickCount64;
        foreach (var key in _candidates.Where(p => now - p.Value.Seen > 7000).Select(p => p.Key).ToArray()) _candidates.Remove(key);
        foreach (var peer in _peers.Values.ToArray()) if (now - Interlocked.Read(ref peer.Seen) > 2500) { Log(FlyingMouseEvent.HeartbeatTimeout, peer.Channel.PeerFingerprint, FlyingMouseReason.Timeout); peer.Channel.Dispose(); if (!Preferences.Host || ActiveMember(peer.Channel.PeerFingerprint)) Suspend("心跳超时 · 等待自动重连", diagnosticReason: FlyingMouseReason.Timeout, allowAutomaticResume: true); }
        lock (InputGate)
            if (_lease is not null && !_lease.IsLive(Environment.TickCount64)) { Log(FlyingMouseEvent.HeartbeatTimeout, reason: FlyingMouseReason.Timeout); RecoverInput("主机失联 · 等待自动重连", FlyingMouseReason.Timeout); }
        ScheduleAutomaticSharing();
    }
    internal static bool Expected(Exception e) => e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or
        AuthenticationException or CryptographicException or JsonException or InvalidDataException or InvalidOperationException or ArgumentException or FormatException or
        UnauthorizedAccessException or TimeoutException or KeyNotFoundException;
    public void Dispose()
    { if (_disposed) return; _disposed = true; Stop(); _identity?.Dispose(); }
}
