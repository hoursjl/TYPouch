using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace TYPouch.Core.Lan.ThirdParty;

// Owns NWT sockets independently of TYPouch and IPMSG. Serialize ENet access under _gate.
public sealed partial class NwtAdapter : IAsyncDisposable
{
    private sealed class Session(int socket, IPEndPoint endpoint, NwtEnetPeer peer, string? user)
    {
        public int Socket { get; } = socket;
        public IPEndPoint Endpoint { get; } = endpoint;
        public NwtEnetPeer Peer { get; } = peer;
        public string Tag { get; } = Guid.NewGuid().ToString("N");
        public string? User { get; set; } = user;
        public LanPeer? Identity { get; set; }
        public bool Introduced { get; set; }
        public bool RemoteIntroduced { get; set; }
        public bool ProfileSent { get; set; }
        public bool ReadySent { get; set; }
        public bool Ready { get; set; }
        public long LastSeen { get; set; }
        public long HeartbeatAt { get; set; }
        public uint ConnectId { get; set; }
    }
    private sealed class SentMessage(Session session, string id)
    {
        public Session Session { get; } = session;
        public string Id { get; } = id;
        public TaskCompletionSource<bool> Ack { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Created { get; } = Environment.TickCount64;
    }
    private sealed class ReceivedMessage(Session session, ulong number, bool wantsReceipt)
    {
        public Session Session { get; } = session;
        public ulong Number { get; } = number;
        public bool WantsReceipt { get; } = wantsReceipt;
        public bool Saved { get; set; }
        public bool Read { get; set; }
    }
    private readonly object _gate = new();
    private readonly IPAddress _address;
    private readonly string _user;
    private readonly byte[] _instance = new byte[65];
    private readonly List<UdpClient> _sockets = [];
    private readonly Dictionary<(int Socket, ushort Id), Session> _sessions = [];
    private readonly Dictionary<string, Session> _routes = [];
    private readonly Dictionary<string, (string User, int Port, long Seen)> _discoveries = [];
    private readonly ConcurrentDictionary<ulong, SentMessage> _sentMessages = new();
    private readonly ConcurrentDictionary<string, ReceivedMessage> _receivedMessages = new();
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private readonly SemaphoreSlim _handlerSlots = new(16);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Task? _pump;
    private Task? _dispose;
    private int _nextPeer;
    private long _nextHandler;
    private long _number = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
    private bool _started;
    public string Name { get; set; }
    public int Port { get; }
    public int FilePort => Port + 2;
    public Func<LanPeer, string, string, Task>? OnMessage { get; set; }
    public event Action<LanPeer>? PeerSeen;
    public event Action<string, string, string>? ReceiptReceived;
    public event Action<string>? Error;

