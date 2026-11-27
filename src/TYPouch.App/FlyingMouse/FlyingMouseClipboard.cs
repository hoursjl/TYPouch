using System.IO;
using System.Windows;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed record ClipboardState(Guid Session, bool Active, bool Content, bool Files, bool PrepareFiles = false, bool RequestFiles = false, bool ShellFiles = false);
internal sealed record ClipboardPreparation(Guid Session, Guid Id, long Clock);
internal sealed record ClipboardOffer(Guid Session, Guid Id, ClipboardKind Kind, long Length, string Hash, long Clock = 0, bool RetryFiles = false, Guid Operation = default);
internal sealed record ClipboardPasteRequest(Guid Session, Guid Id, long Clock, Guid Operation);
internal sealed record ClipboardFetch(Guid Session, Guid Id, string Token, int Attempt = 0, Guid Operation = default);
internal sealed record ClipboardIncoming(string Peer, ClipboardOffer Offer, string Token, uint Sequence, long Revision, int Attempt = 0);

// The dispatcher owns authorization and clipboard state; bulk I/O never uses the input socket.
internal sealed partial class FlyingMouseClipboard : IDisposable
{
    internal const int DataPort = 49273;
    private readonly FlyingMouseController _controller;
    private readonly Dispatcher _ui;
    private readonly IFlyingMouseClipboard _clipboard;
    private readonly FlyingMouseClipboardCache _cache;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, ClipboardState> _peers = [];
    private readonly Dictionary<string, int> _offered = [];
    private const int MaxFileRetries = 2;
    private readonly HashSet<Guid> _seen = [];
    private readonly Queue<Guid> _seenOrder = [];
    private readonly bool _transport;
    private CancellationTokenSource? _network, _sessionStop, _revisionStop;
    private object? _transportSession;
    private TcpListener? _listener;
    private (ClipboardPreparation Notice, string? Source)? _preparation;
    private ClipboardIncoming? _incoming;
    private ClipboardBundle? _latest;
    private sealed record InstalledFiles(uint Sequence, string Directory, string[] Paths, bool Published = true);
    private sealed class PasteBatch(uint sequence)
    {
        internal volatile uint Sequence = sequence;
        internal readonly TaskCompletionSource<InstalledFiles?> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Queued;
        internal string? Destination;
        internal Task? Delivery;
        internal ClipboardIncoming? Transfer;
        internal Guid Operation;
        internal CancellationTokenSource? Stop;
        internal bool Extracting;
        internal bool ShellPaste;
    }
    private volatile PasteBatch? _pasteBatch;
    private volatile PasteBatch? _receivedPaste;
    private InstalledFiles? _installedFiles;
    private Window? _deliveryWindow;
    private long _clock;
    private Guid _candidate;
    private uint _retrySequence;
    private int _readRetries;
    private Guid _session;
    private uint _observed;
    private long _revision;
    private bool _active, _remoteActive, _disposed;
    private Task? _clipboardRead;
    private int _connections;
    internal string Status { get; private set; } = "剪贴板未共享";
    internal event Action? Changed;
    internal event Action<ClipboardFileProgress?>? FileProgressChanged;
    private Guid? _progressOperation;

