using System.Buffers.Binary;

namespace TYSearch.Core.Lan.ThirdParty;

// NWT encrypted message envelopes; discovery operation 4 uses a separate binary format.
// The public compatibility seed does not authenticate or protect a peer's identity.
public sealed class NwtEncryptedEnvelope
{
    public const int MaximumEnvelopeBytes = 1024 * 1024;
    private const uint Delta = 0x9e3779b9;
    private static readonly uint[] Key = [0x38617366, 0x686a406b, 0x372a3230, 0x68626c61];
    public uint Operation { get; }
    public ReadOnlyMemory<byte> Payload { get; }

    private NwtEncryptedEnvelope(uint operation, byte[] payload)
    {
        Operation = operation;
        Payload = payload;
    }

    public static NwtEncryptedEnvelope Parse(byte[] frame)
    {
        if (frame is null || frame.Length < 8 || frame.Length > MaximumEnvelopeBytes ||
            BinaryPrimitives.ReadUInt32BigEndian(frame) != frame.Length)
            throw new InvalidDataException("Invalid NWT encrypted envelope length.");
        var operation = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4));
        var payload = frame.AsSpan(8).ToArray();
        Transform(payload, decrypt: true);
        return new(operation, payload);
    }

    public static byte[] Encode(uint operation, byte[] payload)
    {
        if (payload is null || payload.Length > MaximumEnvelopeBytes - 8)
            throw new InvalidDataException("Invalid NWT encrypted payload length.");
        var frame = new byte[payload.Length + 8];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)frame.Length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), operation);
        payload.CopyTo(frame, 8);
        Transform(frame.AsSpan(8), decrypt: false);
        return frame;
    }

    private static void Transform(Span<byte> payload, bool decrypt)
    {
        // Official frames transform complete blocks only; the partial tail is unchanged.
        unchecked
        {
            for (var offset = 0; offset + 8 <= payload.Length; offset += 8)
            {
                var block = payload[offset..];
                var left = BinaryPrimitives.ReadUInt32BigEndian(block);
                var right = BinaryPrimitives.ReadUInt32BigEndian(block[4..]);
                var sum = decrypt ? Delta * 32 : 0;
                for (var round = 0; round < 32; round++)
                {
                    if (decrypt)
                    {
                        right -= (((left << 4) ^ (left >> 5)) + left) ^ (sum + Key[(sum >> 11) & 3]);
                        sum -= Delta;
                        left -= (((right << 4) ^ (right >> 5)) + right) ^ (sum + Key[sum & 3]);
                    }
                    else
                    {
                        left += (((right << 4) ^ (right >> 5)) + right) ^ (sum + Key[sum & 3]);
                        sum += Delta;
                        right += (((left << 4) ^ (left >> 5)) + left) ^ (sum + Key[(sum >> 11) & 3]);
                    }
                }
                BinaryPrimitives.WriteUInt32BigEndian(block, left);
                BinaryPrimitives.WriteUInt32BigEndian(block[4..], right);
            }
        }
    }
}
