using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TYSearch.Core.Lan.ThirdParty;

// Owns only IPMSG sockets; native TYsearch reception has a separate lifetime.
public sealed partial class IpmsgAdapter : IAsyncDisposable
{
    private readonly IPAddress _address;
    private readonly string _user;
    private readonly string _host;
    private readonly ConcurrentDictionary<string, LanPeer> _known = new();
    private readonly ConcurrentDictionary<(string Peer, long Number), (string Id, TaskCompletionSource<bool> Ack)> _sent = new();
    private readonly ConcurrentDictionary<(string Peer, long Number), bool> _received = new();
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private readonly SemaphoreSlim _slots = new(8);
    private readonly SemaphoreSlim _incomingFileSlots = new(8);
    private readonly SemaphoreSlim[] _messageGates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly SemaphoreSlim _refreshGate = new(1);
    private readonly CancellationTokenSource _lifetime = new();
    private UdpClient? _udp;
    private Task? _receiveLoop;
    private Task? _heartbeat;
    private long _sequence = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private long _handlerSequence;
    public string Name { get; set; }
    public int Port { get; private set; }
    public Func<LanPeer, string, string, Task>? OnMessage { get; set; }
    public event Action<LanPeer>? PeerSeen;
    public event Action<string, string, string>? ReceiptReceived;
    public event Action<string>? Error;

    public IpmsgAdapter(string user, string host, string name, int port = 2425, IPAddress? address = null)
    {
        _user = user; _host = host; Name = name; Port = port; _address = address ?? IPAddress.Any;
        _ = Packet(1, "", "").Encode();
    }

