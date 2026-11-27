using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

public sealed record FlyingMouseFrame(long Sequence, string Kind, JsonElement Body);
internal sealed record FlyingMouseHello(int Version, string Fingerprint, string Name, string Role, string Commitment,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement DiagnosticProtocol = default)
{
    internal int ReadDiagnosticProtocol() => DiagnosticProtocol.ValueKind == JsonValueKind.Number &&
        DiagnosticProtocol.TryGetInt32(out int version) && version > 0 ? version : 0;
}

// TLS proves possession, while the comparison ceremony establishes first-use trust.
public sealed class FlyingMouseChannel : IDisposable
{
    internal const int ProtocolVersion = 6;
    private readonly TcpClient _socket;
    private readonly SslStream _tls;
    private readonly SemaphoreSlim _writer = new(1);
    private long _sent, _received;
    private readonly CancellationTokenSource _closed = new();
    public string PeerFingerprint { get; private set; } = "";
    public string PeerName { get; private set; } = "";
    public string PeerRole { get; private set; } = "";
    internal int PeerDiagnosticProtocol { get; private set; }
    public string ComparisonCode { get; private set; } = "";
    public string PeerCertificate { get; private set; } = "";
    public CancellationToken Closed => _closed.Token;
    internal System.Net.IPAddress PeerAddress => ((System.Net.IPEndPoint)_socket.Client.RemoteEndPoint!).Address;
    internal Stream BulkStream => _tls;
    internal static Task<FlyingMouseChannel> OpenDataAsync(TcpClient socket, FlyingMouseIdentity identity, bool host, bool server, CancellationToken token) =>
        OpenAsync(socket, identity, host ? "HostData" : "MemberData", server, token, true);
    private FlyingMouseChannel(TcpClient socket)
    {
        _socket = socket; socket.NoDelay = true;
        _tls = new(socket.GetStream(), false, (_, cert, _, _) =>
        {
            if (cert is null || cert.GetRawCertData().Length > 8192) return false;
            using var candidate = new X509Certificate2(cert);
            using var key = candidate.GetECDsaPublicKey();
            return key?.KeySize == 256 && candidate.NotBefore.ToUniversalTime() <= DateTime.UtcNow && candidate.NotAfter.ToUniversalTime() > DateTime.UtcNow;
        });
    }
    public static Task<FlyingMouseChannel> ConnectAsync(TcpClient socket, FlyingMouseIdentity identity, string role, CancellationToken token) => OpenAsync(socket, identity, role, false, token);
    public static Task<FlyingMouseChannel> AcceptAsync(TcpClient socket, FlyingMouseIdentity identity, string role, CancellationToken token) => OpenAsync(socket, identity, role, true, token);
    private static async Task<FlyingMouseChannel> OpenAsync(TcpClient socket, FlyingMouseIdentity identity, string role, bool server, CancellationToken token, bool bulk = false)
    {
        var channel = new FlyingMouseChannel(socket);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            if (bulk ? role is not ("HostData" or "MemberData") : role != (server ? "Member" : "Host")) throw new AuthenticationException("不兼容的飞鼠角色。");
            if (server) await channel._tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                ServerCertificate = identity.Certificate, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false, AllowTlsResume = false }, timeout.Token);
            else await channel._tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost = "TYPouch-FlyingMouse", ClientCertificates = new() { identity.Certificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, AllowRenegotiation = false, AllowTlsResume = false }, timeout.Token);
            if (!channel._tls.IsMutuallyAuthenticated || channel._tls.RemoteCertificate is null) throw new AuthenticationException("飞鼠需要双方设备证书。");
            using var peerCertificate = new X509Certificate2(channel._tls.RemoteCertificate);
            channel.PeerFingerprint = FlyingMouseIdentity.FingerprintOf(peerCertificate);
            if (channel.PeerFingerprint == identity.Fingerprint) throw new AuthenticationException("不能与本机身份配对。");
            channel.PeerCertificate = Convert.ToBase64String(peerCertificate.RawData);
            var nonce = RandomNumberGenerator.GetBytes(32);
            await channel.SendAsync("hello", new FlyingMouseHello(ProtocolVersion, identity.Fingerprint, Environment.MachineName[..Math.Min(80, Environment.MachineName.Length)], role, PairingProof.Commit(nonce),
                bulk ? default : JsonSerializer.SerializeToElement(FlyingMouseOnlineDiagnostics.Protocol)), timeout.Token);
            var helloFrame = await channel.ReceiveAsync(timeout.Token);
            var hello = helloFrame.Body.Deserialize<FlyingMouseHello>();
            string expectedRole = bulk ? (role == "HostData" ? "MemberData" : "HostData") : (server ? "Host" : "Member");
            if (helloFrame.Kind != "hello" || hello is null || hello.Version != ProtocolVersion || hello.Fingerprint != channel.PeerFingerprint ||
                hello.Role != expectedRole || hello.Name is not { Length: > 0 and <= 80 }) throw new AuthenticationException("设备身份或协议不匹配，请两端更新至同一测试版本。");
            channel.PeerName = new string(hello.Name.Where(c => !char.IsControl(c)).ToArray()); channel.PeerRole = hello.Role;
            channel.PeerDiagnosticProtocol = hello.ReadDiagnosticProtocol();
            await channel.SendAsync("reveal", new { Nonce = Convert.ToBase64String(nonce) }, timeout.Token);
            var reveal = await channel.ReceiveAsync(timeout.Token);
            var remoteNonce = Convert.FromBase64String(reveal.Body.GetProperty("Nonce").GetString() ?? "");
            if (reveal.Kind != "reveal" || !PairingProof.VerifyCommitment(hello.Commitment, remoteNonce)) throw new AuthenticationException("配对随机承诺不匹配。");
            channel.ComparisonCode = server ? PairingProof.Code(channel.PeerFingerprint, identity.Fingerprint, remoteNonce, nonce) :
                PairingProof.Code(identity.Fingerprint, channel.PeerFingerprint, nonce, remoteNonce);
            return channel;
        }
        catch { channel.Dispose(); throw; }
    }
    public Task SendAsync<T>(string kind, T body, CancellationToken token) => SendCoreAsync(kind, () => (true, body), token);
    internal Task SendAdministratorPulseAsync(Func<AdministratorInputProof?> create, CancellationToken token) => SendCoreAsync("admin-input-pulse", () =>
    { var body = create(); return (body is not null, body); }, token);
    internal Task SendInputAsync(Func<ControlInput?> create, CancellationToken token) => SendCoreAsync("input", () =>
    { var body = create(); return (body is not null, body); }, token);
    private async Task SendCoreAsync<T>(string kind, Func<(bool Send, T Body)> create, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _closed.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(3));
        await _writer.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var (send, body) = create();
            if (!send) return;
            var frame = JsonSerializer.SerializeToUtf8Bytes(new FlyingMouseFrame(++_sent, kind, JsonSerializer.SerializeToElement(body)));
            if (frame.Length > 65536) throw new InvalidDataException("飞鼠消息过大。");
            byte[] packet = ArrayPool<byte>.Shared.Rent(frame.Length + 4);
            try
            {
                BinaryPrimitives.WriteInt32BigEndian(packet, frame.Length); frame.CopyTo(packet, 4);
                // One TLS write preserves the frame boundary without a separate tiny header write.
                await _tls.WriteAsync(packet.AsMemory(0, frame.Length + 4), linked.Token).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(packet, clearArray: true); }
        }
        catch { Dispose(); throw; }
        finally { _writer.Release(); }
    }
    public async Task<FlyingMouseFrame> ReceiveAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _closed.Token);
        var header = new byte[4]; await _tls.ReadExactlyAsync(header, linked.Token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is < 2 or > 65536) throw new InvalidDataException("飞鼠消息长度无效。");
        var bytes = new byte[length]; await _tls.ReadExactlyAsync(bytes, linked.Token).ConfigureAwait(false);
        var frame = JsonSerializer.Deserialize<FlyingMouseFrame>(bytes, ReceiveJson);
        if (frame is null || frame.Sequence != ++_received || frame.Kind is not { Length: > 0 and < 40 }) throw new InvalidDataException("飞鼠消息乱序或类型无效。");
        return frame;
    }
    private static readonly JsonSerializerOptions ReceiveJson = new() { MaxDepth = 16 };
    public void Dispose()
    {
        if (_closed.IsCancellationRequested) return;
        _closed.Cancel(); _tls.Dispose(); _socket.Dispose();
    }
}
