using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TYSearch.Core.Lan;

public sealed class LanNode : IAsyncDisposable
{
    private readonly IPAddress _listenAddress;
    private readonly object _lifetimeGate = new();
    private readonly SemaphoreSlim _slots = new(10);
    private readonly SemaphoreSlim _fileSlots = new(8);
    private readonly ConcurrentDictionary<(string Peer, string Id), PendingForce> _forceOffers = new();
    private sealed class PendingForce
    {
        private readonly object _gate = new();
        private bool _resolved, _forced;
        public TaskCompletionSource<bool> Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool TryForce() { lock (_gate) { if (_resolved) return false; _forced = true; Signal.TrySetResult(true); return true; } }
        public bool Finish() { lock (_gate) { _resolved = true; return _forced; } }
    }
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private readonly ConcurrentDictionary<ReceiptKey, Receipt> _receipts = new();
    private readonly ConcurrentDictionary<(string PeerId, string Id, bool Incoming), bool> _transferModes = new();
    private readonly SemaphoreSlim[] _idLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly SemaphoreSlim[] _fileIdLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private Task? _acceptLoop;
    private long _handlerSequence;
    private readonly ConcurrentDictionary<long, (string Id, string Peer, bool Incoming, CancellationTokenSource Cancellation)> _transfers = new();
    private readonly ConcurrentDictionary<(string Peer, string Id, bool Incoming), string> _cancelReasons = new();
    private readonly object _commitGate = new();
    private readonly HashSet<(string Peer, string Id)> _committing = new();
    internal IPAddress ListenAddress => _listenAddress;
    public void CancelTransfer(string id)
    {
        foreach (var active in _transfers.Values.Where(v => v.Id == id))
            try { active.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    // Explicit cancellation carries the actor before the data connection closes.
    public async Task<bool> CancelTransferAsync(LanPeer peer, string id, bool outgoing, CancellationToken token = default)
    {
        LanWire.ValidateId(id);
        var active = _transfers.Values.Where(v => v.Id == id && v.Peer == peer.Id && v.Incoming == !outgoing).ToArray();
        if (active.Length == 0) return true;
        lock (_commitGate)
        {
            if (!outgoing && (_committing.Contains((peer.Id, id)) || FileState(peer, id)?.SavedPath is not null)) return false;
            _cancelReasons[(peer.Id, id, !outgoing)] = outgoing ? "SenderCanceled" : "ReceiverCanceled";
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, RunningToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var client = await ConnectAsync(peer, deadline.Token);
            var request = Frame("cancel", id, peer.Id); request.Kind = outgoing ? "sender" : "receiver";
            await LanWire.WriteAsync(client.GetStream(), request, deadline.Token);
            var reply = await LanWire.ReadAsync(client.GetStream(), deadline.Token); CheckReply(reply, id, peer);
            if (reply.Status is "Completed" or "Committing") { _cancelReasons.TryRemove((peer.Id, id, !outgoing), out _); return false; }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { /* Local cancellation still works offline. */ }
        foreach (var transfer in active)
            try { transfer.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }
    private static readonly SemaphoreSlim PublishGate = new(1);
    private readonly record struct ReceiptKey(string PeerId, string Id, string Kind);
    private sealed record Receipt(string State, string? SavedPath = null);

    public string Id { get; }
    public string Name { get; set; }
    public int Port { get; private set; }
    public string DefaultReceiveDirectory { get; set; }
    public Func<LanPeer, string, string, Task>? OnMessage { get; set; }
    public Func<TransferOffer, CancellationToken, Task<ReceiveDecision?>>? AcceptOffer { get; set; }
    public Func<string, string?>? GetReceiptStatus { get; set; }
    public Func<string, string, string, string?>? GetScopedReceiptStatus { get; set; }
    public Func<TransferProgress, Task>? OnTransferCompleted { get; set; }
    public event Action<LanPeer>? PeerSeen;
    public event Action<string, string>? ReceiptReceived;
    public event Action<string, string, string>? ScopedReceiptReceived;
    public event Action<TransferProgress>? Progress;

    public LanNode(string id, string name, string defaultReceiveDirectory, int port = 42042, IPAddress? listenAddress = null)
    {
        LanWire.ValidateId(id);
        if (port < 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        Id = id; Name = name; DefaultReceiveDirectory = defaultReceiveDirectory; Port = port;
        _listenAddress = listenAddress ?? IPAddress.Any;
    }
    public void Start()
    {
        lock (_lifetimeGate)
        {
            if (_lifetime != null) return;
            var listener = new TcpListener(_listenAddress, Port);
            listener.Start(16);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener; _lifetime = new CancellationTokenSource();
            _acceptLoop = AcceptLoopAsync(listener, _lifetime.Token);
        }
    }
    public async Task StopAsync()
    {
        Task? loop; CancellationTokenSource? lifetime;
        lock (_lifetimeGate)
        {
            lifetime = _lifetime; if (lifetime == null) return;
            lifetime.Cancel(); _listener?.Stop(); loop = _acceptLoop;
        }
        if (loop != null) { try { await loop; } catch (OperationCanceledException) { } catch (SocketException) { } }
        await Task.WhenAll(_handlers.Values);
        lock (_lifetimeGate) { _lifetime = null; _listener = null; _acceptLoop = null; }
        lifetime.Dispose();
    }
    public ValueTask DisposeAsync() => new(StopAsync());
    private CancellationToken RunningToken => _lifetime?.Token ?? throw new InvalidOperationException("LAN node is not running.");
    internal void NotifyPeer(LanPeer peer) { if (peer.Id != Id) Raise(PeerSeen, peer); }
    private LanFrame Frame(string type, string id, string? recipientId = null) => new() { Type = type, Id = id, SenderId = Id, RecipientId = recipientId, Name = Name.Length > 128 ? Name[..128] : Name, Port = Port };
    private static void Raise<T>(Action<T>? handlers, T value) { if (handlers == null) return; foreach (Action<T> handler in handlers.GetInvocationList()) { try { handler(value); } catch { /* Observers cannot break protocol acknowledgments. */ } } }
    private void ReceiptEvent(string peerId, string id, string state) { if (ScopedReceiptReceived != null) foreach (Action<string, string, string> handler in ScopedReceiptReceived.GetInvocationList()) { try { handler(peerId, id, state); } catch { } } if (ReceiptReceived == null) return; foreach (Action<string, string> handler in ReceiptReceived.GetInvocationList()) { try { handler(id, state); } catch { } } }
    private void Report(LanPeer peer, string id, bool incoming, TransferManifest manifest, long bytes, string state, TransferEntry? file = null, long fileBytes = 0, string? saved = null)
    {
        if ((state is "Canceled" or "Failed" || state == "Unknown" && !incoming) && _cancelReasons.TryGetValue((peer.Id, id, incoming), out var reason)) state = reason;
        Raise(Progress, new TransferProgress(id, peer.Id, incoming, bytes, manifest.TotalBytes, file?.RelativePath ?? manifest.Entries.FirstOrDefault()?.RelativePath, fileBytes, file?.Length ?? 0, state, saved, _transferModes.TryGetValue((peer.Id, id, incoming), out var forced) && forced));
    }
    private ReceiptKey Key(LanPeer peer, string id, string kind = "message") => new(peer.Id, id, kind);
    private string? DurableState(LanPeer peer, string id, string kind) => GetScopedReceiptStatus != null ? GetScopedReceiptStatus(peer.Id, kind, id) : GetReceiptStatus?.Invoke(id);
    private void Remember(ReceiptKey key, Receipt value)
    {
        // Journal callbacks provide durable message state after the bounded hot cache expires.
        if (_receipts.Count >= 20000) foreach (var item in _receipts.Keys.Take(1000)) _receipts.TryRemove(item, out _);
        _receipts[key] = value;
    }
    private string? MessageState(LanPeer peer, string id)
    {
        var durable = DurableState(peer, id, "message");
        if (durable is not ("Delivered" or "Read")) durable = null;
        if (durable is "Read") return durable;
        return _receipts.TryGetValue(Key(peer, id), out var receipt) ? receipt.State : durable;
    }
    private Receipt? FileState(LanPeer peer, string id)
    {
        if (DurableState(peer, id, "file") == "Completed") return new Receipt("Completed");
        return _receipts.TryGetValue(Key(peer, id, "file"), out var value) ? value : null;
    }
    private async Task<TcpClient> ConnectAsync(LanPeer peer, CancellationToken ct)
    {
        if (peer.Port is < 1 or > 65535 || !IPAddress.TryParse(peer.Address, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new InvalidDataException("Invalid IPv4 peer endpoint.");
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(address, peer.Port, deadline.Token); return client;
        }
        catch { client.Dispose(); throw; }
    }
    public async Task SendMessageAsync(LanPeer peer, string id, string text, CancellationToken ct = default)
    {
        LanWire.ValidateId(id);
        if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) > 64 * 1024) throw new InvalidDataException("Message must contain 1 to 65536 UTF-8 bytes.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, RunningToken);
        using var client = await ConnectAsync(peer, linked.Token);
        var frame = Frame("message", id, peer.Id); frame.Text = text;
        await LanWire.WriteAsync(client.GetStream(), frame, linked.Token);
        var ack = await LanWire.ReadAsync(client.GetStream(), linked.Token);
        CheckReply(ack, id, peer);
        if (ack.Status is not ("Delivered" or "Read")) throw new IOException("Message was not durably acknowledged.");
        ReceiptEvent(peer.Id, id, ack.Status);
    }
    public async Task SendReadReceiptAsync(LanPeer peer, string id, CancellationToken ct = default)
    {
        LanWire.ValidateId(id); Remember(Key(peer, id), new Receipt("Read"));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, RunningToken);
        using var client = await ConnectAsync(peer, linked.Token);
        await LanWire.WriteAsync(client.GetStream(), Frame("read", id, peer.Id), linked.Token);
        CheckReply(await LanWire.ReadAsync(client.GetStream(), linked.Token), id, peer);
    }
    public Task<string?> QueryReceiptAsync(LanPeer peer, string id, CancellationToken ct = default) => QueryReceiptCoreAsync(peer, id, null, ct);
    public Task<string?> QueryReceiptAsync(LanPeer peer, string id, string kind, CancellationToken ct = default)
    {
        if (kind is not ("message" or "file")) throw new ArgumentException("Use message or file receipt kind.", nameof(kind));
        return QueryReceiptCoreAsync(peer, id, kind, ct);
    }
    private async Task<string?> QueryReceiptCoreAsync(LanPeer peer, string id, string? kind, CancellationToken ct)
    {
        LanWire.ValidateId(id);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, RunningToken);
        using var client = await ConnectAsync(peer, linked.Token);
        var query = Frame("query", id, peer.Id); query.Kind = kind;
        await LanWire.WriteAsync(client.GetStream(), query, linked.Token);
        var ack = await LanWire.ReadAsync(client.GetStream(), linked.Token); CheckReply(ack, id, peer);
        if (ack.Status is "Delivered" or "Read") ReceiptEvent(peer.Id, id, ack.Status);
        return ack.Status;
    }
    private void CheckReply(LanFrame reply, string id, LanPeer peer)
    {
        if (reply.Id != id || reply.Type != "ack" || reply.SenderId != peer.Id || reply.RecipientId != Id) throw new InvalidDataException("Mismatched acknowledgment.");
        if (reply.Status == "Failed") throw new IOException("Peer could not complete the operation.");
    }
    // Upgrade the existing waiting invitation without creating a second file record.
    public async Task<bool> PromoteTransferAsync(LanPeer peer, string id, CancellationToken ct = default)
    {
        LanWire.ValidateId(id);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, RunningToken);
        using var client = await ConnectAsync(peer, linked.Token);
        await LanWire.WriteAsync(client.GetStream(), Frame("force", id, peer.Id), linked.Token);
        var ack = await LanWire.ReadAsync(client.GetStream(), linked.Token); CheckReply(ack, id, peer);
        if (ack.Status != "Accepted") return false;
        _transferModes[(peer.Id, id, false)] = true; return true;
    }

    public async Task SendFilesAsync(LanPeer peer, TransferManifest manifest, bool forced, string id, CancellationToken ct = default)
    {
        LanWire.ValidateId(id); ArgumentNullException.ThrowIfNull(manifest);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, RunningToken);
        var awaitingCompletion = false;
        long bytes = 0;
        var transferKey = Interlocked.Increment(ref _handlerSequence);
        _transfers[transferKey] = (id, peer.Id, false, linked);
        _transferModes[(peer.Id, id, false)] = forced;
        try
        {
            using var client = await ConnectAsync(peer, linked.Token);
            using var cancelSocket = linked.Token.Register(client.Dispose);
            var stream = client.GetStream(); var offer = Frame("files", id, peer.Id);
            offer.Forced = forced; offer.Entries = manifest.Entries.ToArray();
            Report(peer, id, false, manifest, 0, "Waiting");
            await LanWire.WriteAsync(stream, offer, linked.Token);
            var accepted = await LanWire.ReadAsync(stream, linked.Token, TimeSpan.FromMinutes(10)); CheckReply(accepted, id, peer);
            if (accepted.Status == "Completed") { Report(peer, id, false, manifest, manifest.TotalBytes, "Completed", saved: accepted.SavedPath); return; }
            if (accepted.Status == "Skipped") { Report(peer, id, false, manifest, 0, "Skipped"); return; }
            if (accepted.Status == "Rejected") { Report(peer, id, false, manifest, 0, "Rejected"); throw new TransferRejectedException(); }
            if (accepted.Status == "Unknown") awaitingCompletion = true;
            if (accepted.Status != "Accepted") throw new IOException("Transfer was not accepted.");
            Report(peer, id, false, manifest, bytes, "Accepted");
            foreach (var entry in manifest.Entries.Where(e => !e.IsDirectory))
            {
                if (entry.SourcePath == null) throw new InvalidDataException("Source path is unavailable.");
                SafePaths.CheckExistingAncestors(entry.SourcePath);
                await using var source = new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (source.Length != entry.Length || (entry.ModifiedUtc is { } modified && File.GetLastWriteTimeUtc(entry.SourcePath) != modified.UtcDateTime)) throw new IOException("Source file changed after its invitation.");
                var hash = await CopyHashedAsync(source, stream, entry.Length, linked.Token, count => { bytes += count; }, current => Report(peer, id, false, manifest, bytes, "Transferring", entry, current));
                var trailer = Frame("hash", id, peer.Id); trailer.Hash = hash;
                await LanWire.WriteAsync(stream, trailer, linked.Token);
            }
            awaitingCompletion = true;
            Report(peer, id, false, manifest, bytes, "Verifying");
            var complete = await LanWire.ReadAsync(stream, linked.Token, TimeSpan.FromMinutes(2));
            if (complete.Status == "Failed") awaitingCompletion = false;
            CheckReply(complete, id, peer);
            if (complete.Status != "Completed") throw new IOException("Receiver did not confirm completion.");
            Report(peer, id, false, manifest, bytes, "Completed", saved: complete.SavedPath);
        }
        catch (TransferRejectedException) { throw; }
        catch { Report(peer, id, false, manifest, bytes, awaitingCompletion ? "Unknown" : linked.IsCancellationRequested ? "Canceled" : "Failed"); throw; }
        finally { _transfers.TryRemove(transferKey, out var ignored); _transferModes.TryRemove((peer.Id, id, false), out var mode); _cancelReasons.TryRemove((peer.Id, id, false), out _); }
    }
    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await _slots.WaitAsync(ct);
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch { _slots.Release(); throw; }
            var key = Interlocked.Increment(ref _handlerSequence);
            var task = HandleClientAsync(client, ct); _handlers[key] = task;
            _ = task.ContinueWith(_ => { _handlers.TryRemove(key, out var ignored); _slots.Release(); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (var cancelSocket = ct.Register(client.Dispose))
        {
            LanFrame? request = null;
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream(); request = await LanWire.ReadAsync(stream, ct);
                LanWire.ValidateId(request.Id); LanWire.ValidateId(request.SenderId);
                if (request.RecipientId != Id) throw new InvalidDataException("This endpoint is a different stable device.");
                if ((request.Name == null || request.Name.Length > 128) || request.Port is < 1 or > 65535) throw new InvalidDataException("Invalid sender descriptor.");
                var peer = new LanPeer(request.SenderId, request.Name, ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString(), request.Port, DateTimeOffset.UtcNow);
                NotifyPeer(peer);
                // Control requests bypass file identity locks and reserved file slots.
                if (request.Type == "force")
                {
                    var reply = Frame("ack", request.Id, peer.Id);
                    reply.Status = _forceOffers.TryGetValue((peer.Id, request.Id), out var signal) && signal.TryForce() ? "Accepted" : "Unavailable";
                    await LanWire.WriteAsync(stream, reply, ct); return;
                }
                if (request.Type == "cancel")
                {
                    if (request.Kind is not ("sender" or "receiver")) throw new InvalidDataException("Invalid cancellation actor.");
                    var reply = Frame("ack", request.Id, peer.Id);
                    var incoming = request.Kind == "sender";
                    lock (_commitGate)
                    {
                        var receipt = incoming ? FileState(peer, request.Id) : null;
                        if (incoming && receipt?.State == "Completed") reply.Status = "Completed";
                        else if (incoming && (_committing.Contains((peer.Id, request.Id)) || receipt?.SavedPath is not null)) reply.Status = "Committing";
                        else
                        {
                            var active = _transfers.Values.Where(v => v.Id == request.Id && v.Peer == peer.Id && v.Incoming == incoming).ToArray();
                            reply.Status = active.Length == 0 ? "Unavailable" : "Accepted";
                            if (active.Length > 0) _cancelReasons[(peer.Id, request.Id, incoming)] = incoming ? "SenderCanceled" : "ReceiverCanceled";
                            foreach (var transfer in active)
                                try { transfer.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
                        }
                    }
                    await LanWire.WriteAsync(stream, reply, ct); return;
                }
                // Pending file decisions must never hold the message deduplication gates.
                var gates = request.Type == "files" ? _fileIdLocks : _idLocks;
                var gate = gates[(uint)Key(peer, request.Id, request.Type).GetHashCode() % (uint)gates.Length];
                var fileSlot = request.Type == "files";
                if (fileSlot && !await _fileSlots.WaitAsync(0, ct)) throw new IOException("Receiver file queue is full.");
                var entered = false;
                try
                {
                    await gate.WaitAsync(ct); entered = true;
                    var ack = Frame("ack", request.Id, request.SenderId);
                    switch (request.Type)
                    {
                        case "message":
                            if (string.IsNullOrEmpty(request.Text) || Encoding.UTF8.GetByteCount(request.Text) > 64 * 1024) throw new InvalidDataException("Invalid message length.");
                            var status = MessageState(peer, request.Id);
                            if (status is not ("Delivered" or "Read"))
                            {
                                if (OnMessage == null) throw new IOException("No durable message consumer.");
                                await OnMessage(peer, request.Id, request.Text).WaitAsync(TimeSpan.FromSeconds(20), ct);
                                status = MessageState(peer, request.Id) == "Read" ? "Read" : "Delivered";
                                Remember(Key(peer, request.Id), new Receipt(status));
                            }
                            ack.Status = status; break;
                        case "read":
                            ReceiptEvent(peer.Id, request.Id, "Read"); ack.Status = "Read"; break;
                        case "query":
                            if (request.Kind is not (null or "message" or "file")) throw new InvalidDataException("Invalid receipt kind.");
                            var messageState = request.Kind == "file" ? null : MessageState(peer, request.Id);
                            var fileState = request.Kind == "message" ? null : FileState(peer, request.Id);
                            ack.Status = messageState != null && fileState != null ? "Unknown" : messageState ?? fileState?.State;
                            ack.SavedPath = fileState?.SavedPath;
                            break;
                        case "files":
                            await ReceiveFilesAsync(client, peer, request, ct);
                            return;
                        default: throw new InvalidDataException("Unknown operation.");
                    }
                    await LanWire.WriteAsync(stream, ack, ct);
                }
                finally { if (entered) gate.Release(); if (fileSlot) _fileSlots.Release(); }
            }
            catch
            {
                if (request != null && !ct.IsCancellationRequested)
                {
                    try { var ack = Frame("ack", request.Id, request.SenderId); ack.Status = "Failed"; await LanWire.WriteAsync(client.GetStream(), ack, ct); }
                    catch { /* Disconnects are reported to the initiating operation. */ }
                }
            }
        }
    }
    private async Task ReceiveFilesAsync(TcpClient client, LanPeer peer, LanFrame offer, CancellationToken ct)
    {
        var manifest = new TransferManifest(offer.Entries ?? throw new InvalidDataException("Missing manifest."));
        var stream = client.GetStream(); var ack = Frame("ack", offer.Id, peer.Id);
        if (_receipts.TryGetValue(Key(peer, offer.Id, "file"), out var receipt))
        { ack.Status = receipt.State; ack.SavedPath = receipt.SavedPath; await LanWire.WriteAsync(stream, ack, ct); return; }
        if (DurableState(peer, offer.Id, "file") == "Completed")
        { ack.Status = "Completed"; await LanWire.WriteAsync(stream, ack, ct); return; }
        string? staging = null; long bytes = 0;
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cancelSocket = transfer.Token.Register(client.Dispose);
        var transferKey = Interlocked.Increment(ref _handlerSequence);
        _transfers[transferKey] = (offer.Id, peer.Id, true, transfer);
        _transferModes[(peer.Id, offer.Id, true)] = offer.Forced;
        var completed = false;
        var published = false;
        try
        {
            Report(peer, offer.Id, true, manifest, 0, "Waiting");
            ReceiveDecision? decision;
            if (offer.Forced) decision = new ReceiveDecision(DefaultReceiveDirectory);
            else
            {
                transfer.CancelAfter(TimeSpan.FromMinutes(10));
                using var watchLifetime = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token);
                var watch = WatchDisconnectAsync(client, transfer, watchLifetime.Token);
                var force = new PendingForce();
                using var choiceLifetime = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token);
                if (!_forceOffers.TryAdd((peer.Id, offer.Id), force)) throw new IOException("Transfer invitation is already pending.");
                Task<ReceiveDecision?>? choice = null;
                try
                {
                    choice = AcceptOffer?.Invoke(new TransferOffer(offer.Id, peer, manifest, false), choiceLifetime.Token) ?? Task.FromResult<ReceiveDecision?>(null);
                    await Task.WhenAny(choice, force.Signal.Task).WaitAsync(transfer.Token);
                    _forceOffers.TryRemove((peer.Id, offer.Id), out _);
                    if (force.Finish())
                    {
                        offer.Forced = true; _transferModes[(peer.Id, offer.Id, true)] = true;
                        choiceLifetime.Cancel();
                        try { await choice.WaitAsync(choiceLifetime.Token); } catch (OperationCanceledException) { }
                        decision = new ReceiveDecision(DefaultReceiveDirectory);
                    }
                    else decision = await choice;
                }
                finally
                {
                    _forceOffers.TryRemove((peer.Id, offer.Id), out _); choiceLifetime.Cancel();
                    if (choice != null)
                    {
                        try { await choice.WaitAsync(choiceLifetime.Token); } catch (OperationCanceledException) { }
                        _ = choice.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                    watchLifetime.Cancel(); await watch; transfer.CancelAfter(Timeout.InfiniteTimeSpan);
                }

            }
            if (decision == null)
            { ack.Status = "Rejected"; await LanWire.WriteAsync(stream, ack, ct); Report(peer, offer.Id, true, manifest, 0, "Rejected"); return; }
            if (decision.Skip)
            { ack.Status = "Skipped"; await LanWire.WriteAsync(stream, ack, ct); Report(peer, offer.Id, true, manifest, 0, "Skipped"); return; }
            if (decision.SingleFileName != null)
            {
                if (manifest.Entries.Count != 1 || manifest.Entries[0].IsDirectory) throw new InvalidDataException("Save-as name requires one file.");
                SafePaths.ValidateName(decision.SingleFileName);
            }
            var destination = Path.GetFullPath(decision.Directory);
            SafePaths.CheckExistingAncestors(destination); Directory.CreateDirectory(destination); SafePaths.CheckExistingAncestors(destination);
            staging = Path.Combine(destination, ".tysearch-part-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
            ack.Status = "Accepted"; await LanWire.WriteAsync(stream, ack, transfer.Token);
            Report(peer, offer.Id, true, manifest, 0, "Accepted");
            foreach (var entry in manifest.Entries)
            {
                var path = SafePaths.Under(staging, decision.SingleFileName ?? entry.RelativePath);
                if (entry.IsDirectory) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!); SafePaths.CheckExistingAncestors(path);
                string hash;
                await using (var output = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 128 * 1024, PreallocationSize = entry.Length }))
                {
                    hash = await CopyHashedAsync(stream, output, entry.Length, transfer.Token, count => { bytes += count; }, current => Report(peer, offer.Id, true, manifest, bytes, "Transferring", entry, current));
                    await output.FlushAsync(transfer.Token);
                    output.Flush(true);
                }
                Report(peer, offer.Id, true, manifest, bytes, "Verifying", entry, entry.Length);
                var trailer = await LanWire.ReadAsync(stream, transfer.Token);
                if (trailer.Type != "hash" || trailer.Id != offer.Id || trailer.SenderId != peer.Id || trailer.RecipientId != Id || !string.Equals(hash, trailer.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("File SHA256 does not match.");
            }
            // Publication is a commit boundary: explicit cancellation cannot undo it.
            lock (_commitGate)
            {
                transfer.Token.ThrowIfCancellationRequested();
                if (_cancelReasons.ContainsKey((peer.Id, offer.Id, true))) throw new OperationCanceledException("Transfer canceled before publication.");
                _committing.Add((peer.Id, offer.Id));
            }
            var saved = await PublishAsync(staging, destination, manifest, decision.SingleFileName, transfer.Token, decision); staging = null;
            published = true;
            Remember(Key(peer, offer.Id, "file"), new Receipt("Unknown", saved));
            var result = new TransferProgress(offer.Id, peer.Id, true, bytes, manifest.TotalBytes, manifest.Entries.FirstOrDefault()?.RelativePath, 0, 0, "Completed", saved, offer.Forced);
            if (OnTransferCompleted != null) await OnTransferCompleted(result).WaitAsync(TimeSpan.FromSeconds(20), ct);
            Remember(Key(peer, offer.Id, "file"), new Receipt("Completed", saved));
            completed = true;
            Report(peer, offer.Id, true, manifest, bytes, "Completed", saved: saved);
            ack.Status = "Completed"; ack.SavedPath = saved;
            await LanWire.WriteAsync(stream, ack, transfer.Token);
        }
        catch
        {
            if (!completed)
            {
                Report(peer, offer.Id, true, manifest, bytes, published ? "Unknown" : transfer.IsCancellationRequested ? "Canceled" : "Failed");
                if (!transfer.IsCancellationRequested)
                    try { ack.Status = published ? "Unknown" : "Failed"; await LanWire.WriteAsync(stream, ack, transfer.Token); } catch { }
            }
            throw;
        }
        finally
        {
            _transfers.TryRemove(transferKey, out var ignored);
            lock (_commitGate) _committing.Remove((peer.Id, offer.Id));
            _transferModes.TryRemove((peer.Id, offer.Id, true), out var mode);
            _cancelReasons.TryRemove((peer.Id, offer.Id, true), out _);
            transfer.Cancel();
            if (staging != null) { try { SafePaths.CheckExistingAncestors(staging); Directory.Delete(staging, true); } catch { /* Never traverse a replaced receive path during cleanup. */ } }
        }
    }
    private static async Task WatchDisconnectAsync(TcpClient client, CancellationTokenSource transfer, CancellationToken watchToken)
    {
        try
        {
            while (!watchToken.IsCancellationRequested)
            {
                await Task.Delay(250, watchToken);
                if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0) { transfer.Cancel(); break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { transfer.Cancel(); }
        catch (SocketException) { transfer.Cancel(); }
    }
    private static async Task<string> CopyHashedAsync(Stream input, Stream output, long length, CancellationToken ct, Action<int> count, Action<long> progress)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long position = 0; long lastReport = Environment.TickCount64;
        try
        {
            while (position < length)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - position)), idle.Token);
                if (read == 0) throw new EndOfStreamException("Transfer ended before advertised length.");
                await output.WriteAsync(buffer.AsMemory(0, read), idle.Token);
                hash.AppendData(buffer, 0, read); position += read; count(read);
                if (position == length || Environment.TickCount64 - lastReport >= 100) { progress(position); lastReport = Environment.TickCount64; }
            }
            if (length == 0) progress(0);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    private static void ValidateStagedTree(string staging, TransferManifest manifest, string? singleName)
    {
        var expected = new Dictionary<string, (bool Directory, long Length)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Entries)
        {
            var relative = singleName ?? entry.RelativePath; expected[relative] = (entry.IsDirectory, entry.Length);
            for (var parent = Path.GetDirectoryName(relative.Replace('/', Path.DirectorySeparatorChar)); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent)) expected.TryAdd(parent.Replace(Path.DirectorySeparatorChar, '/'), (true, 0));
        }
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var pending = new Stack<string>(); pending.Push(staging);
        while (pending.Count != 0)
        {
            var directory = pending.Pop(); SafePaths.CheckExistingAncestors(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                SafePaths.CheckExistingAncestors(path); var relative = Path.GetRelativePath(staging, path).Replace(Path.DirectorySeparatorChar, '/');
                var isDirectory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
                if (!expected.TryGetValue(relative, out var entry) || entry.Directory != isDirectory || (!isDirectory && new FileInfo(path).Length != entry.Length)) throw new InvalidDataException("Staged content changed before publication.");
                actual.Add(relative); if (isDirectory) pending.Push(path);
            }
        }
        if (actual.Count != expected.Count) throw new InvalidDataException("Staged content is incomplete.");
    }
    internal static async Task<string> PublishAsync(string staging, string destination, TransferManifest manifest, string? singleName, CancellationToken ct, ReceiveDecision? decision = null)
    {
        await PublishGate.WaitAsync(ct);
        var published = new List<(string Final, string Staged)>();
        try
        {
            SafePaths.CheckExistingAncestors(destination); SafePaths.CheckExistingAncestors(staging);
            ValidateStagedTree(staging, manifest, singleName);
            if (decision?.ConflictPolicy == FileConflictPolicy.Replace)
            {
                if (manifest.Entries.Count != 1 || manifest.Entries[0].IsDirectory || decision.ExistingFile is not { } expected)
                    throw new InvalidDataException("Replacement requires one existing file and an explicit confirmation.");
                var name = singleName ?? manifest.Entries[0].RelativePath;
                var target = SafePaths.Under(destination, name); SafePaths.CheckExistingAncestors(target);
                if (!string.Equals(Path.GetFullPath(expected.Path), target, StringComparison.OrdinalIgnoreCase) || !File.Exists(target) || ExistingFileIdentity.Capture(target) != expected)
                    throw new IOException("The existing target changed; choose the receive action again.");
                ct.ThrowIfCancellationRequested();
                // Keep the old file intact until a complete, verified same-volume atomic replacement.
                File.Replace(SafePaths.Under(staging, name), target, null);
                Directory.Delete(staging); return target;
            }
            foreach (var source in Directory.EnumerateFileSystemEntries(staging))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(source); var isDirectory = Directory.Exists(source);
                var stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name); var extension = isDirectory ? "" : Path.GetExtension(name);
                for (var collision = 1; ; collision++)
                {
                    var suffix = $" ({collision})";
                    var safeExtension = extension[..Math.Min(extension.Length, Math.Max(0, 254 - suffix.Length))].TrimEnd(' ', '.');
                    var safeStem = stem[..Math.Min(stem.Length, 255 - suffix.Length - safeExtension.Length)];
                    var target = SafePaths.Under(destination, collision == 1 ? name : safeStem + suffix + safeExtension);
                    if (Path.Exists(target)) continue;
                    try { if (isDirectory) Directory.Move(source, target); else File.Move(source, target); published.Add((target, source)); break; }
                    catch (IOException) when (Path.Exists(target)) { }
                }
            }
            Directory.Delete(staging);
            return published.Count == 1 ? published[0].Final : destination;
        }
        catch
        {
            // Roll back whole roots if publishing a later root fails.
            foreach (var item in published.AsEnumerable().Reverse())
            {
                try { SafePaths.CheckExistingAncestors(item.Final); if (Directory.Exists(item.Final)) Directory.Move(item.Final, item.Staged); else File.Move(item.Final, item.Staged); } catch { }
            }
            throw;
        }
        finally { PublishGate.Release(); }
    }
}

public sealed class TransferRejectedException : IOException
{
    public TransferRejectedException() : base("The receiver rejected the transfer.") { }
}