    public void Start()
    {
        if (_udp is not null) return;
        var socket = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.EnableBroadcast = true;
            socket.Client.Bind(new IPEndPoint(_address, Port));
            Port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
            StartFileListener();
            _udp = socket;
            _receiveLoop = ReceiveAsync(socket, _lifetime.Token);
            _heartbeat = HeartbeatAsync(_lifetime.Token);
        }
        catch { socket.Dispose(); _fileListener?.Stop(); throw; }
    }

    private async Task HeartbeatAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                foreach (var peer in _known.Values.ToArray())
                {
                    try { await DiscoverAsync(Endpoint(peer), token); }
                    catch (Exception ex) when (ex is SocketException or IOException) { if (!token.IsCancellationRequested) Error?.Invoke(ex.Message); }
                }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private IpmsgPacket Packet(uint command, string body, string extra = "", long? number = null)
        => new("1", number ?? Interlocked.Increment(ref _sequence), _user, _host, command, body, extra);

    private async Task SendAsync(IpmsgPacket packet, IPEndPoint endpoint, CancellationToken token)
    {
        var socket = _udp ?? throw new InvalidOperationException("IPMSG is not running.");
        await socket.SendAsync(packet.Encode(), endpoint, token);
    }

    public async Task DiscoverAsync(IPEndPoint endpoint, CancellationToken token = default)
        => await SendAsync(Packet(IpmsgPacket.Entry | IpmsgPacket.FileAttach | IpmsgPacket.Utf8Capable, Name, "TYsearch"), endpoint, token);

    public async Task RefreshAsync(IEnumerable<string> extraSubnets, CancellationToken token = default)
    {
        var hosts = extraSubnets.Select(LanSubnet.Parse).SelectMany(s => s.Hosts()).Distinct().Take(4097).ToArray();
        if (hosts.Length > 4096) throw new ArgumentException("Too many IPMSG discovery hosts.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _refreshGate.WaitAsync(linked.Token);
        try
        {
            var endpoints = Broadcasts().Concat(hosts.Select(h => new IPEndPoint(h, Port)))
                .Concat(_known.Values.Select(Endpoint)).Distinct().ToArray();
            foreach (var endpoint in endpoints)
            {
                try { await DiscoverAsync(endpoint, linked.Token); } catch (SocketException ex) { Error?.Invoke(ex.Message); }
                await Task.Delay(16, linked.Token);
            }
        }
        finally { _refreshGate.Release(); }
    }

    private IEnumerable<IPEndPoint> Broadcasts()
    {
        if (IPAddress.IsLoopback(_address)) yield break;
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
                yield return new(new IPAddress(address), Port);
            }
        }
    }

    public async Task<string> SendMessageAsync(LanPeer peer, string id, string text, CancellationToken token = default)
    {
        // Retain recent read mappings without permanently exhausting the client.
        if (_sent.Count >= 2000)
            foreach (var old in _sent.OrderBy(item => item.Key.Number).Take(_sent.Count - 1999)) _sent.TryRemove(old.Key, out _);
        var packet = Packet(IpmsgPacket.SendMessage | IpmsgPacket.SendCheck | IpmsgPacket.Secret | IpmsgPacket.ReadCheck |
            (peer.SupportsUtf8 ? IpmsgPacket.Utf8 : 0), text);
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = (peer.Id, packet.Number);
        _sent[key] = (id, ack);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        try
        {
            // Repeat the same packet number so compatible receivers can deduplicate retries.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await SendAsync(packet, Endpoint(peer), linked.Token);
                var delay = Task.Delay(TimeSpan.FromSeconds(1), linked.Token);
                if (await Task.WhenAny(ack.Task, delay) == ack.Task) { await ack.Task; return "PeerAcknowledged"; }
                await delay;
            }
            throw new TimeoutException("第三方客户端未确认消息，送达状态未知。");
        }
        catch { _sent.TryRemove(key, out _); throw; }
    }

    public Task SendReadReceiptAsync(LanPeer peer, string id, CancellationToken token = default)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return Task.CompletedTask;
        return SendAsync(Packet(IpmsgPacket.ReadMessage | IpmsgPacket.ReadCheck, number.ToString(CultureInfo.InvariantCulture)), Endpoint(peer), token);
    }

    private static IPEndPoint Endpoint(LanPeer peer)
    {
        if (peer.Protocol != LanProtocol.Ipmsg || !IPAddress.TryParse(peer.Address, out var address) || address.AddressFamily != AddressFamily.InterNetwork || peer.Port is < 1 or > 65535)
            throw new InvalidDataException("Invalid IPMSG endpoint.");
        return new(address, peer.Port);
    }

    private LanPeer Peer(IpmsgPacket packet, IPEndPoint endpoint)
    {
        var identity = Encoding.UTF8.GetBytes($"ipmsg\n{endpoint.Address}\n{endpoint.Port}\n{packet.User}\n{packet.Host}");
        var id = Convert.ToHexString(SHA256.HashData(identity));
        var known = _known.GetValueOrDefault(id);
        var name = packet.Mode is IpmsgPacket.Entry or IpmsgPacket.AnswerEntry or IpmsgPacket.Absence
            ? packet.Body.Split('\u0007')[0] : known?.Name ?? packet.User;
        if (string.IsNullOrWhiteSpace(name)) name = packet.User;
        return new(id, name[..Math.Min(name.Length, 128)], endpoint.Address.ToString(), endpoint.Port, DateTimeOffset.UtcNow)
        {
            Protocol = LanProtocol.Ipmsg, User = packet.User, Host = packet.Host, ProtocolVersion = packet.Version,
            SupportsUtf8 = known?.SupportsUtf8 == true || (packet.Command & (IpmsgPacket.Utf8 | IpmsgPacket.Utf8Capable)) != 0
        };
    }

    private async Task ReceiveAsync(UdpClient socket, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var datagram = await socket.ReceiveAsync(token);
                IpmsgPacket packet;
                try { packet = IpmsgPacket.Parse(datagram.Buffer); } catch (InvalidDataException) { continue; }
                if (packet.User == _user && packet.Host == _host) continue;
                var peer = Peer(packet, datagram.RemoteEndPoint);
                if (!_known.ContainsKey(peer.Id) && _known.Count >= 256) continue;
                if (packet.Mode == IpmsgPacket.Exit) peer = peer with { LastSeenUtc = DateTimeOffset.MinValue };
                _known[peer.Id] = peer;
                PeerSeen?.Invoke(peer);
                if (packet.Mode is IpmsgPacket.ReceiveMessage or IpmsgPacket.ReadMessage)
                {
                    if (long.TryParse(packet.Body, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && _sent.TryGetValue((peer.Id, number), out var sent))
                    {
                        if (packet.Mode == IpmsgPacket.ReceiveMessage) { sent.Ack.TrySetResult(true); ReceiptReceived?.Invoke(peer.Id, sent.Id, "PeerAcknowledged"); }
                        else { sent.Ack.TrySetResult(true); ReceiptReceived?.Invoke(peer.Id, sent.Id, "Read"); _sent.TryRemove((peer.Id, number), out _); }
                    }
                    if (packet.Mode == IpmsgPacket.ReadMessage && (packet.Command & IpmsgPacket.ReadCheck) != 0)
                        await SendAsync(Packet(IpmsgPacket.AnswerRead, packet.Number.ToString(CultureInfo.InvariantCulture)), datagram.RemoteEndPoint, token);
                    continue;
                }
                if (packet.Mode == IpmsgPacket.ReleaseFiles)
                {
                    if (long.TryParse(packet.Body, out var number) && _offers.TryGetValue(number, out var offer) && offer.Peer.Id == peer.Id)
                        offer.Result.TrySetException(new TransferRejectedException());
                    continue;
                }
                if (packet.Mode == IpmsgPacket.Entry)
                    await SendAsync(Packet(IpmsgPacket.AnswerEntry | IpmsgPacket.FileAttach | IpmsgPacket.Utf8Capable, Name, "TYsearch"), datagram.RemoteEndPoint, token);
                if (packet.Mode != IpmsgPacket.SendMessage || (packet.Command & IpmsgPacket.Encrypted) != 0) continue;
                if ((packet.Command & IpmsgPacket.FileAttach) != 0)
                {
                    var offerKey = (peer.Id, packet.Number);
                    if (!_received.TryAdd(offerKey, true))
                    {
                        if ((packet.Command & IpmsgPacket.SendCheck) != 0)
                            await SendAsync(Packet(IpmsgPacket.ReceiveMessage, packet.Number.ToString(CultureInfo.InvariantCulture)), datagram.RemoteEndPoint, token);
                        continue;
                    }
                    if (!_incomingFileSlots.Wait(0)) { _received.TryRemove(offerKey, out _); continue; }
                    var fileKey = Interlocked.Increment(ref _handlerSequence);
                    var fileTask = HandleFileOfferAsync(peer, packet, datagram.RemoteEndPoint, token);
                    _handlers[fileKey] = fileTask;
                    _ = fileTask.ContinueWith(_ => { _handlers.TryRemove(fileKey, out var ignored); _incomingFileSlots.Release(); }, TaskScheduler.Default);
                    continue;
                }
                if (!_slots.Wait(0)) continue;
                var key = Interlocked.Increment(ref _handlerSequence);
                var task = HandleMessageAsync(peer, packet, datagram.RemoteEndPoint, token);
                _handlers[key] = task;
                _ = task.ContinueWith(_ => { _handlers.TryRemove(key, out var ignored); _slots.Release(); }, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (SocketException ex) { if (!token.IsCancellationRequested) Error?.Invoke(ex.Message); }
    }

    private async Task HandleMessageAsync(LanPeer peer, IpmsgPacket packet, IPEndPoint endpoint, CancellationToken token)
    {
        var key = (peer.Id, packet.Number);
        var gate = _messageGates[(uint)key.GetHashCode() % (uint)_messageGates.Length];
        var acquired = false;
        try
        {
            await gate.WaitAsync(token); acquired = true;
            if (!_received.ContainsKey(key))
            {
                if (OnMessage is null) return;
                await OnMessage(peer, packet.Number.ToString(CultureInfo.InvariantCulture), packet.Body).WaitAsync(TimeSpan.FromSeconds(20), token);
                TrimReceived();
                _received.TryAdd(key, true);
            }
            if ((packet.Command & IpmsgPacket.SendCheck) != 0)
                await SendAsync(Packet(IpmsgPacket.ReceiveMessage, packet.Number.ToString(CultureInfo.InvariantCulture)), endpoint, token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException)
        { if (!token.IsCancellationRequested) Error?.Invoke(ex.Message); }
        finally { if (acquired) gate.Release(); }
    }

    private async Task HandleFileOfferAsync(LanPeer peer, IpmsgPacket packet, IPEndPoint endpoint, CancellationToken token)
    {
        try { TrimReceived(); await ReceiveFilesAsync(peer, packet, endpoint, token); }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException)
        { if (!token.IsCancellationRequested) Error?.Invoke(ex.Message); }
    }

    private void TrimReceived()
    {
        if (_received.Count < 2000) return;
        foreach (var key in _received.Keys.OrderBy(key => key.Number).Take(_received.Count - 1900))
            if (!_fileCancellation.ContainsKey((key.Peer, key.Number.ToString(CultureInfo.InvariantCulture)))) _received.TryRemove(key, out _);
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel(); _udp?.Dispose();
        _fileListener?.Stop();
        if (_receiveLoop is not null) await _receiveLoop;
        if (_heartbeat is not null) await _heartbeat;
        if (_fileLoop is not null) await _fileLoop;
        await Task.WhenAll(_handlers.Values);
        foreach (var item in _sent.Values) item.Ack.TrySetCanceled();
        _udp = null;
    }
}