    private void ReportProgress(ClipboardIncoming incoming, long copied, string stage, bool indeterminate = false)
    {
        if (_fileDemand is not { } demand || demand.Notice.Operation != incoming.Offer.Operation || incoming.Revision != _revision ||
            _pasteBatch is not { Stop.IsCancellationRequested: false } batch || !MatchesFilePasteSequence(batch.Sequence)) return;
        ShowFileProgress(batch, copied, incoming.Offer.Length, stage, indeterminate);
    }
    private void EndProgress()
    {
        if (_progressOperation is null) return;
        _progressOperation = null;
        FileProgressChanged?.Invoke(null);
    }
    internal FlyingMouseClipboard(FlyingMouseController controller, Dispatcher ui, IFlyingMouseClipboard clipboard, string cache, bool transport = true)
    {
        _controller = controller; _ui = ui; _clipboard = clipboard; _cache = new(cache); _transport = transport;
        controller.ClipboardCache = _cache; controller.ConfigureCaches();
        controller.DeliverClipboardFiles = DeliverFiles;
        controller.TryPasteClipboardFiles = TryPasteFiles;
        controller.PrepareClipboardHandoff = PrepareHandoffAsync;
        _timer = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Poll(), ui); _timer.Stop();
        controller.Changed += Refresh; controller.ClipboardMessage += Handle;
        if (clipboard is FlyingMouseClipboardNative native)
        {
            native.Changed += Poll;
            native.StartListening();
        }
        // Keep verified clipboard files available until they are delivered or superseded.
        _ = Task.Run(_cache.Prune); Refresh();
    }
    private bool Allowed(ClipboardKind kind) => kind == ClipboardKind.Files ? _controller.Preferences.ClipboardFiles : _controller.Preferences.ClipboardContent;
    private bool PeerAllows(string peer, ClipboardKind kind) => _peers.TryGetValue(peer, out var state) && state.Session == _session && state.Active &&
        (kind == ClipboardKind.Files ? state.Files : state.Content);
    private void Notice(string message) { Status = message; Changed?.Invoke(); }
    private void Log(FlyingMouseEvent kind, ClipboardOffer? offer = null, string peer = "", FlyingMouseReason reason = FlyingMouseReason.None,
        Exception? error = null, long elapsed = 0, long transferred = 0, Guid operation = default)
        => _controller.Diagnostics?.Write(kind, new() { Local = _controller.LocalId, Peer = peer, Session = offer?.Session ?? _session,
            Operation = offer?.Operation is { } transfer && transfer != Guid.Empty ? transfer : offer?.Id ?? operation, Generation = _revision, Value = offer?.Length ?? 0,
            Flags = offer is null ? (_active ? 1 : 0) | (_controller.Preferences.ClipboardContent ? 2 : 0) | (_controller.Preferences.ClipboardFiles ? 4 : 0) : (int)offer.Kind,
            Elapsed = elapsed, Count = transferred }, reason, error);
    private void Refresh()
    {
        if (_disposed) return;
        var adapter = _controller.Adapter;
        var transport = _transport ? _controller.TransportSession : _controller.ConnectionSession;
        bool ready = _controller.Enabled && (!_transport || adapter is not null && transport is not null);
        // Feature enablement can precede network readiness; listeners belong to one transport generation.
        if (_network is not null && (!ready || !ReferenceEquals(_transportSession, transport) || _transport && _listener is null))
        {
            _network.Cancel(); _listener?.Stop(); _listener = null; _network = null; _transportSession = null;
            _remoteActive = false; _peers.Clear();
            _active = false; _timer.Stop(); _sessionStop?.Cancel(); _sessionStop = null; Invalidate();
            Notice("剪贴板未共享");
        }
        if (ready && _network is null)
        {
            _network = new(); _transportSession = transport;
            if (_transport)
            {
                try
                {
                    var listener = new TcpListener(adapter!.Address, DataPort); _listener = listener; listener.Start(3);
                    _ = ListenAsync(listener, adapter, _network.Token);
                }
                catch (Exception e) when (FlyingMouseController.Expected(e))
                { Log(FlyingMouseEvent.ClipboardFailed, error: e); _listener?.Stop(); _listener = null; Notice("剪贴板数据端口不可用：" + e.Message); }
            }
        }
        bool active = ready && _controller.GroupSharing && _controller.LayoutReady && !_controller.MemberPaused &&
            (_controller.Preferences.Host || _remoteActive) && (_controller.Preferences.ClipboardContent || _controller.Preferences.ClipboardFiles) && (!_transport || _listener is not null);
        if (_active == active) return;
        _active = active; _sessionStop?.Cancel(); _sessionStop = active ? new() : null; Invalidate();
        if (_controller.Preferences.Host) { _session = active ? Guid.NewGuid() : _session; _peers.Clear(); }
        _clock = 0; _candidate = Guid.Empty;
        Log(FlyingMouseEvent.ClipboardState);
        if (active)
        {
            _observed = _clipboard.Sequence; _timer.Start();
            Notice("剪贴板双向共享中 · 文件在粘贴时传输");
        }
        else { _timer.Stop(); Notice("剪贴板未共享"); }
        foreach (string peer in _controller.ClipboardPeers) SendState(peer);
    }
    private void SendState(string peer) => Safe(() => SendAsync(peer, "clipboard-state",
        new ClipboardState(_session, _active, _controller.Preferences.ClipboardContent, _controller.Preferences.ClipboardFiles, PrepareFiles: true, RequestFiles: true, ShellFiles: _clipboard is FlyingMouseClipboardNative), _network?.Token ?? default));
    private Task SendAsync<T>(string peer, string kind, T body, CancellationToken token) => _controller.SendClipboardAsync(peer, kind, body, token);
    private void Handle(string peer, string kind, JsonElement body)
    {
        if (_disposed || !_controller.Enabled) return;
        if (kind == "clipboard-state")
        {
            var state = body.Deserialize<ClipboardState>() ?? throw new InvalidDataException();
            Log(FlyingMouseEvent.ClipboardState, peer: peer);
            if (_controller.Preferences.Host)
            {
                if (state.Session == _session) _peers[peer] = state;
            }
            else
            {
                if (state.Active && state.Session == Guid.Empty) throw new InvalidDataException("剪贴板会话无效。");
                bool changed = _session != state.Session;
                if (changed) { _session = state.Session; _active = false; Invalidate(); _sessionStop?.Cancel(); }
                _remoteActive = state.Active; _peers[peer] = state; Refresh();
                if (!_active || !changed) SendState(peer);
            }
            return;
        }
        if (!_active || !PeerAllows(peer, ClipboardKind.Content) && !PeerAllows(peer, ClipboardKind.Files)) return;
        if (kind == "clipboard-shell-files")
        {
            if (body.Deserialize<ClipboardShellFiles>() is { } description) ReceiveShellFileDescription(peer, description);
            return;
        }
        if (kind is "clipboard-prepare" or "clipboard-prepare-cancel")
        {
            var preparation = body.Deserialize<ClipboardPreparation>() ?? throw new InvalidDataException();
            if (preparation.Session != _session || !Allowed(ClipboardKind.Files) || !PeerAllows(peer, ClipboardKind.Files) ||
                !_peers[peer].RequestFiles || preparation.Id == Guid.Empty || preparation.Clock < 0 || preparation.Clock > _clock + 1000000) return;
            if (kind == "clipboard-prepare-cancel")
            {
                if (_preparation == (preparation, peer) && !_seen.Contains(preparation.Id)) Invalidate(keepReceivedPaste: true);
                return;
            }
            if (_clipboard.Sequence != _observed && _clipboard.Sequence != _retrySequence) Poll();
            if (_seen.Contains(preparation.Id) || !IsNewer(preparation.Clock, preparation.Id)) return;
            Invalidate(keepReceivedPaste: true);
            _preparation = (preparation, peer);
            _clock = preparation.Clock; _candidate = preparation.Id;
            _observed = _retrySequence = _clipboard.Sequence;
            _pasteBatch = new(_observed);
            Log(FlyingMouseEvent.ClipboardMarkerReceived, peer: peer, operation: preparation.Id);
            if (_controller.Preferences.Host)
                Safe(() => SendPreparationAsync(kind, preparation, peer, _revisionStop!.Token));
            return;
        }
        if (kind is "clipboard-paste" or "clipboard-paste-end")
        {
            HandleFileDemand(peer, kind, body.Deserialize<ClipboardPasteRequest>() ?? throw new InvalidDataException());
            return;
        }
        if (kind == "clipboard-offer")
        {
            var offer = body.Deserialize<ClipboardOffer>() ?? throw new InvalidDataException();
            if (offer.Session != _session || offer.Id == Guid.Empty || !Enum.IsDefined(offer.Kind) || !Allowed(offer.Kind) || !PeerAllows(peer, offer.Kind) || offer.Kind != ClipboardKind.Files && _seen.Contains(offer.Id)) return;
            if (!ClipboardBundle.ValidLength(offer.Kind, offer.Length) ||
                offer.Hash is not { Length: 64 } || !offer.Hash.All(Uri.IsHexDigit) || offer.Clock < 0 || offer.Clock > _clock + 1000000) throw new InvalidDataException("剪贴板提议信息无效。");
            if (_clipboard.Sequence != _observed && _clipboard.Sequence != _retrySequence) Poll();
            if (offer.Kind == ClipboardKind.Files)
            {
                AcceptFileOffer(peer, offer);
                return;
            }
            // Lamport order plus the immutable ID resolves simultaneous copies identically at both ends.
            if (!IsNewer(offer.Clock, offer.Id)) return;
            Invalidate(keepReceivedPaste: true);
            Remember(offer.Id);
            _clock = offer.Clock; _candidate = offer.Id;
            _observed = _retrySequence = _clipboard.Sequence;
            string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            _incoming = new(peer, offer, token, _observed, _revision);
            Log(FlyingMouseEvent.ClipboardRequested, offer, peer);
            Notice("正在接收剪贴板内容");
            RequestBundle(_incoming);
        }
        else if (kind == "clipboard-fetch")
        {
            var fetch = body.Deserialize<ClipboardFetch>() ?? throw new InvalidDataException();
            if (fetch.Session != _session || _latest is not { } bundle || bundle.Id != fetch.Id || !PeerAllows(peer, bundle.Kind)) return;
            CancellationToken sending = _revisionStop!.Token;
            if (bundle.Kind == ClipboardKind.Files)
            {
                if (!_fileConsumers.TryGetValue(peer, out var consumer) || consumer.Notice.Operation != fetch.Operation ||
                    fetch.Attempt < consumer.Attempt || fetch.Attempt > MaxFileRetries) return;
                consumer.Attempt = fetch.Attempt + 1;
                sending = consumer.Stop.Token;
            }
            else
            {
                if (!_offered.TryGetValue(peer, out int expected) || fetch.Attempt != expected || expected != 0) return;
                _offered[peer] = expected + 1;
            }
            if (fetch.Token is not { Length: 44 } || Convert.FromBase64String(fetch.Token).Length != 32) throw new InvalidDataException("剪贴板令牌无效。");
            var address = _controller.ClipboardAddress(peer); var identity = _controller.Identity;
            if (address is not null && identity is not null && _controller.Adapter is { } adapter && _transport)
                Safe(() => SendBundleAsync(peer, address, adapter.Address, identity, _controller.Preferences.Host, fetch, bundle, sending));
        }
    }
    private bool IsNewer(long clock, Guid id) => clock > _clock || clock == _clock && id.CompareTo(_candidate) > 0;

    private async Task SendPreparationAsync(string kind, ClipboardPreparation preparation, string? source, CancellationToken token)
    {
        foreach (string peer in _controller.ClipboardPeers)
        {
            token.ThrowIfCancellationRequested();
            if (peer == source || !PeerAllows(peer, ClipboardKind.Files) || !_peers[peer].RequestFiles) continue;
            try { await SendAsync(peer, kind, preparation, _network?.Token ?? default); }
            catch (Exception e) when (ClipboardError(e) && !token.IsCancellationRequested)
            { Log(FlyingMouseEvent.ClipboardFailed, peer: peer, error: e); }
        }
    }

    private void FinishPreparation(Guid id)
    {
        if (_preparation is not { } pending || pending.Notice.Id != id) return;
        _preparation = null;
        // Peers with the final offer already own the transfer. Release peers still waiting for it.
        if (_network is { IsCancellationRequested: false } network && (pending.Source is null || _controller.Preferences.Host))
            Safe(() => SendPreparationAsync("clipboard-prepare-cancel", pending.Notice, pending.Source, network.Token));
    }

    private void RequestBundle(ClipboardIncoming incoming)
    {
        var token = incoming.Offer.Kind == ClipboardKind.Files ? _fileDemand!.Stop.Token : _revisionStop!.Token;
        Safe(async () =>
        {
            if (incoming.Attempt > 0) await Task.Delay(400 * incoming.Attempt, token);
            if (!ReferenceEquals(_incoming, incoming)) return;
            try
            {
                await SendAsync(incoming.Peer, "clipboard-fetch", new ClipboardFetch(incoming.Offer.Session, incoming.Offer.Id,
                    incoming.Token, incoming.Attempt, incoming.Offer.Operation), _network?.Token ?? default);
                await Task.Delay(TimeSpan.FromSeconds(20), token);
            }
            catch (Exception error) when (ClipboardError(error))
            {
                if (!token.IsCancellationRequested && ClearPendingFetch(incoming))
                    Log(FlyingMouseEvent.ClipboardFailed, incoming.Offer, incoming.Peer, FlyingMouseReason.Network, error);
                throw;
            }
            if (ReferenceEquals(_incoming, incoming) && ScheduleFileRetry(incoming, _fileDemand, 0)) return;
            if (!ClearPendingFetch(incoming)) return;
            Log(FlyingMouseEvent.ClipboardFailed, incoming.Offer, incoming.Peer, FlyingMouseReason.Timeout);
            Notice("剪贴板连接超时，请重新复制文件");
        });
    }

    private bool ClearPendingFetch(ClipboardIncoming incoming)
    {
        // A claimed offer or a newer operation owns its own progress and destination.
        if (!ReferenceEquals(_incoming, incoming)) return false;
        _incoming = null;
        if (incoming.Offer.Kind == ClipboardKind.Files) FailFileDemand("剪贴板连接超时，请重新粘贴");
        return true;
    }

    private void Remember(Guid id)
    { if (_seen.Add(id)) _seenOrder.Enqueue(id); while (_seenOrder.Count > 256) _seen.Remove(_seenOrder.Dequeue()); }
    private void CancelPendingPaste(PasteBatch? batch)
    {
        if (batch is null || batch.Ready.Task.IsCompleted) return;
        if (ReferenceEquals(_pasteBatch, batch)) _pasteBatch = null;
        batch.Ready.TrySetResult(null);
    }
    private void Invalidate(bool keepReceivedPaste = false)
    {
        ClearShellFiles();
        ResetFileDemand(keepReceivedPaste);
        if (_receivedPaste is null) EndProgress();
        if (!ReferenceEquals(_pasteBatch, _receivedPaste)) CancelPendingPaste(_pasteBatch);
        _pasteBatch = null;
        if (_preparation is { } preparation) FinishPreparation(preparation.Notice.Id);
        if (_incoming is { } cancelled) Log(FlyingMouseEvent.ClipboardCancelled, cancelled.Offer, cancelled.Peer, FlyingMouseReason.Stale);
        _revision++; _revisionStop?.Cancel(); _revisionStop = _active ? CancellationTokenSource.CreateLinkedTokenSource(_sessionStop?.Token ?? default) : null;
        if (_latest is { } retired) _ = Task.Run(() => _cache.Retire(Path.GetDirectoryName(retired.Path)!));
        _incoming = null; _latest = null; _offered.Clear();
    }
    internal void Poll()
    {
        if (!_active || _shellPublishing || SyncShellClipboardSequence()) return;
        uint sequence = _clipboard.Sequence;
        if (sequence == _observed || sequence == 0 || _fileListRead is not null) return;
        if (_installedFiles is { } installed && installed.Sequence != sequence)
        {
            ForgetInstalled(installed);
            _ = Task.Run(() => _cache.ReclaimAfterReadGrace(installed.Directory));
        }
        if (_retrySequence != sequence) { Invalidate(keepReceivedPaste: true); _retrySequence = sequence; _readRetries = 0; _clock++; _candidate = Guid.NewGuid(); }
        if (Allowed(ClipboardKind.Files) && _clipboard.HasFiles && _clipboard.Sequence == sequence)
        {
            // A file copy publishes its format and identity. Read file paths only on demand.
            _observed = sequence;
            PublishFilePreparation(_candidate, _revisionStop!.Token);
            return;
        }
        if (_clipboardRead is { IsCompleted: false }) return;
        _clipboardRead = SafeAsync(() => CaptureAsync(sequence, _revision, _candidate, _revisionStop!.Token));
    }

    internal async Task<ClipboardPreparation?> PrepareHandoffAsync(string peer, CancellationToken token)
    {
        if (!_active || !Allowed(ClipboardKind.Files) || !PeerAllows(peer, ClipboardKind.Files) || !_peers[peer].RequestFiles)
            return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(150));
        try
        {
            // Identify a fresh copy on the clipboard STA before handing back control.
            while (_active && !deadline.IsCancellationRequested)
            {
                Poll();
                // The file format identifies the copy while the clipboard STA reads its paths.
                if (_retrySequence == _clipboard.Sequence && _preparation is { Source: null } file && file.Notice.Id == _candidate)
                    return file.Notice;
                if (_observed == _clipboard.Sequence)
                    return _preparation is { } pending && pending.Notice.Id == _candidate &&
                        (pending.Source is null || _controller.Preferences.Host && pending.Source != peer) ? pending.Notice : null;
                if (_clipboardRead is { IsCompleted: false } reading) await reading.WaitAsync(deadline.Token);
                else await Task.Delay(15, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        return null;
    }

    private async Task CaptureAsync(uint sequence, long revision, Guid id, CancellationToken token)
    {
        try
        {
            var (snapshot, capturedSequence) = await _clipboard.ReadVersionedAsync(sequence, token);
            if (!_active || revision != _revision || token.IsCancellationRequested || _clipboard.Sequence != capturedSequence) return;
            _observed = _retrySequence = capturedSequence;
            if (snapshot is { Kind: ClipboardKind.Files } && Allowed(ClipboardKind.Files))
            {
                _fileSnapshot = snapshot;
                PublishFilePreparation(id, token);
                if (_fileConsumers.Count != 0 && _fileBuild is null) BuildFileArchive(id);
                return;
            }
            FailFileConsumers();
            FinishPreparation(id);
            if (snapshot is null || !Allowed(snapshot.Kind)) return;
            using var lease = await Task.Run(() => _cache.Allocate(), token);
            var bundle = await Task.Run(() => ClipboardBundle.Create(snapshot, lease.Path, token) with { Id = id }, token);
            if (!_active || revision != _revision || _clipboard.Sequence != sequence) return;
            _latest = bundle; lease.Keep = true; Remember(bundle.Id); await FanoutAsync(bundle, null, token);
        }
        catch (Exception e) when (ClipboardError(e) && (revision != _revision || !_active || token.IsCancellationRequested)) { }
        catch (System.Runtime.InteropServices.ExternalException) when (++_readRetries <= 8) { Log(FlyingMouseEvent.ClipboardBusy, reason: FlyingMouseReason.Busy); Notice("剪贴板被占用，正在重试"); }
        catch (Exception e) when (ClipboardError(e))
        {
            FailFileConsumers();
            FinishPreparation(id);
            Log(FlyingMouseEvent.ClipboardFailed, error: e);
            _observed = sequence;
            Notice("剪贴板未同步：" + e.Message);
        }
    }
    private void PublishFilePreparation(Guid id, CancellationToken token)
    {
        if (_preparation is not null) return;
        var preparation = new ClipboardPreparation(_session, id, _clock);
        _preparation = (preparation, null);
        Log(FlyingMouseEvent.ClipboardMarkerPublished, operation: id);
        Safe(async () =>
        {
            await SendPreparationAsync("clipboard-prepare", preparation, null, token);
            if (_fileBuild is null) await SendShellFileDescriptionAsync(preparation, null, token);
        });
    }
    private async Task FanoutAsync(ClipboardBundle bundle, string? source, CancellationToken token)
    {
        var offer = new ClipboardOffer(_session, bundle.Id, bundle.Kind, bundle.Length, bundle.Hash, _clock, bundle.Kind == ClipboardKind.Files);
        foreach (string peer in _controller.ClipboardPeers)
        {
            token.ThrowIfCancellationRequested();
            if (peer == source || !PeerAllows(peer, bundle.Kind)) continue;
            _offered[peer] = 0; await SendAsync(peer, "clipboard-offer", offer, token);
            Log(FlyingMouseEvent.ClipboardOffered, offer, peer);
        }
        Notice("剪贴板内容已同步发送");
    }
    private async Task ListenAsync(TcpListener listener, FlyingMouseAdapter adapter, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                if (!adapter.Contains(((IPEndPoint)client.Client.RemoteEndPoint!).Address)) { client.Dispose(); continue; }
                if (Interlocked.Increment(ref _connections) > 3)
                { client.Dispose(); Interlocked.Decrement(ref _connections); continue; }
                Safe(() => ReceiveBundleAsync(client, token));
            }
        }
        catch (Exception e) when (ClipboardError(e)) { if (!token.IsCancellationRequested) { Log(FlyingMouseEvent.ClipboardFailed, error: e); await _ui.InvokeAsync(() => Notice("剪贴板监听已中断：" + e.Message)); } }
    }
    private async Task ReceiveBundleAsync(TcpClient client, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromMinutes(10));
        FlyingMouseChannel? channel = null;
        long revision = -1;
        long started = Environment.TickCount64;
        ClipboardIncoming? diagnostic = null;
        FileDemand? fileDemand = null;
        bool retrying = false;
        long bytesReceived = 0;
        try
        {
            var identity = _controller.Identity ?? throw new AuthenticationException();
            channel = await FlyingMouseChannel.OpenDataAsync(client, identity, _controller.Preferences.Host, true, timeout.Token);
            using var claimTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token); claimTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var frame = await channel.ReceiveAsync(claimTimeout.Token);
            var claim = frame.Body.Deserialize<ClipboardFetch>() ?? throw new InvalidDataException();
            ClipboardIncoming? incoming = null; CancellationToken revisionToken = default;
            await _ui.InvokeAsync(() =>
            {
                var candidate = _incoming;
                if (frame.Kind != "clipboard-data" || !_active || candidate is null || candidate.Peer != channel.PeerFingerprint || claim.Session != _session ||
                    claim.Operation != candidate.Offer.Operation || claim.Id != candidate.Offer.Id || claim.Token != candidate.Token || claim.Attempt != candidate.Attempt || !PeerAllows(candidate.Peer, candidate.Offer.Kind) || !Allowed(candidate.Offer.Kind) ||
                    _controller.ClipboardAddress(candidate.Peer)?.Equals(channel.PeerAddress) != true || !(candidate.Offer.Kind == ClipboardKind.Files ? MatchesFilePasteSequence(candidate.Sequence) : _clipboard.Sequence == candidate.Sequence))
                    throw new AuthenticationException("剪贴板授权已过期。");
                _incoming = null; incoming = candidate; revisionToken = _revisionStop!.Token;
                if (candidate.Offer.Kind == ClipboardKind.Files)
                {
                    fileDemand = _fileDemand!;
                    revisionToken = fileDemand.Stop.Token;
                }
            });
            using var transfer = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, revisionToken);
            var accepted = incoming!; revision = accepted.Revision;
            diagnostic = accepted; Log(FlyingMouseEvent.ClipboardReceiving, accepted.Offer, accepted.Peer);
            using var lease = await Task.Run(() => _cache.Allocate(), transfer.Token);
            string directory = lease.Path;
            string path = Path.Combine(directory, "bundle.zip");
            await _ui.InvokeAsync(() => ReportProgress(accepted, 0, "正在接收剪贴板文件"));
            try
            {
                await channel.SendAsync("clipboard-data-ready", new { }, transfer.Token);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                string hash = await CopyAsync(channel.BulkStream, output, accepted.Offer.Length, transfer.Token, copied =>
                {
                    bytesReceived = copied;
                    if (accepted.Offer.Kind == ClipboardKind.Files)
                        _ = _ui.BeginInvoke(DispatcherPriority.Background, () =>
                        {
                            ReportProgress(accepted, copied, "正在接收剪贴板文件");
                        });
                }).ConfigureAwait(false);
                if (!hash.Equals(accepted.Offer.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("剪贴板数据校验失败。");
            }
            catch (Exception e) when (accepted.Offer.Kind == ClipboardKind.Files && accepted.Offer.RetryFiles &&
                accepted.Attempt < MaxFileRetries && !transfer.IsCancellationRequested &&
                e is EndOfStreamException or SocketException or OperationCanceledException or IOException { InnerException: SocketException })
            {
                retrying = await _ui.InvokeAsync(() => ScheduleFileRetry(accepted, fileDemand, bytesReceived, e), DispatcherPriority.Background);
                if (retrying) return;
                throw;
            }
            Log(FlyingMouseEvent.ClipboardVerified, accepted.Offer, accepted.Peer, elapsed: Environment.TickCount64 - started);
            if (fileDemand is not null)
            {
                await _ui.InvokeAsync(() => AcceptFileArchive(fileDemand, accepted, path, lease));
                return;
            }
            var snapshot = await Task.Run(() => ClipboardBundle.Extract(path, Path.Combine(directory, "items"), accepted.Offer.Kind, transfer.Token, allowShortcuts: true), transfer.Token);
            // Allocation/validation runs on the clipboard STA; only the guarded replacement uses UI.
            using var prepared = await (await _ui.InvokeAsync(() => _clipboard.PrepareAsync(snapshot, transfer.Token)));
            bool applied = false; uint installedSequence = 0;
            for (int attempt = 0; attempt < 8 && !applied; attempt++)
            {
                transfer.Token.ThrowIfCancellationRequested();
                bool stale = false;
                applied = await _ui.InvokeAsync(() =>
                {
                    // Authorization and the native sequence-guarded write share one dispatcher operation.
                    stale = transfer.IsCancellationRequested || !_active || accepted.Revision != _revision || !PeerAllows(accepted.Peer, accepted.Offer.Kind) || !Allowed(accepted.Offer.Kind) || _clipboard.Sequence != accepted.Sequence;
                    if (stale) return false;
                    if (!prepared.TryWrite(accepted.Sequence)) return false;
                    _observed = installedSequence = _clipboard.Sequence; _retrySequence = _observed;
                    var previous = _installedFiles;
                    _installedFiles = null;                    if (previous is not null) _ = Task.Run(() => _cache.ReclaimAfterReadGrace(previous.Directory));
                    return true;
                });
                if (stale) break;
                if (!applied) { Log(FlyingMouseEvent.ClipboardBusy, accepted.Offer, accepted.Peer, FlyingMouseReason.Busy); await Task.Delay(100, transfer.Token); }
            }
            if (!applied) { Log(FlyingMouseEvent.ClipboardCancelled, accepted.Offer, accepted.Peer, FlyingMouseReason.Stale); await _ui.InvokeAsync(() => Notice("剪贴板已有新内容或持续占用，已放弃旧传输")); return; }
            Log(FlyingMouseEvent.ClipboardApplied, accepted.Offer, accepted.Peer, elapsed: Environment.TickCount64 - started);
            await (await _ui.InvokeAsync(async () =>
            {
                if (!_active || accepted.Revision != _revision || _clipboard.Sequence != installedSequence) return;
                Notice("剪贴板内容已收到 · 可直接粘贴");
                if (_controller.Preferences.Host)
                {
                    _latest = new(accepted.Offer.Id, accepted.Offer.Kind, path, accepted.Offer.Length, accepted.Offer.Hash);
                    lease.Keep = true;
                    await FanoutAsync(_latest, accepted.Peer, transfer.Token);
                }
            }));
        }
        catch (Exception e) when (ClipboardError(e) && (revision >= 0 && revision != _revision || fileDemand?.Stop.IsCancellationRequested == true || !_active || _disposed))
        { Log(FlyingMouseEvent.ClipboardCancelled, diagnostic?.Offer, diagnostic?.Peer ?? "", FlyingMouseReason.Stale); }
        catch (Exception e) when (ClipboardError(e))
        { Log(FlyingMouseEvent.ClipboardFailed, diagnostic?.Offer, diagnostic?.Peer ?? channel?.PeerFingerprint ?? "", error: e, transferred: bytesReceived); throw; }
        finally
        {
            channel?.Dispose(); client.Dispose(); Interlocked.Decrement(ref _connections);
            if (!retrying && !_ui.HasShutdownStarted)
                _ = _ui.BeginInvoke(() =>
                {
                    if (fileDemand is not null && ReferenceEquals(_fileDemand, fileDemand))
                        FailFileDemand("剪贴板文件未接收完成，请重新粘贴");
                });
        }
    }
    private bool TryPasteFiles()
    {
        SyncShellClipboardSequence();
        if (_pasteBatch is not { } batch)
        {
            if (_active && Allowed(ClipboardKind.Files)) Log(FlyingMouseEvent.ClipboardPasteSkipped, reason: FlyingMouseReason.NotReady);
            return false;
        }
        if (_clipboard.Sequence != batch.Sequence)
        {
            Log(FlyingMouseEvent.ClipboardPasteSkipped, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "", FlyingMouseReason.Stale);
            return false;
        }
        if (_receivedPaste is not null) return true;
        if (FlyingMouseDropTarget.CapturePaste() is { } directory)
            return QueueDirectoryPaste(batch, () => FlyingMouseDropTarget.ResolvePaste(directory));
        if (Volatile.Read(ref batch.Queued) != 0) return true;
        if (batch.Ready.Task.IsCompleted) return false;
        if (FlyingMouseDropTarget.CaptureApplicationPaste() is not { } application)
        {
            Log(FlyingMouseEvent.ClipboardPasteSkipped, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "", FlyingMouseReason.Boundary);
            return false;
        }
        if (Interlocked.Exchange(ref batch.Queued, 1) == 0)
            _ui.BeginInvoke(DispatcherPriority.Send, () => { batch.Delivery = PasteToApplicationAsync(batch, application); });
        return true;
    }

    internal bool QueueDirectoryPaste(Func<string?> resolve) =>
        _pasteBatch is { } batch && QueueDirectoryPaste(batch, resolve);

    private bool QueueDirectoryPaste(PasteBatch batch, Func<string?> resolve)
    {
        if (!ReferenceEquals(_pasteBatch, batch) || !MatchesFilePasteSequence(batch.Sequence)) return false;
        if (Interlocked.Exchange(ref batch.Queued, 1) != 0) return true;
        // Resolve the captured Shell target before requesting data, off the input hook thread.
        _ui.BeginInvoke(DispatcherPriority.Send, () => { batch.Delivery = PasteToDirectoryAsync(batch, resolve); });
        return true;
    }

    private async Task PasteToApplicationAsync(PasteBatch batch, FlyingMouseApplicationPasteTarget target)
    {
        try
        {
            if (_disposed || !ReferenceEquals(_pasteBatch, batch) || !StartFilePaste(batch)) return;
            Log(FlyingMouseEvent.ClipboardPasteQueued, operation: batch.Operation);
            Notice("已记录粘贴窗口 · 正在接收文件");
            var installed = await batch.Ready.Task;
            if (installed is null || !CanDeliverFilePaste(batch)) return;
            if (_progressOperation == batch.Operation) EndProgress();
            using var hold = _cache.Hold(installed.Directory);
            var token = batch.Stop?.Token ?? default;
            string failure = "无法定位原粘贴位置";
            if (target.Anchor is { } anchor)
            {
                try
                {
                    // Give the original target the verified local files through the same OLE loop as drag and drop.
                    using var drop = new FlyingMouseNativeDrag(Task.FromResult(installed.Paths), token, target: anchor);
                    drop.Release();
                    if (await drop.Completion == DragDropEffects.Copy)
                    {
                        _ = Task.Run(() => _cache.ReclaimAfterReadGrace(installed.Directory));
                        Log(FlyingMouseEvent.ClipboardPasteCopied, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "", operation: batch.Operation);
                        Notice("文件已交给目标应用");
                        return;
                    }
                    failure = drop.Failure ?? "目标应用未接收文件";
                }
                catch (Exception e) when (ClipboardError(e) && !token.IsCancellationRequested)
                {
                    Log(FlyingMouseEvent.ClipboardPasteFailed, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "", error: e);
                    failure = "目标应用交付未完成";
                }
            }
            if (CanDeliverFilePaste(batch))
                OfferFileDelivery(batch, installed, $"{failure}，请恢复原窗口后重新交付，或放弃");
        }
        catch (OperationCanceledException) when (batch.Stop?.IsCancellationRequested == true) { }
        finally { FinishFilePaste(batch); Interlocked.Exchange(ref batch.Queued, 0); }
    }

    private bool IsPublishedClipboardCurrent(InstalledFiles files) => _clipboard.Sequence == files.Sequence;

    private bool TryClearPublishedClipboard(InstalledFiles files) => _clipboard.TryClear(files.Sequence);

    private void OfferFileDelivery(PasteBatch batch, InstalledFiles installed, string message)
    {
        Log(FlyingMouseEvent.ClipboardPasteFailed, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "", FlyingMouseReason.Boundary);
        Notice("未能在原目标交付 · 文件已接收");
        ShowDelivery(installed, message);
    }

    private async Task PasteToDirectoryAsync(PasteBatch batch, Func<string?> resolve)
    {
        InstalledFiles? installed = null;
        try
        {
            if (_disposed || !ReferenceEquals(_pasteBatch, batch) || !MatchesFilePasteSequence(batch.Sequence)) return;
            string? directory = resolve();
            batch.Destination = directory;
            Log(FlyingMouseEvent.ClipboardPasteQueued, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "",
                directory is null ? FlyingMouseReason.NotReady : FlyingMouseReason.None);
            if (!StartFilePaste(batch)) return;
            if (!batch.Ready.Task.IsCompleted)
                Notice(directory is null ? "原粘贴目录不可用 · 正在接收文件" : "已记录粘贴目录 · 正在接收文件");
            installed = await batch.Ready.Task;
            if (installed is null || !CanDeliverFilePaste(batch)) return;
            if (directory is null)
            {
                OfferFileDelivery(batch, installed, "无法读取原粘贴目录，请选择保存位置或放弃");
                return;
            }
            using var hold = _cache.Hold(installed.Directory);
            var token = batch.Stop?.Token ?? default;
            await Task.Run(() =>
            {
                using var pin = FlyingMouseDragFiles.PinDirectory(directory);
                return FlyingMouseDragFiles.CopyLocalTo(installed.Paths, directory, token);
            });
            if (installed.Published && ReferenceEquals(_installedFiles, installed) && _clipboard.Sequence == installed.Sequence)
            {
                // Keep the local cache valid while another application temporarily owns the clipboard lock.
                for (int attempt = 0; attempt != 8 && !_disposed && _clipboard.Sequence == installed.Sequence; attempt++)
                {
                    if (_clipboard.TryClear(installed.Sequence)) { _observed = _retrySequence = _clipboard.Sequence; break; }
                    await Task.Delay(100);
                }
            }
            if (!installed.Published || _clipboard.Sequence != installed.Sequence)
            {
                ForgetInstalled(installed);
                await Task.Run(() => ReclaimFiles(installed));
            }
            Log(FlyingMouseEvent.ClipboardPasteCopied, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "");
            Notice("跨机剪贴板文件已复制到目标目录");
        }
        catch (Exception e) when (ClipboardError(e) && batch.Stop?.IsCancellationRequested == true)
        {
            if (installed is not null) ReclaimFiles(installed);
            if (e is IOException { InnerException: OperationCanceledException }) Notice(e.Message);
        }
        catch (Exception e) when (ClipboardError(e))
        {
            Log(FlyingMouseEvent.ClipboardPasteFailed, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "", error: e);
            Notice("无法复制跨机剪贴板文件：" + e.Message);
            if (installed is { Published: false } && !_disposed)
            {
                ForgetInstalled(installed);
                ShowDelivery(installed, "无法复制到原目标目录，请重试或放弃");
            }
        }
        finally
        {
            FinishFilePaste(batch);
            batch.Destination = null;
            Interlocked.Exchange(ref batch.Queued, 0);
        }
    }

    private void ForgetInstalled(InstalledFiles installed)
    {
        if (ReferenceEquals(_installedFiles, installed)) _installedFiles = null;
        if (_pasteBatch is { Operation: var operation } batch && operation == Guid.Empty && batch.Ready.Task.IsCompletedSuccessfully && ReferenceEquals(batch.Ready.Task.Result, installed))
            _pasteBatch = null;
    }
    private void ReclaimFiles(InstalledFiles installed) => _cache.Retire(installed.Directory);

    private void DeliverFiles()
    {
        if (_deliveryWindow is { IsVisible: true } open) { open.Activate(); return; }
        if (_installedFiles is not { } installed || !installed.Paths.All(path => File.Exists(path) || Directory.Exists(path)))
        {
            MessageBox.Show("当前没有可交付的跨机剪贴板文件。", "飞鼠", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ShowDelivery(installed, "跨机剪贴板文件");
    }

    private void ShowDelivery(InstalledFiles installed, string message)
    {
        var hold = _cache.Hold(installed.Directory);
        try
        {
            _deliveryWindow = FlyingMouseDialogs.ShowFileDelivery(message, installed.Paths,
                destination => Task.Run(() =>
                {
                    using var pinned = FlyingMouseDragFiles.PinDirectory(destination);
                    FlyingMouseDragFiles.CopyLocalTo(installed.Paths, destination, default);
                }),
                (accepted, save) =>
                {
                    if (installed.Published && ReferenceEquals(_installedFiles, installed))
                    {
                        ForgetInstalled(installed);
                        if (TryClearPublishedClipboard(installed)) _observed = _retrySequence = _clipboard.Sequence;
                    }
                    _ = Task.Run(() =>
                    {
                        if (accepted && !save)
                        {
                            _cache.ReclaimAfterReadGrace(installed.Directory);
                        }
                        else ReclaimFiles(installed);
                        hold.Dispose();
                    });
                });
        }
        catch { hold.Dispose(); throw; }
    }

    private async Task SendBundleAsync(string peer, IPAddress address, IPAddress localAddress, FlyingMouseIdentity identity, bool host, ClipboardFetch fetch, ClipboardBundle bundle, CancellationToken token)
    {
        long started = Environment.TickCount64;
        var offer = new ClipboardOffer(fetch.Session, bundle.Id, bundle.Kind, bundle.Length, "");
        Log(FlyingMouseEvent.ClipboardSending, offer, peer);
        try
        {
        using var cacheRead = _cache.Hold(Path.GetDirectoryName(bundle.Path)!);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var client = new TcpClient(new IPEndPoint(localAddress, 0));
        await client.ConnectAsync(address, DataPort, deadline.Token);
        using var channel = await FlyingMouseChannel.OpenDataAsync(client, identity, host, false, deadline.Token);
        if (channel.PeerFingerprint != peer) throw new AuthenticationException("剪贴板数据端身份不一致。");
        await channel.SendAsync("clipboard-data", fetch, deadline.Token);
        using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token); readyTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        if ((await channel.ReceiveAsync(readyTimeout.Token)).Kind != "clipboard-data-ready") throw new AuthenticationException("剪贴板未获接收许可。");
        await using var input = new FileStream(bundle.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        await CopyAsync(input, channel.BulkStream, bundle.Length, deadline.Token);
        await channel.BulkStream.FlushAsync(deadline.Token);
        Log(FlyingMouseEvent.ClipboardSent, offer, peer, elapsed: Environment.TickCount64 - started);
        }
        catch (OperationCanceledException) { Log(FlyingMouseEvent.ClipboardCancelled, offer, peer, FlyingMouseReason.Cancelled); throw; }
        catch (Exception e) when (ClipboardError(e)) { Log(FlyingMouseEvent.ClipboardFailed, offer, peer, error: e); throw; }
    }
    internal static async Task<string> CopyAsync(Stream input, Stream output, long length, CancellationToken token, Action<long>? progress = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); byte[] buffer = new byte[65536];
        long copied = 0, reported = Environment.TickCount64;
        while (length > 0)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token); idle.CancelAfter(TimeSpan.FromSeconds(15));
            int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), idle.Token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("剪贴板数据未传完。");
            await output.WriteAsync(buffer.AsMemory(0, count), idle.Token).ConfigureAwait(false); hash.AppendData(buffer, 0, count); length -= count;
            copied += count;
            // Bound UI progress work independently of network throughput.
            if (progress is not null && (length == 0 || Environment.TickCount64 - reported >= 150))
            { reported = Environment.TickCount64; progress(copied); }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private void Safe(Func<Task> action) => _ = SafeAsync(action);
    private async Task SafeAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { Log(FlyingMouseEvent.ClipboardCancelled, reason: FlyingMouseReason.Cancelled); }
        catch (Exception e) when (ClipboardError(e)) { Log(FlyingMouseEvent.ClipboardFailed, error: e); if (!_disposed && _active) await _ui.InvokeAsync(() => Notice("剪贴板同步失败：" + e.Message)); }
    }
    private static bool ClipboardError(Exception e) => FlyingMouseController.Expected(e) || e is System.Runtime.InteropServices.ExternalException or System.Security.SecurityException or OverflowException;
    public void Dispose()
    {
        if (_disposed) return; _active = false; Invalidate(); _disposed = true; _timer.Stop(); _controller.Changed -= Refresh; _controller.ClipboardMessage -= Handle;
        if (_clipboard is FlyingMouseClipboardNative native) native.Changed -= Poll;
        _controller.DeliverClipboardFiles = null;
        _controller.TryPasteClipboardFiles = null;
        _controller.PrepareClipboardHandoff = null;
        _pasteBatch = null;
        _deliveryWindow?.Close();
        _revisionStop?.Cancel(); _sessionStop?.Cancel(); _network?.Cancel(); _listener?.Stop(); (_clipboard as IDisposable)?.Dispose();
    }
}
