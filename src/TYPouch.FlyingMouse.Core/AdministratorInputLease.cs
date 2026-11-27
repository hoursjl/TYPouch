using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TYPouch.FlyingMouse;

public sealed record AdministratorInputEvent(InputKind Kind, int Code, int X, int Y, bool Up, bool Extended)
{
    public static AdministratorInputEvent FromControlInput(ControlInput input) =>
        new(input.Kind, input.Code, input.X, input.Y, input.Up, input.Extended);

    internal bool IsValid() => Kind switch
    {
        InputKind.Move => Code == 0 && !Up && !Extended && Math.Abs((long)X) <= 32768 && Math.Abs((long)Y) <= 32768,
        InputKind.Button => Code is >= 1 and <= 5 && X == 0 && Y == 0 && !Extended,
        InputKind.Wheel => Code is 0 or 1 && X is >= -32768 and <= 32768 && X != 0 && Y == 0 && !Up && !Extended,
        InputKind.Key => Code is >= 1 and <= 254 && X is >= 0 and <= 65535 && Y == 0,
        _ => false
    };
}

public sealed record AdministratorInputProof(Guid Challenge, Guid Epoch, long Sequence, string Recipient, long HostTick,
    AdministratorInputEvent? Input, byte[] Signature)
{
    public static AdministratorInputProof Create(ECDsa host, Guid challenge, Guid epoch, long sequence,
        string recipient, AdministratorInputEvent? input, long? hostTick = null)
    {
        var proof = new AdministratorInputProof(challenge, epoch, sequence, recipient, hostTick ?? Environment.TickCount64, input, []);
        return proof with { Signature = host.SignData(proof.Payload(), HashAlgorithmName.SHA256) };
    }

    // Fixed field widths keep the signed representation independent of JSON and locale.
    internal byte[] Payload()
    {
        ReadOnlySpan<byte> domain = "TYPouch.FlyingMouse.AdministratorInput.v1"u8;
        byte[] data = new byte[domain.Length + 96];
        domain.CopyTo(data);
        var fields = data.AsSpan(domain.Length);
        Challenge.TryWriteBytes(fields);
        Epoch.TryWriteBytes(fields[16..]);
        BinaryPrimitives.WriteInt64BigEndian(fields[32..], Sequence);
        Convert.FromHexString(Recipient).CopyTo(fields[40..72]);
        BinaryPrimitives.WriteInt64BigEndian(fields[88..], HostTick);
        if (Input is { } input)
        {
            fields[72] = 1;
            fields[73] = (byte)input.Kind;
            BinaryPrimitives.WriteInt32BigEndian(fields[74..], input.Code);
            BinaryPrimitives.WriteInt32BigEndian(fields[78..], input.X);
            BinaryPrimitives.WriteInt32BigEndian(fields[82..], input.Y);
            fields[86] = input.Up ? (byte)1 : (byte)0;
            fields[87] = input.Extended ? (byte)1 : (byte)0;
        }
        return data;
    }
}

// One lease lives entirely inside the input receiver. Its caller serializes acceptance and injection.
public sealed class AdministratorInputLease : IDisposable
{
    public const int TimeoutMilliseconds = 2500;
    private readonly ECDsa _host;
    private readonly string _recipient;
    private long _acceptedAt;
    private long _lastSequence;
    private long _firstHostTick, _firstLocalTick, _lastHostTick;
    private Guid _epoch;
    private bool _revoked;
    public Guid Challenge { get; } = Guid.NewGuid();

    public AdministratorInputLease(ReadOnlySpan<byte> hostPublicKey, string hostFingerprint, string recipient, long now)
    {
        if (!IsFingerprint(hostFingerprint) || !IsFingerprint(recipient) ||
            Convert.ToHexString(SHA256.HashData(hostPublicKey)) != hostFingerprint || hostFingerprint == recipient)
            throw new CryptographicException("Invalid administrator input enrollment.");
        _host = ECDsa.Create();
        try
        {
            _host.ImportSubjectPublicKeyInfo(hostPublicKey, out int read);
            if (read != hostPublicKey.Length || _host.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException("Invalid administrator input host key.");
        }
        catch { _host.Dispose(); throw; }
        _recipient = recipient;
        _acceptedAt = now;
    }

    public static bool IsFingerprint(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    public bool IsLive(long now) => !_revoked && now >= _acceptedAt && now - _acceptedAt < TimeoutMilliseconds;
    public void Revoke() => _revoked = true;

    public bool TryAccept(AdministratorInputProof proof, long now)
    {
        if (!IsLive(now) || proof.Challenge != Challenge || proof.Recipient != _recipient ||
            proof.Epoch == Guid.Empty || proof.HostTick < 0 || proof.Sequence != _lastSequence + 1 || proof.Signature is not { Length: 64 } ||
            (_epoch == Guid.Empty ? proof.Input is not null : proof.Epoch != _epoch) ||
            (proof.Input is { } input && !input.IsValid())) return false;
        if (_epoch != Guid.Empty && (proof.HostTick < _lastHostTick ||
            Math.Abs((proof.HostTick - _firstHostTick) - (now - _firstLocalTick)) >= TimeoutMilliseconds)) return false;
        if (!_host.VerifyData(proof.Payload(), proof.Signature, HashAlgorithmName.SHA256)) return false;
        if (_epoch == Guid.Empty)
        {
            _firstHostTick = proof.HostTick;
            _firstLocalTick = now;
        }
        _epoch = proof.Epoch;
        _lastHostTick = proof.HostTick;
        _lastSequence = proof.Sequence;
        _acceptedAt = now;
        return true;
    }

    public void Dispose()
    {
        Revoke();
        _host.Dispose();
    }
}
