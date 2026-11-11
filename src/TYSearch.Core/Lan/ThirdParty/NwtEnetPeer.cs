using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace TYSearch.Core.Lan.ThirdParty;

public enum NwtEnetPeerState { Idle, Connecting, AwaitingAcknowledgement, Connected, Disconnecting, Closed, Failed }

// Serialize calls per peer. Sockets and application read/save receipts belong to the adapter.
public sealed class NwtEnetPeer
{
    private readonly IPEndPoint _remote;
    private readonly Dictionary<ushort, Control> _controls = [];
    private readonly Queue<NwtEnetCommand> _acknowledgements = [];
    private NwtEnetReliableChannel? _data;
    private byte[]? _connectBody;
    private uint _connectId;
    private ushort _controlSequence;
    private byte _incomingSession, _outgoingSession;
    private long _lastTime, _lastReceive, _lastSend;
    public ushort LocalPeerId { get; }
    public ushort RemotePeerId { get; private set; } = 0xfff;
    public int Mtu { get; private set; } = 1400;
    public int SendWindowBytes { get; private set; } = 65536;
    public NwtEnetPeerState State { get; private set; }
    public bool IsConnected => State == NwtEnetPeerState.Connected;

    public NwtEnetPeer(IPEndPoint remote, ushort localPeerId = 0)
    {
        if (remote is null || remote.AddressFamily != AddressFamily.InterNetwork || remote.Port is < 1 or > 65535)
            throw new ArgumentException("Expected an IPv4 NWT peer endpoint.", nameof(remote));
        if (localPeerId >= 0xfff) throw new ArgumentOutOfRangeException(nameof(localPeerId));
        _remote = new(remote.Address, remote.Port);
        LocalPeerId = localPeerId;
    }

    public void BeginConnect(uint connectId, long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        if (State != NwtEnetPeerState.Idle) throw new InvalidOperationException("NWT connection has already started.");
        _connectId = connectId;
        _lastReceive = nowMilliseconds;
        var body = new byte[44];
        BinaryPrimitives.WriteUInt16BigEndian(body, LocalPeerId);
        Write32(body, 4, (uint)Mtu);
        Write32(body, 8, 65536);
        Write32(body, 12, 1);
        Write32(body, 24, 5000);
        Write32(body, 28, 2);
        Write32(body, 32, 2);
        Write32(body, 36, connectId);
        _connectBody = body;
        State = NwtEnetPeerState.Connecting;
        AddControl(2, body, nowMilliseconds);
    }

    public void Queue(byte[] payload, long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        if (!IsConnected) throw new InvalidOperationException("NWT peer is not connected.");
        _data!.Queue(payload, nowMilliseconds);
    }

    public IReadOnlyList<byte[]> Receive(IPEndPoint source, byte[] datagram, long nowMilliseconds)
    {
        if (source is null || !_remote.Equals(source)) throw new InvalidDataException("NWT endpoint mismatch.");
        var packet = NwtEnetPacket.Parse(datagram);
        var isConnect = packet.PeerId == 0xfff && packet.Commands.Count == 1 && packet.Commands[0].Number == 2;
        if (!isConnect && (packet.PeerId != LocalPeerId ||
            (State != NwtEnetPeerState.Connecting && packet.SessionId != _incomingSession)))
            throw new InvalidDataException("NWT peer or session mismatch.");
        // Reject endpoint/session mismatches before advancing any timers or sequence state.
        CheckTime(nowMilliseconds);
        if (State == NwtEnetPeerState.Failed) throw new InvalidOperationException("NWT peer has failed.");
        if (isConnect)
        {
            AcceptConnect(packet.Commands[0], nowMilliseconds);
            _lastReceive = nowMilliseconds;
            return Array.Empty<byte[]>();
        }
        if (datagram.Length > Mtu) throw new InvalidDataException("NWT datagram exceeds the negotiated MTU.");
        var payloads = new List<byte[]>();
        foreach (var command in packet.Commands)
        {
            if (command.Number == 3)
            {
                AcceptVerify(command, packet.SessionId);
                Ack(command, packet.SentTime!.Value);
            }
            else if (command.Number == 1)
            {
                if (command.Channel == 255) AcceptControlAck(command);
                else if (IsConnected) _data!.Acknowledge(command, nowMilliseconds);
            }
            else if (command.Number == 4)
            {
                if (command.AcknowledgementRequested) Ack(command, packet.SentTime!.Value);
                Close(NwtEnetPeerState.Closed);
            }
            else if (IsConnected && command.Channel == 255 && command.Number is 5 or 10 or 11)
            {
                if (command.Number == 10)
                {
                    var bandwidth = Read32(command.Body.Span, 0);
                    var window = bandwidth == 0 ? 65536 : (int)Math.Clamp((long)bandwidth / 65536 * 4096, 4096, 65536);
                    _data!.SetSendWindow(Math.Min(SendWindowBytes, window));
                }
                Ack(command, packet.SentTime!.Value);
            }
            else if (IsConnected && command.Number is 6 or 8)
            {
                try
                {
                    var delivery = _data!.Receive(command, packet.SentTime!.Value, nowMilliseconds);
                    EnqueueAck(delivery.Acknowledgement);
                    payloads.AddRange(delivery.Payloads);
                }
                catch (TimeoutException) { Close(NwtEnetPeerState.Failed); throw; }
            }
            else if (State != NwtEnetPeerState.Closed)
                throw new InvalidDataException("Unexpected NWT command in this connection state.");
        }
        _lastReceive = nowMilliseconds;
        return payloads.AsReadOnly();
    }

