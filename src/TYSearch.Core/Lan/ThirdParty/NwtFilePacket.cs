using System.Buffers.Binary;
using System.Text;

namespace TYSearch.Core.Lan.ThirdParty;

// This 32-byte-ID subprotocol is distinct from the numeric-ID X_SEND_FILE engine.

// Normal NWT TCP file frames, independently checked against official builders.
// This codec does not implement discovery, task authorization or business receipts.
public sealed class NwtFilePacket
{
    public const uint Request = 1, Reply = 2, FileData = 3;
    public const int MaximumFrameBytes = 0x80000;
    private const int RequestBytes = 344, ReplyBytes = 356, DataHeaderBytes = 152;

    public uint Operation { get; }
    // The 32-byte wire identifier is distinct from XML's numeric FILE_ID.
    public string FileId { get; }
    public uint Status { get; }
    public ulong TotalSize { get; }
    public ulong Offset { get; }
    public ReadOnlyMemory<byte> Data { get; }

    private NwtFilePacket(uint operation, string fileId = "", uint status = 0,
        ulong totalSize = 0, ulong offset = 0, byte[]? data = null)
    {
        Operation = operation;
        FileId = fileId;
        Status = status;
        TotalSize = totalSize;
        Offset = offset;
        Data = data ?? Array.Empty<byte>();
    }

    public static byte[] EncodeRequest(string fileId)
    {
        ValidateId(fileId);
        var frame = Header(RequestBytes, Request);
        Encoding.ASCII.GetBytes(fileId, frame.AsSpan(0x70, 32));
        return frame;
    }

    public static byte[] EncodeReply(string fileId, uint status, ulong totalSize)
    {
        ValidateId(fileId);
        var frame = Header(ReplyBytes, Reply);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0x70), status);
        Encoding.ASCII.GetBytes(fileId, frame.AsSpan(0x74, 32));
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(0x94), totalSize);
        return frame;
    }

    public static byte[] EncodeData(ulong totalSize, ulong offset, byte[] data)
    {
        if (data is null) throw new InvalidDataException("Missing NWT file data.");
        ValidateData(totalSize, offset, data.Length);
        var frame = Header(DataHeaderBytes + data.Length, FileData);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(0x70), totalSize);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(0x78), offset);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0x80), (uint)data.Length);
        data.CopyTo(frame, DataHeaderBytes);
        return frame;
    }

    public static NwtFilePacket Parse(byte[] frame)
    {
        if (frame is null || frame.Length < 12 || frame.Length > MaximumFrameBytes)
            throw new InvalidDataException("Invalid NWT file frame length.");
        var bytes = frame.AsSpan();
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes) != frame.Length ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]) != 1)
            throw new InvalidDataException("Invalid NWT file frame header.");
        var operation = BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]);
        switch (operation)
        {
            case Request when bytes.Length == RequestBytes:
                return new(Request, ReadId(bytes.Slice(0x70, 32)));
            case Reply when bytes.Length == ReplyBytes:
                return new(Reply, ReadId(bytes.Slice(0x74, 32)),
                    BinaryPrimitives.ReadUInt32BigEndian(bytes[0x70..]),
                    BinaryPrimitives.ReadUInt64BigEndian(bytes[0x94..]));
            case FileData when bytes.Length > DataHeaderBytes:
                var total = BinaryPrimitives.ReadUInt64BigEndian(bytes[0x70..]);
                var offset = BinaryPrimitives.ReadUInt64BigEndian(bytes[0x78..]);
                var count = BinaryPrimitives.ReadUInt32BigEndian(bytes[0x80..]);
                if (count != bytes.Length - DataHeaderBytes)
                    throw new InvalidDataException("Invalid NWT file payload length.");
                ValidateData(total, offset, (int)count);
                return new(FileData, totalSize: total, offset: offset, data: bytes[DataHeaderBytes..].ToArray());
            default:
                throw new InvalidDataException("Unsupported NWT file operation or frame length.");
        }
    }

    public static async Task<NwtFilePacket?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var prefix = new byte[4];
        var read = await stream.ReadAsync(prefix, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        await stream.ReadExactlyAsync(prefix.AsMemory(read), cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32BigEndian(prefix);
        // Bound the peer-controlled length before allocating or reading its body.
        if (length < 12 || length > MaximumFrameBytes)
            throw new InvalidDataException("Invalid NWT file stream frame length.");
        var frame = new byte[(int)length];
        prefix.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(4), cancellationToken).ConfigureAwait(false);
        return Parse(frame);
    }

    private static byte[] Header(int length, uint operation)
    {
        var frame = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), operation);
        return frame;
    }

    private static string ReadId(ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
            if (value is < 0x21 or > 0x7e) throw new InvalidDataException("Invalid NWT file identifier.");
        return Encoding.ASCII.GetString(bytes);
    }

    private static void ValidateId(string fileId)
    {
        if (fileId is null || fileId.Length != 32 || fileId.Any(value => value is < '!' or > '~'))
            throw new InvalidDataException("NWT file identifier must be 32 printable ASCII bytes.");
    }

    private static void ValidateData(ulong totalSize, ulong offset, int length)
    {
        // Subtraction avoids overflow when the peer declares a large file offset.
        if (length <= 0 || length > MaximumFrameBytes - DataHeaderBytes ||
            totalSize == 0 || offset > totalSize || (ulong)length > totalSize - offset)
            throw new InvalidDataException("NWT file payload is outside the declared file.");
    }
}
