using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace TYSearch.Core.Lan;

public sealed class LanSubnet
{
    public const int MaximumHosts = 4096;
    private readonly uint _network;
    private readonly uint _mask;
    public int PrefixLength { get; }
    private LanSubnet(uint network, uint mask, int prefix) { _network = network; _mask = mask; PrefixLength = prefix; }
    public static LanSubnet Parse(string cidr)
    {
        var parts = cidr.Trim().Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse(parts[1], out var prefix) || prefix is < 20 or > 32) throw new FormatException("Use an IPv4 CIDR from /20 to /32 (at most 4096 addresses).");
        var value = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        var mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        var network = value & mask;
        if (network >> 24 is 0 or >= 224) throw new FormatException("Unicast IPv4 networks are required.");
        return new LanSubnet(network, mask, prefix);
    }
    public IEnumerable<IPAddress> Hosts()
    {
        var count = (ulong)uint.MaxValue - _mask + 1;
        var start = PrefixLength <= 30 ? 1UL : 0UL;
        var end = PrefixLength <= 30 ? count - 1 : count;
        for (var host = start; host < end; host++)
        {
            var bytes = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(bytes, _network + (uint)host); yield return new IPAddress(bytes);
        }
    }
}

public sealed class LanDiscovery : IAsyncDisposable
{
    private readonly LanNode _node;
    private readonly object _gate = new();
    private UdpClient? _socket;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _refresh;
    private Task? _receiveLoop;
    private Task? _heartbeatLoop;
    private readonly ConcurrentDictionary<string, LanPeer> _known = new();
    private readonly SemaphoreSlim _refreshGate = new(1);
    public event Action<LanPeer>? PeerSeen;
    public LanDiscovery(LanNode node) { _node = node; }
    public void Start()
    {
        lock (_gate)
        {
            if (_socket != null) return;
            if (_node.Port == 0) throw new InvalidOperationException("Start the LAN node before discovery.");
            var socket = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                socket.EnableBroadcast = true;
                socket.Client.Bind(new IPEndPoint(_node.ListenAddress, _node.Port));
                _socket = socket; _lifetime = new CancellationTokenSource();
                _receiveLoop = ReceiveLoopAsync(socket, _lifetime.Token);
                _heartbeatLoop = HeartbeatAsync(socket, _lifetime.Token);
            }
            catch { socket.Dispose(); throw; }
        }
    }
    public async Task RefreshAsync(IEnumerable<string> extraSubnets, CancellationToken ct = default)
    {
        // Validate the whole request before any datagram leaves the machine.
        var extra = extraSubnets.Select(LanSubnet.Parse).ToArray();
        var hosts = extra.SelectMany(s => s.Hosts()).Distinct().Take(LanSubnet.MaximumHosts + 1).ToArray();
        if (hosts.Length > LanSubnet.MaximumHosts) throw new ArgumentException("A refresh supports at most 4096 configured hosts.", nameof(extraSubnets));
        CancellationTokenSource refresh;
        UdpClient socket;
        lock (_gate)
        {
            if (_socket == null || _lifetime == null) throw new InvalidOperationException("Discovery is not running.");
            _refresh?.Cancel();
            refresh = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token); _refresh = refresh; socket = _socket;
        }
        var acquired = false;
        try
        {
            await _refreshGate.WaitAsync(refresh.Token); acquired = true;
            var frame = Packet("discover");
            var packet = JsonSerializer.SerializeToUtf8Bytes(frame);
            foreach (var endpoint in LocalBroadcasts()) await socket.SendAsync(packet, endpoint, refresh.Token);
            foreach (var host in hosts)
            {
                await socket.SendAsync(packet, new IPEndPoint(host, _node.Port), refresh.Token);
                await Task.Delay(16, refresh.Token);
            }
        }
        finally
        {
            if (acquired) _refreshGate.Release();
            lock (_gate) { if (ReferenceEquals(_refresh, refresh)) _refresh = null; }
            refresh.Dispose();
        }
    }
    private IEnumerable<IPEndPoint> LocalBroadcasts()
    {
        if (IPAddress.IsLoopback(_node.ListenAddress)) yield break;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            IPInterfaceProperties properties;
            try { properties = nic.GetIPProperties(); } catch (NetworkInformationException) { continue; }
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null) continue;
                var address = unicast.Address.GetAddressBytes(); var mask = unicast.IPv4Mask.GetAddressBytes(); var broadcast = new byte[4];
                for (var n = 0; n < 4; n++) broadcast[n] = (byte)(address[n] | ~mask[n]);
                yield return new IPEndPoint(new IPAddress(broadcast), _node.Port);
            }
        }
    }
    private LanFrame Packet(string type) => new() { Type = type, SenderId = _node.Id, Name = _node.Name.Length > 128 ? _node.Name[..128] : _node.Name, Port = _node.Port };
    private async Task ReceiveLoopAsync(UdpClient socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try { packet = await socket.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
            try
            {
                if (packet.Buffer.Length > 4096) continue;
                var frame = JsonSerializer.Deserialize<LanFrame>(packet.Buffer);
                if (frame == null || frame.Version != 1 || frame.Type is not ("discover" or "discover-reply") || frame.Port is < 1 or > 65535 || (frame.Name == null || frame.Name.Length > 128)) continue;
                LanWire.ValidateId(frame.SenderId); if (frame.SenderId == _node.Id) continue;
                var peer = new LanPeer(frame.SenderId, frame.Name, packet.RemoteEndPoint.Address.ToString(), frame.Port, DateTimeOffset.UtcNow);
                if (!_known.ContainsKey(peer.Id) && _known.Count >= 256) continue;
                _known[peer.Id] = peer;
                _node.NotifyPeer(peer);
                if (PeerSeen != null) foreach (Action<LanPeer> handler in PeerSeen.GetInvocationList()) { try { handler(peer); } catch { } }
                if (frame.Type == "discover") await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(Packet("discover-reply")), packet.RemoteEndPoint, ct);
            }
            catch (JsonException) { }
            catch (InvalidDataException) { }
            catch (SocketException) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }
    private async Task HeartbeatAsync(UdpClient socket, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var packet = JsonSerializer.SerializeToUtf8Bytes(Packet("discover"));
                foreach (var stale in _known.Where(p => DateTimeOffset.UtcNow - p.Value.LastSeenUtc > TimeSpan.FromMinutes(2)).Select(p => p.Key)) _known.TryRemove(stale, out var ignored);
                var endpoints = LocalBroadcasts().Concat(_known.Values.Select(p => new IPEndPoint(IPAddress.Parse(p.Address), p.Port))).Distinct();
                foreach (var endpoint in endpoints)
                {
                    try { await socket.SendAsync(packet, endpoint, ct); } catch (SocketException) { }
                    await Task.Delay(16, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
    }
    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate) { _lifetime?.Cancel(); _refresh?.Cancel(); _socket?.Dispose(); loop = _receiveLoop; }
        if (loop != null) await loop;
        if (_heartbeatLoop != null) await _heartbeatLoop;
        await _refreshGate.WaitAsync(); _refreshGate.Release();
        lock (_gate) { _socket = null; _receiveLoop = null; _lifetime?.Dispose(); _lifetime = null; }
    }
}