    public IReadOnlyList<byte[]> Poll(long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        var datagrams = new List<byte[]>();
        while (_acknowledgements.Count > 0)
        {
            var commands = new List<NwtEnetCommand>();
            while (_acknowledgements.Count > 0 && commands.Count < NwtEnetPacket.MaximumCommands)
                commands.Add(_acknowledgements.Dequeue());
            datagrams.Add(NwtEnetPacket.Create(RemotePeerId, _outgoingSession, null, commands.ToArray()).Encode());
        }
        if (State is NwtEnetPeerState.Closed or NwtEnetPeerState.Failed) return datagrams.AsReadOnly();
        if (IsConnected && nowMilliseconds - _lastSend >= 5000 && !_controls.Values.Any(item => item.Command.Number == 5))
            AddControl(5, [], nowMilliseconds);
        foreach (var item in _controls.Values)
        {
            if (nowMilliseconds < item.NextSend) continue;
            if (item.Attempts >= 8 || nowMilliseconds - item.Created >= 30000) Timeout();
            item.Attempts++;
            item.SentTimes.Add(unchecked((ushort)nowMilliseconds));
            item.NextSend = nowMilliseconds + Math.Min(4000, 500 << Math.Min(item.Attempts - 1, 3));
            datagrams.Add(NwtEnetPacket.Create(RemotePeerId, _outgoingSession, unchecked((ushort)nowMilliseconds), [item.Command]).Encode());
        }
        if (IsConnected)
        {
            try
            {
                foreach (var command in _data!.Poll(nowMilliseconds))
                    datagrams.Add(NwtEnetPacket.Create(RemotePeerId, _outgoingSession, unchecked((ushort)nowMilliseconds), [command]).Encode());
            }
            catch (TimeoutException) { Close(NwtEnetPeerState.Failed); throw; }
        }
        if (datagrams.Count > 0) _lastSend = nowMilliseconds;
        return datagrams.AsReadOnly();
    }

    public void Disconnect(long nowMilliseconds)
    {
        CheckTime(nowMilliseconds);
        if (State is NwtEnetPeerState.Closed or NwtEnetPeerState.Failed or NwtEnetPeerState.Disconnecting) return;
        if (RemotePeerId == 0xfff) { Close(NwtEnetPeerState.Closed); return; }
        _data?.Abort();
        _controls.Clear();
        State = NwtEnetPeerState.Disconnecting;
        AddControl(4, new byte[4], nowMilliseconds);
    }

    private void AcceptConnect(NwtEnetCommand command, long now)
    {
        var body = command.Body.Span;
        ValidateNegotiation(body, false);
        if (command.ReliableSequence != 1) throw new InvalidDataException("Invalid NWT CONNECT sequence.");
        if (State != NwtEnetPeerState.Idle)
        {
            if (_connectBody is null || !body.SequenceEqual(_connectBody)) throw new InvalidDataException("Conflicting NWT CONNECT.");
            return;
        }
        _connectBody = body.ToArray();
        _connectId = Read32(body, 36);
        RemotePeerId = BinaryPrimitives.ReadUInt16BigEndian(body);
        _outgoingSession = NextSession(body[2]);
        _incomingSession = NextSession(body[3]);
        Mtu = Math.Min(1400, (int)Math.Clamp(Read32(body, 4), 576u, 4096u));
        SendWindowBytes = (int)Math.Clamp(Read32(body, 8), 4096u, 65536u);
        var incomingBandwidth = Read32(body, 16);
        if (incomingBandwidth != 0)
            SendWindowBytes = Math.Min(SendWindowBytes, (int)Math.Clamp((long)incomingBandwidth / 65536 * 4096, 4096, 65536));
        var verify = body[..40].ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(verify, LocalPeerId);
        verify[2] = _outgoingSession;
        verify[3] = _incomingSession;
        Write32(verify, 4, (uint)Mtu);
        Write32(verify, 8, Math.Clamp(Read32(body, 8), 4096u, 65536u));
        Write32(verify, 12, 1);
        Write32(verify, 16, 0);
        Write32(verify, 20, 0);
        State = NwtEnetPeerState.AwaitingAcknowledgement;
        AddControl(3, verify, now);
    }

