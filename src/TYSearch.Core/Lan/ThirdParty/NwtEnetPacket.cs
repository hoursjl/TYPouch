using System.Buffers.Binary;

namespace TYSearch.Core.Lan.ThirdParty;

// NWT's observed ENet datagrams have no checksum or compression wrapper.
public sealed class NwtEnetPacket
{
    public const int MaximumDatagramBytes = 65507;
    public const int MaximumCommands = 32;
    public ushort PeerId { get; }
    public byte SessionId { get; }
    public ushort? SentTime { get; }
    public IReadOnlyList<NwtEnetCommand> Commands { get; }

    private NwtEnetPacket(ushort peerId, byte sessionId, ushort? sentTime, NwtEnetCommand[] commands)
    {
        PeerId = peerId;
        SessionId = sessionId;
        SentTime = sentTime;
        Commands = Array.AsReadOnly(commands);
    }

    public static NwtEnetPacket Parse(byte[] datagram)
    {
        if (datagram is null || datagram.Length < 6 || datagram.Length > MaximumDatagramBytes)
            throw new InvalidDataException("Invalid NWT ENet datagram length.");
        var header = BinaryPrimitives.ReadUInt16BigEndian(datagram);
        if ((header & 0x4000) != 0)
            throw new InvalidDataException("Compressed NWT ENet datagrams are unsupported.");
        ushort? time = (header & 0x8000) != 0 ? BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2)) : null;
        var cursor = time.HasValue ? 4 : 2;
        var commands = new List<NwtEnetCommand>();
        while (cursor < datagram.Length)
        {
            if (commands.Count >= MaximumCommands || datagram.Length - cursor < 4)
                throw new InvalidDataException("Invalid NWT ENet command count or header.");
            var span = datagram.AsSpan(cursor);
            var length = NwtEnetCommand.ReadLength(span);
            if (length > span.Length)
                throw new InvalidDataException("Truncated NWT ENet command.");
            commands.Add(NwtEnetCommand.Create(span[0], span[1], BinaryPrimitives.ReadUInt16BigEndian(span[2..]),
                span.Slice(4, length - 4).ToArray()));
            cursor += length;
        }
        return Create((ushort)(header & 0xfff), (byte)((header >> 12) & 3), time, commands.ToArray());
    }

    public static NwtEnetPacket Create(ushort peerId, byte sessionId, ushort? sentTime, NwtEnetCommand[] commands)
    {
        if (peerId > 0xfff || sessionId > 3 || commands is null || commands.Length is < 1 or > MaximumCommands ||
            commands.Any(command => command is null || (command.AcknowledgementRequested && !sentTime.HasValue)))
            throw new InvalidDataException("Invalid NWT ENet packet fields.");
        var length = (sentTime.HasValue ? 4 : 2) + commands.Sum(command => command.Body.Length + 4);
        if (length > MaximumDatagramBytes)
            throw new InvalidDataException("NWT ENet datagram exceeds its size limit.");
        return new(peerId, sessionId, sentTime, (NwtEnetCommand[])commands.Clone());
    }

    public byte[] Encode()
    {
        var datagram = new byte[(SentTime.HasValue ? 4 : 2) + Commands.Sum(command => command.Body.Length + 4)];
        BinaryPrimitives.WriteUInt16BigEndian(datagram, (ushort)(PeerId | SessionId << 12 | (SentTime.HasValue ? 0x8000 : 0)));
        var cursor = 2;
        if (SentTime.HasValue)
        {
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), SentTime.Value);
            cursor = 4;
        }
        foreach (var command in Commands)
        {
            datagram[cursor] = command.Kind;
            datagram[cursor + 1] = command.Channel;
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(cursor + 2), command.ReliableSequence);
            command.Body.Span.CopyTo(datagram.AsSpan(cursor + 4));
            cursor += command.Body.Length + 4;
        }
        return datagram;
    }
}

public sealed class NwtEnetCommand
{
    public byte Kind { get; }
    public byte Channel { get; }
    public ushort ReliableSequence { get; }
    public ReadOnlyMemory<byte> Body { get; }
    public byte Number => (byte)(Kind & 15);
    public bool AcknowledgementRequested => (Kind & 0x80) != 0;

    private NwtEnetCommand(byte kind, byte channel, ushort sequence, byte[] body)
    {
        Kind = kind;
        Channel = channel;
        ReliableSequence = sequence;
        Body = body;
    }

    public static NwtEnetCommand Create(byte kind, byte channel, ushort sequence, byte[] body)
    {
        if (body is null || body.Length > NwtEnetPacket.MaximumDatagramBytes - 6)
            throw new InvalidDataException("Invalid NWT ENet command body.");
        var number = kind & 15;
        var flags = kind & 0xf0;
        var validFlags = number switch
        {
            1 or 7 or 12 => flags == 0,
            2 or 3 or 5 or 6 or 8 or 10 or 11 => flags == 0x80,
            4 => flags is 0x80 or 0x40,
            9 => flags == 0x40,
            _ => false
        };
        if (!validFlags || ((number is 2 or 3 or 4 or 5 or 10 or 11) && channel != 255) ||
            ((number is 6 or 7 or 8 or 9 or 12) && channel == 255))
            throw new InvalidDataException("Invalid NWT ENet command type, flags or channel.");
        var frame = new byte[body.Length + 4];
        frame[0] = kind;
        body.CopyTo(frame, 4);
        if (ReadLength(frame) != frame.Length)
            throw new InvalidDataException("Invalid NWT ENet command length.");
        if (number is 8 or 12)
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(4));
            var index = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(8));
            var total = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(12));
            var offset = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16));
            var length = body.Length - 20;
            if (count is < 1 or > 1024 || index >= count || total is < 1 or > 1048576 ||
                count > total || length == 0 || offset > total || length > total - offset ||
                (number == 8 && sequence != unchecked((ushort)(BinaryPrimitives.ReadUInt16BigEndian(body) + index))))
                throw new InvalidDataException("Invalid NWT ENet fragment bounds or sequence.");
        }
        return new(kind, channel, sequence, (byte[])body.Clone());
    }

    public static NwtEnetCommand Acknowledge(byte channel, ushort sequence, ushort receivedSentTime)
    {
        var body = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(body, sequence);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(2), receivedSentTime);
        return Create(1, channel, sequence, body);
    }

    internal static int ReadLength(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4) throw new InvalidDataException("Truncated NWT ENet command header.");
        var number = frame[0] & 15;
        var headerLength = number switch
        {
            1 or 4 or 7 or 9 => 8,
            2 => 48,
            3 => 44,
            5 => 4,
            6 => 6,
            8 or 12 => 24,
            10 => 12,
            11 => 16,
            _ => throw new InvalidDataException("Unsupported NWT ENet command.")
        };
        if (frame.Length < headerLength) throw new InvalidDataException("Truncated NWT ENet command fields.");
        return number switch
        {
            6 => headerLength + BinaryPrimitives.ReadUInt16BigEndian(frame[4..]),
            7 or 8 or 9 or 12 => headerLength + BinaryPrimitives.ReadUInt16BigEndian(frame[6..]),
            _ => headerLength
        };
    }
}
