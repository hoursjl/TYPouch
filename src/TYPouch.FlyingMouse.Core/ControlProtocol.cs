using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TYPouch.FlyingMouse;

public sealed record LayoutDevice(string Fingerprint, string Name);
public sealed record LayoutGroup(LayoutDevice[] Devices);
public sealed record SignedLayout(Guid GroupId, long Version, string Host, LayoutDevice[] Devices, string Signature,
    LayoutGroup[]? Groups = null, int ActiveGroup = 0)
{
    public string Digest => Convert.ToHexString(SHA256.HashData(Payload()));
    public static SignedLayout Create(Guid group, long version, string host, LayoutDevice[] devices, ECDsa signer,
        LayoutGroup[]? groups = null, int activeGroup = 0)
    {
        var layout = new SignedLayout(group, version, host, devices.ToArray(), "", groups, activeGroup);
        if (!layout.IsValid()) throw new ArgumentException("布局必须包含主电脑、唯一设备及有效版本，最多八台。");
        return layout with { Signature = Convert.ToBase64String(signer.SignData(layout.Payload(), HashAlgorithmName.SHA256)) };
    }
    public bool Verify(ECDsa signer)
    {
        try { return IsValid() && signer.VerifyData(Payload(), Convert.FromBase64String(Signature), HashAlgorithmName.SHA256); }
        catch (Exception e) when (e is ArgumentException or FormatException or CryptographicException) { return false; }
    }
    public string? Neighbor(string current, GestureDirection direction)
    {
        int index = Array.FindIndex(Devices, d => d.Fingerprint == current);
        if (index < 0 || direction == GestureDirection.None) return null;
        index += direction == GestureDirection.Left ? -1 : 1;
        return index >= 0 && index < Devices.Length ? Devices[index].Fingerprint : null;
    }
    private bool ValidDevices(LayoutDevice[]? devices) => devices is { Length: >= 1 and <= 8 } &&
        devices.All(d => d is not null && d.Fingerprint is { Length: > 0 and <= 128 } && d.Name is { Length: > 0 and <= 80 }) &&
        devices.Count(d => d.Fingerprint == Host) == 1 &&
        devices.Select(d => d.Fingerprint).Distinct(StringComparer.Ordinal).Count() == devices.Length;
    private bool IsValid() => GroupId != Guid.Empty && Version > 0 && !string.IsNullOrWhiteSpace(Host) && ValidDevices(Devices) &&
        (Groups is null ? ActiveGroup == 0 : Groups is { Length: >= 1 and <= 4 } && ActiveGroup >= 0 && ActiveGroup < Groups.Length &&
            Groups.All(g => g is not null && ValidDevices(g.Devices)) && Devices.SequenceEqual(Groups[ActiveGroup].Devices));
    // Retain the original payload for existing single-group signatures.
    private byte[] Payload() => Groups is null ? JsonSerializer.SerializeToUtf8Bytes(new { GroupId, Version, Host, Devices }) :
        JsonSerializer.SerializeToUtf8Bytes(new { GroupId, Version, Host, Devices, Groups, ActiveGroup });
}

public sealed class LayoutPublication(SignedLayout layout)
{
    private readonly HashSet<string> _prepared = [], _committed = [];
    private bool _commitSent;
    public bool CanCommit => layout.Devices.Where(d => d.Fingerprint != layout.Host).All(d => _prepared.Contains(d.Fingerprint));
    public bool IsEffective => _commitSent && layout.Devices.Where(d => d.Fingerprint != layout.Host).All(d => _committed.Contains(d.Fingerprint));
    public bool Acknowledge(string peer, long version, string digest, bool committed)
    {
        if (version != layout.Version || digest != layout.Digest || peer == layout.Host ||
            !layout.Devices.Any(d => d.Fingerprint == peer) || (committed && !_commitSent)) return false;
        (committed ? _committed : _prepared).Add(peer); return true;
    }
    public void MarkCommitSent()
    {
        if (!CanCommit) throw new InvalidOperationException("全部成员持久化布局后才能提交。");
        _commitSent = true;
    }
}

public enum InputKind { Move, Button, Wheel, Key }
public sealed record ControlInput(Guid GroupId, long LayoutVersion, string LayoutDigest, Guid Epoch,
    long Sequence, string Target, InputKind Kind, int Code, int X, int Y, bool Up, bool Extended = false, AdministratorInputProof? AdministratorProof = null);
public sealed class ControlLease(string host, string local, Guid group, long version, string digest, Guid epoch, long now, bool keyboard = true)
{
    private readonly object _gate = new();
    private long _lastSequence;
    public long LastSequence { get { lock (_gate) return _lastSequence; } }
    private long _heartbeat = now;
    private bool _revoked;
    public bool IsLive(long nowMs) { lock (_gate) return !_revoked && nowMs >= _heartbeat && nowMs - _heartbeat < 2500; }
    public void Heartbeat(long nowMs) { lock (_gate) { if (IsLive(nowMs)) _heartbeat = nowMs; } }
    public void Revoke() { lock (_gate) _revoked = true; }
    public bool Accept(string peer, ControlInput input, long nowMs)
    {
        lock (_gate)
        {
        if (!IsLive(nowMs) || peer != host || input.Target != local || input.GroupId != group || input.Epoch != epoch ||
            input.LayoutVersion != version || input.LayoutDigest != digest || input.Sequence != _lastSequence + 1 ||
            !Enum.IsDefined(input.Kind) || Math.Abs((long)input.X) > 32768 || Math.Abs((long)input.Y) > 32768 ||
            (input.Kind == InputKind.Key && (!keyboard || input.Code is < 1 or > 254)) ||
            (input.Kind == InputKind.Button && input.Code is < 1 or > 5)) return false;
        _lastSequence = input.Sequence; return true;
        }
    }
}

public static class PairingProof
{
    public static string Commit(byte[] nonce) => Convert.ToHexString(SHA256.HashData(nonce));
    public static bool VerifyCommitment(string commitment, byte[] nonce)
    {
        if (nonce.Length != 32 || commitment.Length != 64) return false;
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(commitment), SHA256.HashData(nonce)); }
        catch (FormatException) { return false; }
    }
    public static string Code(string host, string member, byte[] hostNonce, byte[] memberNonce)
    {
        if (hostNonce.Length != 32 || memberNonce.Length != 32) throw new ArgumentException("Invalid pairing nonce.");
        var transcript = JsonSerializer.SerializeToUtf8Bytes(new { Protocol = "TYPouch.FlyingMouse.Pair.v1", host, member,
            HostNonce = Convert.ToBase64String(hostNonce), MemberNonce = Convert.ToBase64String(memberNonce) });
        var hash = SHA256.HashData(transcript);
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hash) % 100_000_000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
    }
}

public sealed class PairingConsent
{
    private bool? _local, _remote;
    public bool IsTrusted => _local == true && _remote == true;
    public void DecideLocal(bool allow) { _local ??= allow; }
    public void DecideRemote(bool allow) { _remote ??= allow; }
}