    public NwtAdapter(string deviceId, string name, int port = 9011, IPAddress? address = null)
    {
        if (port is < 1024 or > 65533) throw new ArgumentOutOfRangeException(nameof(port), "内网通端口需为1024至65533，并使用后续两个端口。");
        if (name.Length is < 1 or > 40 || name.Any(char.IsControl)) throw new ArgumentException("Invalid NWT display name.", nameof(name));
        _user = Guid.TryParse(deviceId, out var guid) ? guid.ToString("N") : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId)))[..32].ToLowerInvariant();
        Name = name; Port = port; _address = address ?? IPAddress.Any;
        Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N")).CopyTo(_instance, 0);
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
            if (_started) return;
            try
            {
                foreach (var port in new[] { Port, Port + 1, 0 })
                {
                    var socket = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true, EnableBroadcast = true };
                    try { socket.Client.Bind(new IPEndPoint(_address, port)); _sockets.Add(socket); }
                    catch { socket.Dispose(); throw; }
                }
                StartFileListener();
                _started = true;
                _pump = Task.Run(PumpAsync);
            }
            catch { foreach (var socket in _sockets) socket.Dispose(); _sockets.Clear(); _fileListener?.Stop(); throw; }
        }
    }

    private NwtDiscoveryPacket Discovery(uint operation) => NwtDiscoveryPacket.Create(operation, NwtDiscoveryPacket.ApplicationMarker,
        IPAddress.Broadcast, "#3#4#4", _user, _instance, 500, (ushort)((IPEndPoint)_sockets[2].Client.LocalEndPoint!).Port, 0);

    public Task DiscoverAsync(IPEndPoint endpoint, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (endpoint.AddressFamily != AddressFamily.InterNetwork || endpoint.Port is < 1024 or > 65533) throw new ArgumentException("Invalid NWT endpoint.");
        lock (_gate) { EnsureRunning(); _sockets[0].Send(Discovery(1).Encode(), endpoint); }
        return Task.CompletedTask;
    }

    public async Task RefreshAsync(IEnumerable<string> extraSubnets, CancellationToken token = default)
    {
        var hosts = extraSubnets.Select(LanSubnet.Parse).SelectMany(s => s.Hosts()).Distinct().Take(4097).ToArray();
        if (hosts.Length > 4096) throw new ArgumentException("Too many NWT discovery hosts.");
        var endpoints = hosts.Select(h => new IPEndPoint(h, Port)).ToList();
        if (!IPAddress.IsLoopback(_address))
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties properties;
                try { properties = nic.GetIPProperties(); } catch (NetworkInformationException) { continue; }
                foreach (var item in properties.UnicastAddresses)
                {
                    if (item.Address.AddressFamily != AddressFamily.InterNetwork || item.IPv4Mask is null) continue;
                    var address = item.Address.GetAddressBytes(); var mask = item.IPv4Mask.GetAddressBytes();
                    for (var i = 0; i < 4; i++) address[i] |= (byte)~mask[i];
                    endpoints.Add(new(new IPAddress(address), Port));
                }
            }
        }
        lock (_gate) endpoints.AddRange(_discoveries.Select(p => new IPEndPoint(IPAddress.Parse(p.Key), p.Value.Port)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        foreach (var endpoint in endpoints.Distinct())
        {
            try { await DiscoverAsync(endpoint, linked.Token); } catch (SocketException ex) { Error?.Invoke(ex.Message); }
            await Task.Delay(16, linked.Token);
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                lock (_gate)
                {
                    if (_lifetime.IsCancellationRequested) break;
                    for (var socket = 0; socket < _sockets.Count; socket++)
                    {
                        for (var count = 0; count < 32 && _sockets[socket].Client.Poll(0, SelectMode.SelectRead); count++)
                        {
                            IPEndPoint source = new(IPAddress.Any, 0);
                            try
                            {
                                var bytes = _sockets[socket].Receive(ref source);
                                if (socket == 0) ReceiveDiscovery(source, bytes);
                                else ReceiveDatagram(socket, source, bytes);
                            }
                            catch (Exception ex) when (ProtocolFailure(ex)) { Trace.WriteLine($"NWT ignored {source}: {ex.Message}"); }
                        }
                    }
                    foreach (var session in _sessions.Values.ToArray())
                    {
                        try
                        {
                            if (session.Peer.IsConnected && !session.Introduced)
                            {
                                session.Peer.Queue(Discovery(4).Encode(), _clock.ElapsedMilliseconds);
                                session.Introduced = true;
                                if (session.RemoteIntroduced) SendProfile(session);
                            }
                            if (session.Identity is not null && _clock.ElapsedMilliseconds - session.HeartbeatAt >= 15000)
                            { Queue(session, 0x3f8, Xml("X_HEARTBEAT")); session.HeartbeatAt = _clock.ElapsedMilliseconds; }
                            foreach (var bytes in session.Peer.Poll(_clock.ElapsedMilliseconds)) _sockets[session.Socket].Send(bytes, session.Endpoint);
                            if (_clock.ElapsedMilliseconds - session.LastSeen > 90000) session.Peer.Disconnect(_clock.ElapsedMilliseconds);
                        }
                        catch (Exception ex) when (ProtocolFailure(ex)) { session.Peer.Disconnect(_clock.ElapsedMilliseconds); }
                        if (session.Peer.State is NwtEnetPeerState.Closed or NwtEnetPeerState.Failed) Remove(session);
                    }
                    foreach (var item in _discoveries.Where(p => _clock.ElapsedMilliseconds - p.Value.Seen > 120000).ToArray()) _discoveries.Remove(item.Key);
                    foreach (var item in _sentMessages.Where(p => Environment.TickCount64 - p.Value.Created > 1800000).ToArray()) _sentMessages.TryRemove(item.Key, out _);
                }
                await Task.Delay(10, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ProtocolFailure(ex) || ex is ObjectDisposedException) { if (!_lifetime.IsCancellationRequested) Error?.Invoke("内网通监听中止：" + ex.Message); }
    }

    private void ReceiveDiscovery(IPEndPoint source, byte[] bytes)
    {
        var packet = NwtDiscoveryPacket.Parse(bytes);
        if (packet.Operation == 4 || packet.UserId.Equals(_user, StringComparison.OrdinalIgnoreCase) || source.Port > 65533) return;
        if (_discoveries.Count >= 256 && !_discoveries.ContainsKey(source.Address.ToString())) return;
        _discoveries[source.Address.ToString()] = (packet.UserId.ToLowerInvariant(), source.Port, _clock.ElapsedMilliseconds);
        if (packet.Operation == 1) _sockets[0].Send(Discovery(2).Encode(), source);
        var endpoint = new IPEndPoint(source.Address, source.Port + 1);
        if (_sessions.Values.Any(s => s.Socket == 1 && s.Endpoint.Equals(endpoint) && s.Peer.State is not (NwtEnetPeerState.Closed or NwtEnetPeerState.Failed))) return;
        var session = NewSession(1, endpoint, packet.UserId.ToLowerInvariant());
        session.Peer.BeginConnect(BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4)), _clock.ElapsedMilliseconds);
    }

    private Session NewSession(int socket, IPEndPoint endpoint, string? user)
    {
        if (_sessions.Count >= 128 || _nextPeer >= 4094) throw new InvalidDataException("NWT session limit reached; restart receiving to allocate new peer IDs.");
        // Do not reuse local IDs during this listener lifetime; delayed sessions cannot collide.
        var id = (ushort)_nextPeer++;
        var session = new Session(socket, endpoint, new(endpoint, id), user) { LastSeen = _clock.ElapsedMilliseconds };
        _sessions.Add((socket, id), session); return session;
    }

    private void ReceiveDatagram(int socket, IPEndPoint source, byte[] bytes)
    {
        var packet = NwtEnetPacket.Parse(bytes);
        Trace.WriteLine($"NWT UDP socket={socket} source={source} peer={packet.PeerId} commands={string.Join(',', packet.Commands.Select(c => c.Number + "/" + c.Channel))}");
        Session? session;
        if (packet.PeerId == 0xfff && packet.Commands.Count == 1 && packet.Commands[0].Number == 2)
        {
            var token = BinaryPrimitives.ReadUInt32BigEndian(packet.Commands[0].Body.Span[36..]);
            session = _sessions.Values.FirstOrDefault(s => s.Socket == socket && s.Endpoint.Equals(source) && s.ConnectId == token);
            if (session is null)
            {
                if (!_discoveries.TryGetValue(source.Address.ToString(), out var discovery)) return;
                session = NewSession(socket, source, discovery.User); session.ConnectId = token;
            }
        }
        else if (!_sessions.TryGetValue((socket, packet.PeerId), out session)) return;
        foreach (var payload in session.Peer.Receive(source, bytes, _clock.ElapsedMilliseconds))
        {
            try
            {
                if (payload.Length >= 8 && BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(4)) == 4)
                {
                    var identity = NwtDiscoveryPacket.Parse(payload);
                    if (session.User is not null && !session.User.Equals(identity.UserId, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("NWT identity changed within a session.");
                    session.User = identity.UserId.ToLowerInvariant(); session.RemoteIntroduced = true;
                    if (session.Introduced) SendProfile(session);
                    continue;
                }
                if (session.User is null) continue;
                var envelope = NwtEncryptedEnvelope.Parse(payload);
                Trace.WriteLine($"NWT envelope source={source} operation=0x{envelope.Operation:x} bytes={payload.Length}");
                var xml = NwtXmlPacket.Parse(envelope.Operation, envelope.Payload.ToArray());
                ReceiveXml(session, xml);
            }
            catch (Exception ex) when (ProtocolFailure(ex)) { Trace.WriteLine($"NWT payload ignored from {source}: {ex.Message}"); }
        }
        session.LastSeen = _clock.ElapsedMilliseconds;
        if (session.Identity is not null && session.Ready) { session.Identity = session.Identity with { LastSeenUtc = DateTimeOffset.UtcNow }; PeerSeen?.Invoke(session.Identity); }
    }

    private void ReceiveXml(Session session, NwtXmlPacket packet)
    {
        if (packet.Operation == 0x3e8)
        {
            var name = packet.GetText("INFO", "NAME");
            var port = packet.GetNetworkPort("NET", "FILE_TRAN_TCP_PORT");
            if (name.Length is < 1 or > 128 || name.Any(char.IsControl) || port < 1024) throw new InvalidDataException("Invalid NWT peer identity.");
            session.Identity = new("nwt-" + session.User, name, session.Endpoint.Address.ToString(), port, DateTimeOffset.UtcNow)
            { Protocol = LanProtocol.Nwt, SupportsUtf8 = true, ProtocolVersion = "NWT 3.4", User = session.User };
            if (!_routes.TryGetValue(session.Identity.Id, out var existing) || session.Socket == 1 || !existing.Peer.IsConnected) _routes[session.Identity.Id] = session;
            // Official peers initialize their business identity after the binary exchange.
            // Wait for that response rather than sending profile XML alongside operation 4.
            if (session.Introduced) SendProfile(session);
            if (session.ProfileSent && !session.ReadySent)
            { Queue(session, 0x3fa, Xml("X_READY", ("USER_ID", _user), ("PARAM", 0))); session.ReadySent = true; }
            return;
        }
        if (session.Identity is null) return;
        switch (packet.Operation)
        {
            case 0x3eb:
                var updatedName = packet.GetText("NAME");
                if (updatedName.Length is < 1 or > 128 || updatedName.Any(char.IsControl)) throw new InvalidDataException("Invalid NWT peer name.");
                session.Identity = session.Identity with { Name = updatedName };
                break;
            case 0x3fa:
                if (!packet.GetText("USER_ID").Equals(session.User, StringComparison.OrdinalIgnoreCase) || packet.GetUInt64("PARAM") != 0)
                    throw new InvalidDataException("NWT READY does not match this session's identity.");
                session.Ready = true; break;
            case 0x3ec:
                var number = packet.GetUInt64("MSG_ID"); var text = packet.ReadPlainText();
                if (Encoding.UTF8.GetByteCount(text) > 32768) throw new InvalidDataException("NWT short message exceeds 32KB.");
                var id = session.Tag + ":" + number.ToString(CultureInfo.InvariantCulture);
                if (_receivedMessages.TryGetValue(id, out var previous))
                {
                    if (previous.Saved) { Queue(session, 0x3ed, Xml("X_SEND_MSG_ACK", ("MSG_ID", number))); if (previous.Read && previous.WantsReceipt) Queue(session, 0x3ee, Xml("X_SEND_RECEIPT", ("MSG_ID", number))); }
                    break;
                }
                if (_receivedMessages.Count >= 2000) throw new InvalidDataException("NWT message receipt history is full; restart receiving.");
                var received = new ReceivedMessage(session, number, packet.GetUInt64("RECEIPT") != 0);
                if (_receivedMessages.TryAdd(id, received) && !RunHandler(async () =>
                {
                    try
                    {
                        if (OnMessage is null) throw new InvalidOperationException("Message receiver is unavailable.");
                        await OnMessage(session.Identity, id, text).WaitAsync(TimeSpan.FromSeconds(20), _lifetime.Token);
                        lock (_gate)
                        {
                            received.Saved = true; Queue(session, 0x3ed, Xml("X_SEND_MSG_ACK", ("MSG_ID", number)));
                            if (received.Read && received.WantsReceipt) Queue(session, 0x3ee, Xml("X_SEND_RECEIPT", ("MSG_ID", number)));
                        }
                    }
                    catch { _receivedMessages.TryRemove(id, out _); throw; }
                })) _receivedMessages.TryRemove(id, out _);
                break;
            case 0x3ed:
            case 0x3ee:
                if (_sentMessages.TryGetValue(packet.GetUInt64("MSG_ID"), out var sent) && ReferenceEquals(sent.Session, session))
                {
                    if (packet.Operation == 0x3ed) sent.Ack.TrySetResult(true);
                    // Preserve the wire receipt without claiming independently verified UI reading.
                    ReceiptReceived?.Invoke(session.Identity.Id, sent.Id, packet.Operation == 0x3ed ? "PeerAcknowledged" : "PeerReceipt");
                }
                break;
            case 0x3f1: ReceiveFileOffer(session, packet); break;
            case 0x3f2:
            case 0x3f3:
            case 0x3f4: ReceiveFileControl(session, packet); break;
        }
    }

    public async Task<string> SendMessageAsync(LanPeer peer, string id, string text, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 32768) throw new ArgumentException("Invalid NWT short message.");
        var number = NextNumber(); SentMessage sent;
        lock (_gate)
        {
            var session = Route(peer);
            if (_sentMessages.Count >= 2000) throw new InvalidOperationException("内网通消息回执缓存已满，请稍后重试。");
            sent = new(session, id); _sentMessages[number] = sent;
            var json = JsonSerializer.Serialize(new { app = "shiyeline", type = "0", dt = new[] { new { txt = new { t = "normal", v = text } } } });
            try { Queue(session, 0x3ec, Xml("X_SEND_MSG", ("MSG_ID", number), ("RECEIPT", 1), ("MSG", json), ("MSG_TIME", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("OFFLINE", 0), ("HIDE_RECORD", 0))); }
            catch { _sentMessages.TryRemove(number, out _); throw; }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await sent.Ack.Task.WaitAsync(TimeSpan.FromSeconds(10), linked.Token);
        return "PeerAcknowledged";
    }

    public Task SendReadReceiptAsync(LanPeer peer, string id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_receivedMessages.TryGetValue(id, out var message) || message.Session.Identity?.Id != peer.Id) return Task.CompletedTask;
            message.Read = true;
            if (message.Saved && message.WantsReceipt) Queue(message.Session, 0x3ee, Xml("X_SEND_RECEIPT", ("MSG_ID", message.Number)));
        }
        return Task.CompletedTask;
    }

    private XElement ProfileInfo(string root)
    {
        var info = new XElement(root, new XElement("NAME", Name), new XElement("GROUP", "TYPouch"));
        foreach (var name in new[] { "CORPORATION", "DEPARTMENT", "POST", "TEL", "MOBILE", "EMAIL", "SIGN" }) info.Add(new XElement(name, ""));
        foreach (var name in new[] { "SEX", "SYS_FACE", "STATUS", "ONLINE_POPUP", "HIDE_IP", "COLOR_NAME", "SORT_NAME", "DECORATE_NAME" }) info.Add(new XElement(name, "0"));
        info.Add(new XElement("ACTIVE_SEND", _activeReceiveRoot is null ? 0 : 1));
        info.Add(new XElement("USER_FACE", new XAttribute("id", 0), ""));
        return info;
    }

    private XElement Handshake()
    {
        var feature = new XElement("FEATURE", new XElement("MAJOR", "3"), new XElement("MINOR", "4"), new XElement("BUILD", "0"), new XElement("APP", "1"), new XElement("MSG", "2:1"), new XElement("FILE_TRAN", "1"));
        foreach (var name in new[] { "FOLDER_TRAN", "REMOTE_ASSISTANCE", "FILE_SHARE", "QGROUP", "QGROUP_MSG", "QGROUP_FILE", "QGROUP_FOLDER", "OFFLINE_MSG", "OFFLINE_FILE", "LAN_UPDATE", "HIDE_RECORD" }) feature.Add(new XElement(name, "0"));
        var info = ProfileInfo("INFO");
        info.AddFirst(new XElement("CORP_ID", ""), new XElement("CORP_TIME", "0"));
        var net = new XElement("NET", new XElement("FILE_TRAN_TCP_PORT", BinaryPrimitives.ReverseEndianness((ushort)FilePort)));
        foreach (var name in new[] { "FILE_TRAN_ENET_PORT", "FOLDER_TRAN_TCP_PORT", "FOLDER_TRAN_ENET_PORT", "FILE_TRAN_TCP_REVERSE_PORT", "FILE_TRAN_ENET_REVERSE_PORT", "FOLDER_TRAN_TCP_REVERSE_PORT", "FOLDER_TRAN_ENET_REVERSE_PORT", "LAN_UPDATE_HTTP_PORT" }) net.Add(new XElement(name, "0"));
        return new("X_HANDSHARK", new XAttribute("docver", 1), feature, info, net);
    }

    private void SendProfile(Session session)
    {
        if (session.ProfileSent) return;
        Queue(session, 0x3e8, Handshake()); session.ProfileSent = true;
    }

    private static XElement Xml(string root, params (string Name, object Value)[] fields) => new(root, new XAttribute("docver", 1), fields.Select(f => new XElement(f.Name, f.Value)));
    private ulong NextNumber() => (ulong)Interlocked.Increment(ref _number);
    private void Queue(Session session, uint operation, XElement xml)
    {
        EnsureRunning();
        if (!session.Peer.IsConnected) throw new IOException("内网通会话已断开，请刷新后重试。");
        var packet = NwtXmlPacket.FromElement(operation, xml);
        session.Peer.Queue(NwtEncryptedEnvelope.Encode(operation, packet.Encode()), _clock.ElapsedMilliseconds);
    }
    private Session Route(LanPeer peer)
    {
        EnsureRunning();
        if (peer.Protocol != LanProtocol.Nwt || !_routes.TryGetValue(peer.Id, out var session) || !session.Peer.IsConnected || !session.Ready || session.Identity?.Address != peer.Address)
            throw new IOException("内网通客户端尚未完成连接，请刷新后重试。");
        return session;
    }
    private void EnsureRunning() { if (!_started || _lifetime.IsCancellationRequested) throw new IOException("内网通兼容服务未运行。"); }
    private void Remove(Session session)
    {
        Trace.WriteLine($"NWT session removed {session.Endpoint} state={session.Peer.State} age={_clock.ElapsedMilliseconds - session.LastSeen}");
        _sessions.Remove((session.Socket, session.Peer.LocalPeerId));
        if (session.Identity is { } peer && _routes.TryGetValue(peer.Id, out var route) && ReferenceEquals(session, route)) _routes.Remove(peer.Id);
        foreach (var sent in _sentMessages.Values.Where(m => ReferenceEquals(m.Session, session))) sent.Ack.TrySetException(new IOException("内网通连接已断开，消息状态未知。"));
        foreach (var offer in _outgoingFiles.Values.Where(o => ReferenceEquals(o.Session, session))) offer.Result.TrySetException(new IOException("内网通连接已断开，文件接收结果未知。"));
        foreach (var incoming in _incomingFiles.Values.Where(o => ReferenceEquals(o.Session, session)))
            if (!incoming.Committing) { incoming.RemoteState = "Failed"; incoming.Cancellation.Cancel(); }
    }
    private bool RunHandler(Func<Task> action)
    {
        if (!_handlerSlots.Wait(0)) return false;
        var number = Interlocked.Increment(ref _nextHandler);
        var task = Task.Run(async () =>
        {
            try { await action(); }
            catch (Exception ex) { Trace.WriteLine($"NWT handler failed: {ex}"); if (!_lifetime.IsCancellationRequested) Error?.Invoke(ex.Message); }
        });
        _handlers[number] = task;
        _ = task.ContinueWith(_ => { _handlers.TryRemove(number, out var ignored); _handlerSlots.Release(); }, TaskScheduler.Default);
        return true;
    }
    private static bool ProtocolFailure(Exception ex) => ex is IOException or InvalidDataException or SocketException or OperationCanceledException or ArgumentException or InvalidOperationException or TimeoutException or NotSupportedException;

    public ValueTask DisposeAsync() { lock (_gate) return new(_dispose ??= DisposeCoreAsync()); }
    private async Task DisposeCoreAsync()
    {
        lock (_gate)
        {
            foreach (var session in _sessions.Values)
            {
                try { session.Peer.Disconnect(_clock.ElapsedMilliseconds); foreach (var bytes in session.Peer.Poll(_clock.ElapsedMilliseconds)) _sockets[session.Socket].Send(bytes, session.Endpoint); }
                catch (Exception ex) when (ProtocolFailure(ex)) { }
            }
            _lifetime.Cancel(); _fileListener?.Stop();
            foreach (var socket in _sockets) socket.Dispose();
            foreach (var sent in _sentMessages.Values) sent.Ack.TrySetCanceled();
        }
        if (_pump is not null) await _pump;
        if (_fileLoop is not null) await _fileLoop;
        await Task.WhenAll(_handlers.Values.ToArray());
        lock (_gate) { _sockets.Clear(); _sessions.Clear(); _routes.Clear(); _started = false; }
    }
}
