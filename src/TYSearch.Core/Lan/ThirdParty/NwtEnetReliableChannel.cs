using System.Buffers.Binary;

namespace TYSearch.Core.Lan.ThirdParty;

// One serialized data channel in an already validated peer/session; not peer authentication.
public sealed class NwtEnetReliableChannel
{
    private const int Window = 1024;
    private const int MaximumBufferedBytes = 4 * 1024 * 1024;
    private const int LifetimeMilliseconds = 30000;
    private const int MaximumAttempts = 8;
    private readonly byte _channel;
    private readonly int _mtu;
    private readonly LinkedList<Outbound> _outgoing = [];
    private readonly Dictionary<ushort, Outbound> _sent = [];
    private readonly Dictionary<ushort, Inbound> _incoming = [];
    private readonly Dictionary<ushort, FragmentGroup> _groups = [];
    private ushort _incomingSequence;
    private ushort _outgoingSequence;
    private long _lastTime;
    public bool IsFailed { get; private set; }
    public int PendingSendCount => _sent.Values.Count(item => !item.Acknowledged);
    public int PendingReceiveCount => _incoming.Count;
    public int SendBufferedBytes { get; private set; }
    public int SendInFlightBytes { get; private set; }
    public int SendWindowBytes { get; private set; } = 65536;
    public int ReceiveReservedBytes { get; private set; }

    public NwtEnetReliableChannel(byte channel = 0, ushort incomingSequence = 0, ushort outgoingSequence = 0, int mtu = 1400)
    {
        if (channel == 255) throw new ArgumentOutOfRangeException(nameof(channel));
        if (mtu is < 576 or > 4096) throw new ArgumentOutOfRangeException(nameof(mtu));
        _channel = channel;
        _incomingSequence = incomingSequence;
        _outgoingSequence = outgoingSequence;
        _mtu = mtu;
    }

