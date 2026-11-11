using System.Buffers.Binary;

namespace TYSearch.Core.Lan.ThirdParty;

// Bind one instance to one validated peer endpoint and ENet session; this is not authentication.
// Reliable ordering, retransmissions and completed-message deduplication belong to that session.
public sealed class NwtEnetReassembler
{
    private const int MaximumGroups = 16;
    private const int MaximumBufferedBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly Dictionary<(byte Channel, ushort Sequence), Group> _groups = [];
    public int PendingCount => _groups.Count;
    public int BufferedBytes { get; private set; }

    public byte[]? Add(NwtEnetCommand command, DateTimeOffset now)
    {
        if (command is null || command.Number != 8)
            throw new InvalidDataException("Expected a reliable NWT ENet fragment.");
        Expire(now);
        var body = command.Body.Span;
        var key = (command.Channel, BinaryPrimitives.ReadUInt16BigEndian(body));
        var count = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        var index = BinaryPrimitives.ReadUInt32BigEndian(body[8..]);
        var total = (int)BinaryPrimitives.ReadUInt32BigEndian(body[12..]);
        var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(body[16..]);
        var data = body[20..];
        if (!_groups.TryGetValue(key, out var group))
        {
            if (_groups.Count >= MaximumGroups || total > MaximumBufferedBytes - BufferedBytes)
                throw new InvalidDataException("NWT ENet fragment buffer limit exceeded.");
            group = new(total, count, now);
            _groups.Add(key, group);
            BufferedBytes += total;
        }
        if (group.Count != count || group.Buffer.Length != total)
            throw new InvalidDataException("Conflicting NWT ENet fragment metadata.");
        if (group.Segments.TryGetValue(index, out var duplicate))
        {
            if (duplicate.Offset != offset || duplicate.Length != data.Length ||
                !group.Buffer.AsSpan(offset, data.Length).SequenceEqual(data))
                throw new InvalidDataException("Conflicting duplicate NWT ENet fragment.");
            return null;
        }
        foreach (var segment in group.Segments.Values)
            if (offset < segment.Offset + segment.Length && segment.Offset < offset + data.Length)
                throw new InvalidDataException("Overlapping NWT ENet fragments.");
        if (group.Segments.Count + 1 == count && group.ReceivedBytes + data.Length != total)
            throw new InvalidDataException("NWT ENet fragment coverage has gaps.");
        data.CopyTo(group.Buffer.AsSpan(offset));
        group.Segments.Add(index, (offset, data.Length));
        group.ReceivedBytes += data.Length;
        if (group.Segments.Count != count) return null;
        _groups.Remove(key);
        BufferedBytes -= group.Buffer.Length;
        return group.Buffer;
    }

    public void Expire(DateTimeOffset now)
    {
        // Retries do not extend allocation lifetime indefinitely.
        foreach (var (key, group) in _groups.ToArray())
        {
            if (now - group.Created < Lifetime) continue;
            _groups.Remove(key);
            BufferedBytes -= group.Buffer.Length;
        }
    }

    private sealed class Group(int total, uint count, DateTimeOffset created)
    {
        public byte[] Buffer { get; } = new byte[total];
        public uint Count { get; } = count;
        public DateTimeOffset Created { get; } = created;
        public Dictionary<uint, (int Offset, int Length)> Segments { get; } = [];
        public int ReceivedBytes { get; set; }
    }
}
