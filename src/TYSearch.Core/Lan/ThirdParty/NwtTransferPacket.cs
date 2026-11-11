using System.Buffers.Binary;
using System.Text;

namespace TYSearch.Core.Lan.ThirdParty;

// CFileTranEngine's numeric-ID TCP frames, distinct from the 32-byte-ID subprotocol.
public sealed class NwtTransferPacket
{
    public const int MaximumFrameBytes = 0x80000;
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
    private readonly byte[] _frame;
    public uint Operation { get; }
    public ulong FileId { get; }
    public string Password { get; } = "";
    // Preserve the second request string without guessing its business meaning.
    public string SecondaryText { get; } = "";
    public ulong TotalBytes { get; }
    public ulong TimestampValue { get; }
    public ulong Offset { get; }
    public ReadOnlyMemory<byte> Payload { get; }

    private NwtTransferPacket(byte[] frame)
    {
        _frame = frame;
        Operation = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8));
        FileId = BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(52));
        switch (Operation)
        {
            case 1:
                Password = ReadString(frame.AsSpan(60, 100));
                SecondaryText = ReadString(frame.AsSpan(160, 100));
                break;
            case 2:
                TotalBytes = BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(60));
                TimestampValue = BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(68));
                break;
            case 3:
                Offset = BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(60));
                break;
            case 4:
                TotalBytes = BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(60));
                Offset = BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(68));
                var count = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(76));
                if (count != frame.Length - 100 || Offset > TotalBytes || count > TotalBytes - Offset)
                    throw new InvalidDataException("Invalid NWT file data bounds.");
                Payload = frame.AsMemory(100);
                break;
        }
    }

    public static NwtTransferPacket Parse(byte[] frame)
    {
        if (frame is null || frame.Length < 12 || frame.Length > MaximumFrameBytes ||
            BinaryPrimitives.ReadUInt32BigEndian(frame) != frame.Length ||
            BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4)) != 1)
            throw new InvalidDataException("Invalid NWT file frame header.");
        var operation = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8));
        var validLength = operation switch
        {
            1 => frame.Length == 500,
            2 or 3 => frame.Length == 108,
            4 => frame.Length >= 100,
            _ => false
        };
        if (!validLength) throw new InvalidDataException("Unsupported NWT file frame or length.");
        return new((byte[])frame.Clone());
    }

    public static NwtTransferPacket Request(ulong fileId, string password, string secondaryText)
    {
        var frame = Header(1, fileId, 500);
        WriteString(password, frame.AsSpan(60, 100));
        WriteString(secondaryText, frame.AsSpan(160, 100));
        return new(frame);
    }

    public static NwtTransferPacket Reply(ulong fileId, ulong totalBytes, ulong timestampValue)
    {
        var frame = Header(2, fileId, 108);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(60), totalBytes);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(68), timestampValue);
        return new(frame);
    }

    public static NwtTransferPacket Start(ulong fileId, ulong offset)
    {
        var frame = Header(3, fileId, 108);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(60), offset);
        return new(frame);
    }

    public static NwtTransferPacket Data(ulong fileId, ulong totalBytes, ulong offset, byte[] payload)
    {
        if (payload is null || payload.Length > MaximumFrameBytes - 100 || offset > totalBytes ||
            (ulong)payload.Length > totalBytes - offset)
            throw new InvalidDataException("Invalid NWT file data bounds.");
        var frame = Header(4, fileId, 100 + payload.Length);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(60), totalBytes);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(68), offset);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(76), (uint)payload.Length);
        payload.CopyTo(frame, 100);
        return new(frame);
    }

    public byte[] Encode() => (byte[])_frame.Clone();

    public static async Task<NwtTransferPacket> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32BigEndian(prefix);
        // Validate the peer-controlled size before allocating a frame buffer.
        if (length < 12 || length > MaximumFrameBytes) throw new InvalidDataException("Invalid NWT file stream length.");
        var frame = new byte[(int)length]; prefix.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(4), cancellationToken).ConfigureAwait(false);
        return Parse(frame);
    }

    private static byte[] Header(uint operation, ulong fileId, int length)
    {
        // Official constructors can retain heap bytes; always initialize outbound frames.
        var frame = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), operation);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(52), fileId);
        return frame;
    }

    private static string ReadString(ReadOnlySpan<byte> bytes)
    {
        for (var index = 0; index < bytes.Length; index += 2)
        {
            if (bytes[index] != 0 || bytes[index + 1] != 0) continue;
            try { return Utf16.GetString(bytes[..index]); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid NWT file UTF-16 field.", ex); }
        }
        throw new InvalidDataException("Unterminated NWT file string.");
    }

    private static void WriteString(string value, Span<byte> destination)
    {
        if (value is null || value.Length > 49 || value.Contains('\0'))
            throw new InvalidDataException("Invalid NWT file string length or terminator.");
        try { Utf16.GetBytes(value.AsSpan(), destination); }
        catch (EncoderFallbackException ex) { throw new InvalidDataException("Invalid NWT file UTF-16 field.", ex); }
    }
}