    public ushort Queue(byte[] payload, long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        if (payload is null || payload.Length is < 1 or > NwtEncryptedEnvelope.MaximumEnvelopeBytes)
            throw new InvalidDataException("Invalid NWT reliable payload length.");
        var fragmented = payload.Length > _mtu - 10;
        var capacity = _mtu - 28;
        var count = fragmented ? (payload.Length + capacity - 1) / capacity : 1;
        if (count > Window - _outgoing.Count || payload.Length > MaximumBufferedBytes - SendBufferedBytes)
            throw new InvalidDataException("NWT reliable send window is full.");
        var first = unchecked((ushort)(_outgoingSequence + 1));
        for (var index = 0; index < count; index++)
        {
            var sequence = unchecked((ushort)(first + index));
            var offset = fragmented ? index * capacity : 0;
            var length = fragmented ? Math.Min(capacity, payload.Length - offset) : payload.Length;
            var body = new byte[length + (fragmented ? 20 : 2)];
            if (fragmented)
            {
                BinaryPrimitives.WriteUInt16BigEndian(body, first);
                BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(2), (ushort)length);
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), (uint)count);
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(8), (uint)index);
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(12), (uint)payload.Length);
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), (uint)offset);
            }
            else BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)length);
            payload.AsSpan(offset, length).CopyTo(body.AsSpan(fragmented ? 20 : 2));
            var command = NwtEnetCommand.Create(fragmented ? (byte)0x88 : (byte)0x86, _channel, sequence, body);
            var item = new Outbound(command, length, nowMilliseconds);
            _outgoing.AddLast(item);
            _sent.Add(sequence, item);
        }
        _outgoingSequence = unchecked((ushort)(_outgoingSequence + count));
        SendBufferedBytes += payload.Length;
        return first;
    }

    // The enclosing packet must use (ushort)nowMilliseconds as its SentTime.
    // Each returned command fits one datagram at the negotiated MTU.
    public IReadOnlyList<NwtEnetCommand> Poll(long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        var commands = new List<NwtEnetCommand>();
        foreach (var item in _outgoing)
        {
            if (item.Acknowledged || nowMilliseconds < item.NextSend) continue;
            if (item.Attempts >= MaximumAttempts) Fail("NWT reliable retry limit exceeded.");
            if (item.Attempts == 0)
            {
                if (item.PayloadBytes > SendWindowBytes - SendInFlightBytes) continue;
                SendInFlightBytes += item.PayloadBytes;
            }
            item.Attempts++;
            item.SentTimes.Add(unchecked((ushort)nowMilliseconds));
            item.NextSend = nowMilliseconds + Math.Min(4000, 500 << Math.Min(item.Attempts - 1, 3));
            commands.Add(item.Command!);
            if (commands.Count >= NwtEnetPacket.MaximumCommands) break;
        }
        return commands.AsReadOnly();
    }

    public void SetSendWindow(int bytes)
    {
        if (bytes is < 4096 or > 65536) throw new ArgumentOutOfRangeException(nameof(bytes));
        SendWindowBytes = bytes;
    }

    public bool Acknowledge(NwtEnetCommand acknowledgement, long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        if (acknowledgement is null || acknowledgement.Channel != _channel || acknowledgement.Number != 1)
            throw new InvalidDataException("Invalid NWT data acknowledgement.");
        var body = acknowledgement.Body.Span;
        var sequence = BinaryPrimitives.ReadUInt16BigEndian(body);
        var sentTime = BinaryPrimitives.ReadUInt16BigEndian(body[2..]);
        if (!_sent.TryGetValue(sequence, out var item) || item.Acknowledged || !item.SentTimes.Contains(sentTime))
            return false;
        item.Acknowledged = true;
        item.Command = null;
        SendBufferedBytes -= item.PayloadBytes;
        SendInFlightBytes -= item.PayloadBytes;
        // Keep sequence holes reserved even when later commands were acknowledged.
        while (_outgoing.First is { Value.Acknowledged: true } first)
        {
            _sent.Remove(first.Value.Sequence);
            _outgoing.RemoveFirst();
        }
        return true;
    }

    public NwtEnetDelivery Receive(NwtEnetCommand command, ushort sentTime, long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        if (command is null || command.Channel != _channel || command.Number is not (6 or 8))
            throw new InvalidDataException("Expected NWT reliable data on this channel.");
        var distance = Distance(command.ReliableSequence, _incomingSequence);
        var acknowledgement = NwtEnetCommand.Acknowledge(_channel, command.ReliableSequence, sentTime);
        if (distance == 0 || distance >= 0x8000) return new(acknowledgement, Array.Empty<byte[]>());
        if (distance > Window) throw new InvalidDataException("NWT reliable receive window exceeded.");
        if (_incoming.TryGetValue(command.ReliableSequence, out var duplicate))
        {
            if (duplicate.Command.Kind != command.Kind || !duplicate.Command.Body.Span.SequenceEqual(command.Body.Span))
                throw new InvalidDataException("Conflicting NWT reliable duplicate.");
            return new(acknowledgement, Array.Empty<byte[]>());
        }

        if (command.Number == 8)
        {
            var group = ValidateFragment(command);
            if (!_groups.ContainsKey(group.Start))
            {
                _groups.Add(group.Start, group);
                ReceiveReservedBytes += group.Total;
            }
            group.Fragments.Add(BinaryPrimitives.ReadUInt32BigEndian(command.Body.Span[8..]), command);
            group.ReceivedBytes += command.Body.Length - 20;
        }
        else
        {
            if (_groups.Values.Any(group => Distance(command.ReliableSequence, group.Start) < group.Count))
                throw new InvalidDataException("NWT reliable data overlaps a fragment sequence range.");
            var length = command.Body.Length - 2;
            if (length > MaximumBufferedBytes - ReceiveReservedBytes)
                throw new InvalidDataException("NWT reliable receive buffer limit exceeded.");
            ReceiveReservedBytes += length;
        }
        _incoming.Add(command.ReliableSequence, new(command, nowMilliseconds));
        return new(acknowledgement, Drain());
    }

    private FragmentGroup ValidateFragment(NwtEnetCommand command)
    {
        var body = command.Body.Span;
        var start = BinaryPrimitives.ReadUInt16BigEndian(body);
        var count = (int)BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        var total = (int)BinaryPrimitives.ReadUInt32BigEndian(body[12..]);
        var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(body[16..]);
        var length = body.Length - 20;
        var distance = Distance(start, _incomingSequence);
        if (distance == 0 || distance > Window || count > Window - distance + 1)
            throw new InvalidDataException("NWT fragment sequence range exceeds the receive window.");
        if (!_groups.TryGetValue(start, out var group))
        {
            if (_groups.Count >= 16 || total > MaximumBufferedBytes - ReceiveReservedBytes ||
                _groups.Values.Any(other => distance < Distance(other.Start, _incomingSequence) + other.Count &&
                    Distance(other.Start, _incomingSequence) < distance + count) ||
                _incoming.Values.Any(item => Distance(item.Command.ReliableSequence, start) < count))
                throw new InvalidDataException("NWT fragment reservation conflicts or exceeds its limit.");
            group = new(start, count, total);
        }
        if (group.Count != count || group.Total != total)
            throw new InvalidDataException("Conflicting NWT reliable fragment metadata.");
        foreach (var other in group.Fragments.Values)
        {
            var otherOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(other.Body.Span[16..]);
            if (offset < otherOffset + other.Body.Length - 20 && otherOffset < offset + length)
                throw new InvalidDataException("Overlapping NWT reliable fragment data.");
        }
        if (group.Fragments.Count + 1 == count && group.ReceivedBytes + length != total)
            throw new InvalidDataException("NWT reliable fragment data has gaps.");
        return group;
    }

    private IReadOnlyList<byte[]> Drain()
    {
        var payloads = new List<byte[]>();
        while (_incoming.TryGetValue(unchecked((ushort)(_incomingSequence + 1)), out var item))
        {
            if (item.Command.Number == 6)
            {
                var payload = item.Command.Body.Span[2..].ToArray();
                payloads.Add(payload);
                _incomingSequence++;
                _incoming.Remove(_incomingSequence);
                ReceiveReservedBytes -= payload.Length;
            }
            else
            {
                var start = BinaryPrimitives.ReadUInt16BigEndian(item.Command.Body.Span);
                var group = _groups[start];
                if (group.Fragments.Count != group.Count) break;
                var payload = new byte[group.Total];
                foreach (var fragment in group.Fragments.Values)
                {
                    var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(fragment.Body.Span[16..]);
                    fragment.Body.Span[20..].CopyTo(payload.AsSpan(offset));
                    _incoming.Remove(fragment.ReliableSequence);
                }
                payloads.Add(payload);
                _incomingSequence = unchecked((ushort)(start + group.Count - 1));
                _groups.Remove(start);
                ReceiveReservedBytes -= group.Total;
            }
        }
        return payloads.AsReadOnly();
    }

    private void CheckTime(long now)
    {
        if (now < _lastTime || now < 0 || now > long.MaxValue - LifetimeMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(now), "Use a nondecreasing monotonic millisecond clock.");
        if (IsFailed) throw new InvalidOperationException("NWT reliable channel has failed.");
        _lastTime = now;
        if (_outgoing.Any(item => !item.Acknowledged && now - item.Created >= LifetimeMilliseconds) ||
            _incoming.Values.Any(item => now - item.Created >= LifetimeMilliseconds))
            Fail("NWT reliable channel timed out with an unresolved sequence gap.");
    }

    public void Abort()
    {
        IsFailed = true;
        _outgoing.Clear();
        _sent.Clear();
        _incoming.Clear();
        _groups.Clear();
        SendBufferedBytes = SendInFlightBytes = ReceiveReservedBytes = 0;
    }

    private void Fail(string message)
    {
        Abort();
        throw new TimeoutException(message);
    }

    private static int Distance(ushort sequence, ushort previous) => unchecked((ushort)(sequence - previous));

    private sealed class Outbound(NwtEnetCommand command, int payloadBytes, long created)
    {
        public ushort Sequence { get; } = command.ReliableSequence;
        public NwtEnetCommand? Command { get; set; } = command;
        public int PayloadBytes { get; } = payloadBytes;
        public long Created { get; } = created;
        public long NextSend { get; set; } = created;
        public int Attempts { get; set; }
        public bool Acknowledged { get; set; }
        public HashSet<ushort> SentTimes { get; } = [];
    }

    private sealed record Inbound(NwtEnetCommand Command, long Created);

    private sealed class FragmentGroup(ushort start, int count, int total)
    {
        public ushort Start { get; } = start;
        public int Count { get; } = count;
        public int Total { get; } = total;
        public int ReceivedBytes { get; set; }
        public Dictionary<uint, NwtEnetCommand> Fragments { get; } = [];
    }
}

public sealed record NwtEnetDelivery(NwtEnetCommand Acknowledgement, IReadOnlyList<byte[]> Payloads);
