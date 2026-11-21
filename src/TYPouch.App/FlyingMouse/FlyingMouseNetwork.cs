using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace TYPouch.App.FlyingMouse;

public sealed record FlyingMouseAdapter(string Id, string Name, IPAddress Address, IPAddress Mask, int Index)
{
    public bool HasInternet { get; init; }
    public bool HasGateway { get; init; }
    public IPAddress Broadcast => new(Address.GetAddressBytes().Zip(Mask.GetAddressBytes(), (a, m) => (byte)(a | ~m)).ToArray());
    public bool Contains(IPAddress remote)
    {
        if (remote.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(remote) || remote.Equals(Broadcast)) return false;
        byte[] a = Address.GetAddressBytes(), r = remote.GetAddressBytes(), m = Mask.GetAddressBytes();
        return r[0] is > 0 and < 224 && !remote.Equals(IPAddress.Any) && Enumerable.Range(0, 4).All(i => (a[i] & m[i]) == (r[i] & m[i]));
    }
    public override string ToString() => $"{Name} · {Address}";
    public static FlyingMouseAdapter[] Enumerate() => Enumerate(true);
    internal static FlyingMouseAdapter[] Enumerate(bool connectivity)
    {
        var list = new List<FlyingMouseAdapter>();
        var internet = connectivity ? InternetAdapters() : [];
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211) ||
                nic.GetPhysicalAddress().GetAddressBytes().Length != 6 || Regex.IsMatch(nic.Description + " " + nic.Name,
                    "virtual|vpn|hyper-v|vmware|tap-|tun[0-9 ]|wireguard|tailscale|zerotier|docker|loopback", RegexOptions.IgnoreCase)) continue;
            var properties = nic.GetIPProperties();
            foreach (var address in properties.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address)))
            {
                if (address.PrefixLength is < 8 or > 30 || address.Address.GetAddressBytes()[0] == 169) continue;
                list.Add(new(nic.Id, nic.Name, address.Address, address.IPv4Mask, properties.GetIPv4Properties().Index)
                {
                    HasInternet = Guid.TryParse(nic.Id, out var id) && internet.Contains(id),
                    HasGateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                });
            }
            }
            catch (NetworkInformationException) { /* An adapter may disappear during enumeration. */ }
        }
        return list.ToArray();
    }

    private static HashSet<Guid> InternetAdapters()
    {
        var result = new HashSet<Guid>();
        object? manager = null, connections = null;
        try
        {
            // Read Windows' per-interface IPv4 connectivity; never upload probes to a third party.
            manager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), true)!);
            ((INetworkListManager)manager!).GetNetworkConnections(out var enumeration);
            connections = enumeration;
            while (enumeration.Next(1, out var connection, out var fetched) == 0 && fetched == 1 && connection is not null)
            {
                try
                {
                    connection.GetConnectivity(out int connectivity);
                    if ((connectivity & 0x40) != 0)
                    { connection.GetAdapterId(out var adapterId); result.Add(adapterId); }
                }
                finally { if (Marshal.IsComObject(connection)) Marshal.ReleaseComObject(connection); }
            }
        }
        catch (Exception e) when (e is COMException or InvalidCastException or TypeLoadException or NotSupportedException) { }
        finally
        {
            if (connections is not null && Marshal.IsComObject(connections)) Marshal.ReleaseComObject(connections);
            if (manager is not null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager);
        }
        return result;
    }

    // Method order follows the Windows SDK netlistmgr.h dual-interface vtables.
    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        void GetNetworks(int flags, [MarshalAs(UnmanagedType.Interface)] out object networks);
        void GetNetwork(Guid id, [MarshalAs(UnmanagedType.Interface)] out object network);
        void GetNetworkConnections(out IEnumNetworkConnections connections);
    }
    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections
    {
        void GetEnumerator([MarshalAs(UnmanagedType.Interface)] out object enumerator);
        [PreserveSig] int Next(uint count, out INetworkConnection? connection, out uint fetched);
    }
    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection
    {
        void GetNetwork([MarshalAs(UnmanagedType.Interface)] out object network);
        void GetIsConnectedToInternet([MarshalAs(UnmanagedType.VariantBool)] out bool connected);
        void GetIsConnected([MarshalAs(UnmanagedType.VariantBool)] out bool connected);
        void GetConnectivity(out int connectivity);
        void GetConnectionId(out Guid id);
        void GetAdapterId(out Guid id);
    }
}
public sealed record FlyingMouseCandidate(string Fingerprint, string Name, string Role, IPAddress Address, long Seen)
{
    public override string ToString() => $"{Name} · {Address} · {(Role == "Host" ? "主机" : "从机")}";
}
internal sealed record DiscoveryPacket(string Protocol, int Version, string Fingerprint, string Name, string Role);

// Discovery and TCP share one selected physical IPv4 interface for each transport generation.
internal sealed class FlyingMouseNetwork : IDisposable
{
    internal const int DiscoveryPort = 49271, ControlPort = 49272;
    private readonly FlyingMouseAdapter _adapter;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop;
    private readonly DiscoveryPacket _packet;
    public event Action<FlyingMouseCandidate>? Discovered;
    public event Action<string>? Fault;
    public FlyingMouseNetwork(FlyingMouseAdapter adapter, string fingerprint, bool host, CancellationToken lifetime)
    {
        _adapter = adapter; _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _packet = new("TYPouch.FlyingMouse", 1, fingerprint, Environment.MachineName, host ? "Host" : "Member");
        _udp = new UdpClient(new IPEndPoint(adapter.Address, DiscoveryPort)) { EnableBroadcast = true };
    }
    internal void Start()
    {
        // Register failure handlers before a synchronous socket failure can occur.
        _ = Task.Run(ReceiveAsync); _ = Task.Run(AnnounceAsync);
    }
    private async Task AnnounceAsync()
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(_packet);
            while (!_stop.IsCancellationRequested)
            {
                if (!FlyingMouseAdapter.Enumerate(false).Any(a => a.Id == _adapter.Id && a.Address.Equals(_adapter.Address)))
                    throw new IOException("所选网卡已断开或地址改变，等待自动重连。");
                await _udp.SendAsync(bytes, new IPEndPoint(_adapter.Broadcast, DiscoveryPort), _stop.Token);
                await Task.Delay(2000, _stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException or IOException)
        { if (!_stop.IsCancellationRequested) Fault?.Invoke(e.Message); }
    }
    private async Task ReceiveAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var received = await _udp.ReceiveAsync(_stop.Token);
                if (!_adapter.Contains(received.RemoteEndPoint.Address) || received.Buffer.Length > 1024) continue;
                try
                {
                    var p = JsonSerializer.Deserialize<DiscoveryPacket>(received.Buffer, new JsonSerializerOptions { MaxDepth = 4 });
                    if (p is null || p.Protocol != _packet.Protocol || p.Version != 1 || p.Fingerprint == _packet.Fingerprint ||
                        p.Fingerprint is not { Length: 64 } || !p.Fingerprint.All(Uri.IsHexDigit) || p.Name is not { Length: > 0 and <= 80 } ||
                        p.Role is not ("Host" or "Member")) continue;
                    Discovered?.Invoke(new(p.Fingerprint, new string(p.Name.Where(c => !char.IsControl(c)).ToArray()), p.Role, received.RemoteEndPoint.Address, Environment.TickCount64));
                }
                catch (JsonException) { }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        { if (!_stop.IsCancellationRequested) Fault?.Invoke(e.Message); }
    }
    public void Dispose() { _stop.Cancel(); _udp.Dispose(); }
}
