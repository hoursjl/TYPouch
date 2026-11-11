using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TYSearch.Core.Lan.ThirdParty;

// NWT's fixed UDP discovery and unencrypted ENet discovery payload.
public sealed class NwtDiscoveryPacket
{
    public const int PacketBytes = 304;
    public const uint ApplicationMarker = 0x5fc1d8ec;
    public const uint Announce = 1, Answer = 2, BinaryHandshake = 4;
    private readonly byte[] _frame;
    public uint Operation { get; }
    // Official peers require this fixed application marker, not a random discovery nonce.
    public uint DiscoveryId { get; }
    public IPAddress BroadcastAddress { get; }
    public string ProtocolVersion { get; }
    public string UserId { get; }
    public ReadOnlyMemory<byte> InstanceData { get; }
    public uint RetryMilliseconds { get; }
    public ushort AuxiliaryPort { get; }
    public ushort SecondaryPort { get; }

    private NwtDiscoveryPacket(byte[] frame)
    {
        _frame = frame;
        Operation = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4));
        DiscoveryId = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(12));
        BroadcastAddress = new IPAddress(frame.AsSpan(20, 4));
        ProtocolVersion = Encoding.ASCII.GetString(frame, 24, 6);
        UserId = Encoding.ASCII.GetString(frame, 30, 32);
        // Official code copies the entire 65-byte field starting at 95.
        InstanceData = frame.AsSpan(95, 65).ToArray();
        RetryMilliseconds = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(160));
        AuxiliaryPort = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(165));
        SecondaryPort = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(167));
    }

    public static NwtDiscoveryPacket Parse(byte[] frame)
    {
        if (frame is null || frame.Length != PacketBytes || BinaryPrimitives.ReadUInt32BigEndian(frame) != PacketBytes ||
            BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8)) != 1 ||
            BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(12)) != ApplicationMarker)
            throw new InvalidDataException("Invalid NWT discovery frame.");
        ValidateOperation(BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4)));
        var version = frame.AsSpan(24, 6);
        foreach (var value in version)
            if (value is < 0x21 or > 0x7e) throw new InvalidDataException("Invalid NWT protocol version.");
        if (frame[62] != 0) throw new InvalidDataException("Invalid NWT discovery identity terminator.");
        ValidateUserId(Encoding.ASCII.GetString(frame, 30, 32));
        // Preserve reserved fields without sharing the caller's mutable receive buffer.
        return new((byte[])frame.Clone());
    }

    public static NwtDiscoveryPacket Create(uint operation, uint discoveryId, IPAddress broadcastAddress,
        string protocolVersion, string userId, byte[] instanceData, uint retryMilliseconds,
        ushort auxiliaryPort, ushort secondaryPort)
    {
        ValidateOperation(operation);
        ValidateUserId(userId);
        if (discoveryId != ApplicationMarker || broadcastAddress is null || broadcastAddress.AddressFamily != AddressFamily.InterNetwork ||
            instanceData is null || instanceData.Length != 65 || protocolVersion is null || protocolVersion.Length != 6 ||
            protocolVersion.Any(value => value is < '!' or > '~'))
            throw new InvalidDataException("Invalid NWT discovery fields.");
        // Initialize all 304 bytes; the official helper clears only the first 264.
        var frame = new byte[PacketBytes];
        BinaryPrimitives.WriteUInt32BigEndian(frame, PacketBytes);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), operation);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(12), discoveryId);
        broadcastAddress.GetAddressBytes().CopyTo(frame, 20);
        Encoding.ASCII.GetBytes(protocolVersion, frame.AsSpan(24, 6));
        Encoding.ASCII.GetBytes(userId, frame.AsSpan(30, 32));
        instanceData.CopyTo(frame, 95);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(160), retryMilliseconds);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(165), auxiliaryPort);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(167), secondaryPort);
        return new(frame);
    }

    public byte[] Encode() => (byte[])_frame.Clone();

    private static void ValidateOperation(uint operation)
    {
        if (operation is not (Announce or Answer or BinaryHandshake))
            throw new InvalidDataException("Unsupported NWT discovery operation.");
    }

    private static void ValidateUserId(string userId)
    {
        if (userId is null || userId.Length != 32 || userId.Any(value => !char.IsAsciiHexDigit(value)))
            throw new InvalidDataException("NWT discovery identity must contain 32 hexadecimal characters.");
    }
}
