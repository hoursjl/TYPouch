using System.Buffers.Binary;
using System.Text.Json;

namespace TYPouch.FlyingMouse;

public static class AdministratorInputTransport
{
    private const int MaximumFrameSize = 1024;
    private sealed record Delivery(AdministratorInputProof Proof, bool Apply);

    public static async Task ServeAsync(Stream channel, AdministratorInputLease authorization, Func<bool> available,
        Action<AdministratorInputEvent> apply, Action release, CancellationToken stop)
    {
        try
        {
            await channel.WriteAsync(authorization.Challenge.ToByteArray(), stop).ConfigureAwait(false);
            byte[] size = new byte[2];
            byte[] data = new byte[MaximumFrameSize];
            byte[] applied = [1];
            while (available() && authorization.IsLive(Environment.TickCount64))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(AdministratorInputLease.TimeoutMilliseconds);
                await channel.ReadExactlyAsync(size, deadline.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadUInt16LittleEndian(size);
                if (length is 0 or > MaximumFrameSize) return;
                await channel.ReadExactlyAsync(data.AsMemory(0, length), deadline.Token).ConfigureAwait(false);
                var delivery = JsonSerializer.Deserialize<Delivery>(data.AsSpan(0, length));
                if (delivery?.Proof is not { } proof || !available() || !authorization.TryAccept(proof, Environment.TickCount64)) return;
                if (proof.Input is { } input)
                {
                    if (delivery.Apply) apply(input);
                    else release();
                }
                await channel.WriteAsync(applied, deadline.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            authorization.Revoke();
            release();
        }
    }

    public static async Task<Guid> ReadChallengeAsync(Stream channel, CancellationToken stop)
    {
        byte[] challenge = new byte[16];
        await channel.ReadExactlyAsync(challenge, stop).ConfigureAwait(false);
        var value = new Guid(challenge);
        if (value == Guid.Empty) throw new InvalidDataException("Invalid administrator input challenge.");
        return value;
    }

    public static async Task DeliverAsync(Stream channel, AdministratorInputProof proof, bool apply, CancellationToken stop)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new Delivery(proof, apply));
        if (data.Length > MaximumFrameSize) throw new InvalidDataException("Administrator input proof exceeds the frame limit.");
        byte[] frame = new byte[data.Length + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)data.Length);
        data.CopyTo(frame, 2);
        await channel.WriteAsync(frame, stop).ConfigureAwait(false);
        await channel.ReadExactlyAsync(frame.AsMemory(0, 1), stop).ConfigureAwait(false);
        if (frame[0] != 1) throw new InvalidDataException("Administrator input was not acknowledged.");
    }
}