    private void AcceptVerify(NwtEnetCommand command, byte sessionId)
    {
        var body = command.Body.Span;
        ValidateNegotiation(body, true);
        if (_connectBody is null || command.ReliableSequence != 1 || Read32(body, 36) != _connectId ||
            !body.Slice(24, 12).SequenceEqual(_connectBody.AsSpan(24, 12)) || sessionId != body[2])
            throw new InvalidDataException("NWT VERIFY token, throttle or session mismatch.");
        if (State == NwtEnetPeerState.Connected)
        {
            if (RemotePeerId != BinaryPrimitives.ReadUInt16BigEndian(body) || body[2] != _incomingSession || body[3] != _outgoingSession)
                throw new InvalidDataException("Conflicting repeated NWT VERIFY.");
            return;
        }
        if (State != NwtEnetPeerState.Connecting) throw new InvalidDataException("Unexpected NWT VERIFY.");
        RemotePeerId = BinaryPrimitives.ReadUInt16BigEndian(body);
        _incomingSession = body[2];
        _outgoingSession = body[3];
        Mtu = Math.Min(1400, (int)Math.Clamp(Read32(body, 4), 576u, 4096u));
        SendWindowBytes = (int)Math.Clamp(Read32(body, 8), 4096u, 65536u);
        _controls.Remove(1);
        Connected();
    }

    private void AcceptControlAck(NwtEnetCommand command)
    {
        var sequence = BinaryPrimitives.ReadUInt16BigEndian(command.Body.Span);
        var time = BinaryPrimitives.ReadUInt16BigEndian(command.Body.Span[2..]);
        if (!_controls.TryGetValue(sequence, out var item) || !item.SentTimes.Contains(time)) return;
        _controls.Remove(sequence);
        if (State == NwtEnetPeerState.AwaitingAcknowledgement && item.Command.Number == 3) Connected();
        else if (State == NwtEnetPeerState.Disconnecting && item.Command.Number == 4) Close(NwtEnetPeerState.Closed);
    }

    private void Connected()
    {
        _data = new(0, 0, 0, Mtu);
        _data.SetSendWindow(SendWindowBytes);
        State = NwtEnetPeerState.Connected;
    }

    private void AddControl(byte number, byte[] body, long now)
    {
        if (_controls.Count >= 32) throw new InvalidDataException("Too many pending NWT control commands.");
        var sequence = unchecked((ushort)(_controlSequence + 1));
        if (_controls.ContainsKey(sequence)) throw new InvalidDataException("NWT control sequence window is full.");
        _controlSequence = sequence;
        _controls.Add(sequence, new(NwtEnetCommand.Create((byte)(0x80 | number), 255, sequence, body), now));
    }

    private void Ack(NwtEnetCommand command, ushort sentTime) =>
        EnqueueAck(NwtEnetCommand.Acknowledge(command.Channel, command.ReliableSequence, sentTime));

    private void EnqueueAck(NwtEnetCommand acknowledgement)
    {
        if (_acknowledgements.Count >= 64) _acknowledgements.Dequeue();
        _acknowledgements.Enqueue(acknowledgement);
    }

    private static void ValidateNegotiation(ReadOnlySpan<byte> body, bool verify)
    {
        if (BinaryPrimitives.ReadUInt16BigEndian(body) >= 0xfff || Read32(body, 12) is < 1 or > 255 ||
            (body[2] > 3 && (verify || body[2] != 255)) ||
            (body[3] > 3 && (verify || body[3] != 255)))
            throw new InvalidDataException("Invalid NWT connection negotiation.");
    }

    private static byte NextSession(byte previous)
    {
        var next = ((previous == 255 ? 0 : previous) + 1) & 3;
        return (byte)(next == 0 ? 1 : next);
    }

    private void CheckTime(long now)
    {
        if (now < 0 || now < _lastTime || now > long.MaxValue - 30000) throw new ArgumentOutOfRangeException(nameof(now));
        _lastTime = now;
        if (State is not (NwtEnetPeerState.Idle or NwtEnetPeerState.Closed or NwtEnetPeerState.Failed) && now - _lastReceive >= 30000)
            Timeout();
    }

    private void Timeout()
    {
        Close(NwtEnetPeerState.Failed);
        throw new TimeoutException("NWT peer session timed out.");
    }

    private void Close(NwtEnetPeerState state)
    {
        _data?.Abort();
        _controls.Clear();
        State = state;
        if (state == NwtEnetPeerState.Failed) _acknowledgements.Clear();
    }

    private static uint Read32(ReadOnlySpan<byte> body, int offset) => BinaryPrimitives.ReadUInt32BigEndian(body[offset..]);
    private static void Write32(Span<byte> body, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(body[offset..], value);

    private sealed class Control(NwtEnetCommand command, long created)
    {
        public NwtEnetCommand Command { get; } = command;
        public long Created { get; } = created;
        public long NextSend { get; set; } = created;
        public int Attempts { get; set; }
        public HashSet<ushort> SentTimes { get; } = [];
    }
}
