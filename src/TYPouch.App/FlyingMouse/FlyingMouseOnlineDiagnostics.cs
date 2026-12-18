using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Windows.Threading;
using TYPouch.App.Services;

namespace TYPouch.App.FlyingMouse;

internal enum FlyingMouseDiagnosticOperation { Start = 1, Collect, End, Clock }
internal enum FlyingMouseDiagnosticResult { Unavailable, Pending, Allowed, Denied, Busy, Expired }
internal sealed record FlyingMouseDiagnosticRequest(Guid Session, FlyingMouseDiagnosticOperation Operation, DateTimeOffset EndUtc = default);
internal sealed record FlyingMouseDiagnosticReply(Guid Session, FlyingMouseDiagnosticResult Result, DateTimeOffset ReceivedUtc,
    DateTimeOffset SentUtc = default, int RemainingSeconds = 0, FlyingMouseDiagnosticSnapshot? Snapshot = null);
internal sealed record FlyingMouseDiagnosticPeer(string Id, IPAddress Address, IPAddress LocalAddress, CancellationToken Closed, bool Host);
internal sealed record FlyingMouseDiagnosticReport(int Protocol, Guid Session, DateTimeOffset EndUtc, double? PeerClockOffsetMilliseconds,
    double? ClockUncertaintyMilliseconds, FlyingMouseDiagnosticSnapshot Local, FlyingMouseDiagnosticSnapshot? Peer);

internal sealed class FlyingMouseOnlineDiagnostics
{
    internal const int Protocol = 3;
    internal const string RequestKind = "diag-request", ReplyKind = "diag-reply";
    internal const string LatestReportName = "flying-mouse-online-latest.json";
    internal const int MaxResponseBytes = 48 * 1024;
    private const int PendingMs = 90_000, SessionMs = 600_000, CollectIntervalMs = 5000, PeerCollectIntervalMs = 3500;
    private readonly FlyingMouseController _controller;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _timer;
    private readonly Func<string, FlyingMouseDiagnosticPeer?> _findPeer;
    private readonly Func<FlyingMouseDiagnosticPeer, FlyingMouseDiagnosticRequest, CancellationToken,
        Task<(FlyingMouseDiagnosticReply Reply, double Offset, double Uncertainty)>> _exchange;
    private Session? _session;
    private Session? _closed;
    private FlyingMouseDiagnosticCapture? _capture;
    private bool _polling, _collecting;
    private long _nextPoll, _nextOffer, _nextCollect, _nextPeerCollect;
    private double? _clockOffset, _clockUncertainty;

    private sealed record Session(Guid Id, string Peer, bool Incoming, long Ends, FlyingMouseDiagnosticResult Result)
    {
        internal CancellationTokenSource Stop { get; } = new();
        internal long LastCollect { get; set; }
    }

    internal FlyingMouseOnlineDiagnostics(FlyingMouseController controller, Dispatcher ui,
        Func<string, FlyingMouseDiagnosticPeer?>? findPeer = null,
        Func<FlyingMouseDiagnosticPeer, FlyingMouseDiagnosticRequest, CancellationToken,
            Task<(FlyingMouseDiagnosticReply Reply, double Offset, double Uncertainty)>>? exchange = null)
    {
        _controller = controller;
        _ui = ui;
        _findPeer = findPeer ?? controller.GetDiagnosticPeer;
        _exchange = exchange ?? ExchangeAsync;
        _timer = new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, async (_, _) => await TickAsync(), ui);
        _timer.Stop();
    }

    internal string LogDirectory { get; set; } = "";

    internal event Action? Changed;
    internal FlyingMouseDiagnosticCapture? Capture => Volatile.Read(ref _capture);
    internal FlyingMouseDiagnosticReport? Report { get; private set; }
    internal string Status { get; private set; } = "";
    internal string? Peer => _session?.Peer;
    internal bool CanCollect => !_collecting && _session is { Result: FlyingMouseDiagnosticResult.Allowed } session && SecondsLeft(session) > 0 &&
        Environment.TickCount64 >= _nextCollect;
    internal int Remaining => _session is { Result: FlyingMouseDiagnosticResult.Allowed } session ? SecondsLeft(session) : 0;

    internal async Task StartAsync(string peer)
    {
        if (!_controller.Preferences.Host || _session is not null || _findPeer(peer) is not { Host: false }) return;
        _session = new(Guid.NewGuid(), peer, false, Environment.TickCount64 + PendingMs, FlyingMouseDiagnosticResult.Pending);
        Report = null;
        _clockOffset = _clockUncertainty = null;
        _nextPoll = _nextCollect = 0;
        _timer.Start();
        SetStatus("正在和从机开启联机调试模式。");
        await PollAsync(_session);
    }

    internal void Stop(bool notifyPeer)
    {
        if (_session is null) return;
        Close("联机诊断已结束。");
        if (notifyPeer && _closed is { } ended)
        {
            // Retry an explicit stop after the original connection recovers.
            _pendingEnd = ended with { Ends = Environment.TickCount64 + SessionMs };
            _timer.Start();
            _ = NotifyEndAsync(_pendingEnd);
        }
    }

    private Session? _pendingEnd;
    private bool _notifyingEnd;

    internal void Reset()
    {
        Stop(false);
        _pendingEnd = null;
        _closed = null;
        _timer.Stop();
    }

    internal void Forget(string peer)
    {
        if (Peer == peer) Close("配对已删除，联机诊断已结束。");
        if (_pendingEnd?.Peer == peer) _pendingEnd = null;
        if (_closed?.Peer == peer) _closed = null;
    }

    private void Close(string status, FlyingMouseDiagnosticResult result = FlyingMouseDiagnosticResult.Expired)
    {
        if (_session is { } session)
        {
            session.Stop.Cancel();
            _closed = session with { Result = result, Ends = Environment.TickCount64 + SessionMs };
        }
        _session = null;
        Volatile.Write(ref _capture, null);
        _controller.Diagnostics?.SetOnlineDebugMode(false);
        SetStatus(status);
    }

    private void StartCapture(Session session, int seconds)
    {
        _session = session with { Result = FlyingMouseDiagnosticResult.Allowed, Ends = Environment.TickCount64 + seconds * 1000L };
        Report = null;
        _nextCollect = Environment.TickCount64 + (session.Incoming ? 3000 : 0);
        _nextPeerCollect = 0;
        _controller.Diagnostics?.SetOnlineDebugMode(true);
        var capture = new FlyingMouseDiagnosticCapture();
        Volatile.Write(ref _capture, capture);
        var token = session.Stop.Token;
        _ = Task.Run(() => SampleAsync(capture, token));
        SetStatus("联机调试模式已开启，正在自动更新两端日志。");
    }

    private async Task SampleAsync(FlyingMouseDiagnosticCapture capture, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (!token.IsCancellationRequested)
        {
            capture.Sample(DateTimeOffset.UtcNow, Environment.TickCount64, _controller.ReadDiagnosticRoute());
            if (!await WaitSampleAsync(timer, token).ConfigureAwait(false)) break;
        }
    }

    private static async ValueTask<bool> WaitSampleAsync(PeriodicTimer timer, CancellationToken token)
    {
        try { return await timer.WaitForNextTickAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }

    private async Task TickAsync()
    {
        if (_session is { } session)
        {
            if (SecondsLeft(session) == 0) Close("联机诊断已到期。");
            else if (!session.Incoming && session.Result == FlyingMouseDiagnosticResult.Pending) await PollAsync(session);
            else if (CanCollect) await CollectAsync();
            Changed?.Invoke();
        }
        if (_pendingEnd is { } ended)
        {
            if (SecondsLeft(ended) == 0) _pendingEnd = null;
            else await NotifyEndAsync(ended);
        }
        if (_session is null && _pendingEnd is null) _timer.Stop();
    }

    private async Task PollAsync(Session session)
    {
        if (_polling || Environment.TickCount64 < _nextPoll || _findPeer(session.Peer) is not { } peer) return;
        _polling = true;
        _nextPoll = Environment.TickCount64 + 3000;
        try
        {
            var (reply, offset, uncertainty) = await _exchange(peer, new(session.Id, FlyingMouseDiagnosticOperation.Start), session.Stop.Token);
            if (!ReferenceEquals(_session, session)) return;
            switch (reply.Result)
            {
                case FlyingMouseDiagnosticResult.Allowed when reply.RemainingSeconds is > 0 and <= SessionMs / 1000:
                    _clockOffset = offset;
                    _clockUncertainty = uncertainty;
                    StartCapture(session, reply.RemainingSeconds);
                    break;
                case FlyingMouseDiagnosticResult.Denied:
                    Close("对端拒绝了联机诊断。");
                    break;
                case FlyingMouseDiagnosticResult.Expired:
                    Close("对端的诊断请求已结束。");
                    break;
                case FlyingMouseDiagnosticResult.Busy:
                    SetStatus("对端正在处理另一个诊断请求，稍后重试。");
                    break;
                case FlyingMouseDiagnosticResult.Pending:
                    SetStatus("等待从机开启联机调试模式。");
                    break;
            }
        }
        catch (Exception error) when (FlyingMouseController.Expected(error))
        {
            if (ReferenceEquals(_session, session)) SetStatus("暂时连不上对端诊断，正在重试。");
        }
        finally { _polling = false; }
    }

    internal async Task CollectAsync()
    {
        if (!CanCollect || _session is not { } session || Capture is not { } capture) return;
        _collecting = true;
        _nextCollect = Environment.TickCount64 + CollectIntervalMs;
        SetStatus("正在收集两端诊断。");
        try
        {
            if (_findPeer(session.Peer) is not { } peer) throw new IOException();
            if (_clockOffset is null)
            {
                var (clock, offset, uncertainty) = await _exchange(peer,
                    new(session.Id, FlyingMouseDiagnosticOperation.Clock), session.Stop.Token);
                if (!ReferenceEquals(_session, session)) return;
                if (clock.Result is FlyingMouseDiagnosticResult.Denied or FlyingMouseDiagnosticResult.Expired)
                {
                    Close("对端已结束联机调试模式。");
                    return;
                }
                if (clock.Result != FlyingMouseDiagnosticResult.Allowed)
                {
                    SetStatus("暂未同步两端时钟，将自动重试。");
                    return;
                }
                _clockOffset = offset;
                _clockUncertainty = uncertainty;
            }
            var end = DateTimeOffset.UtcNow;
            var usedOffset = _clockOffset.Value;
            var usedUncertainty = _clockUncertainty;
            var token = session.Stop.Token;
            var local = capture.Snapshot(end.AddSeconds(-FlyingMouseDiagnosticCapture.WindowSeconds), end, _controller.Preferences.Host);
            var (reply, nextOffset, nextUncertainty) = await _exchange(peer, new(session.Id, FlyingMouseDiagnosticOperation.Collect,
                end.AddMilliseconds(usedOffset)), token);
            if (!ReferenceEquals(_session, session)) return;
            if (reply.Result == FlyingMouseDiagnosticResult.Allowed && reply.Snapshot is { } snapshot)
            {
                session.LastCollect = Environment.TickCount64;
                _clockOffset = nextOffset;
                _clockUncertainty = nextUncertainty;
                var directory = LogDirectory;
                var logs = await OnlineDiagnosticLogs.ReadAsync(directory, token);
                if (!ReferenceEquals(_session, session)) return;
                var report = new FlyingMouseDiagnosticReport(Protocol, session.Id, end, usedOffset, usedUncertainty, local with { Logs = logs }, snapshot);
                if (directory.Length != 0) await Task.Run(() => SaveLatestReport(directory, report, token), token);
                if (!ReferenceEquals(_session, session)) return;
                Report = report;
                SetStatus($"两端日志已自动更新 · {end.ToLocalTime():HH:mm:ss}。");
            }
            else if (reply.Result is FlyingMouseDiagnosticResult.Denied or FlyingMouseDiagnosticResult.Expired)
                Close("对端已结束联机调试模式。");
            else
            {
                if (reply.Result == FlyingMouseDiagnosticResult.Unavailable) _clockOffset = null;
                SetStatus("本次两端日志暂未更新，将自动重试。");
            }
        }
        catch (Exception error) when (FlyingMouseController.Expected(error))
        {
            if (ReferenceEquals(_session, session)) SetStatus("暂未更新两端日志，将自动重试。");
        }
        finally { _collecting = false; Changed?.Invoke(); }
    }

    private static void SaveLatestReport(string directory, FlyingMouseDiagnosticReport report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        FlyingMouseIdentity.AtomicWrite(Path.Combine(directory, LatestReportName),
            JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    private async Task NotifyEndAsync(Session ended)
    {
        if (_notifyingEnd || _findPeer(ended.Peer) is not { } peer) return;
        _notifyingEnd = true;
        try
        {
            await _exchange(peer, new(ended.Id, FlyingMouseDiagnosticOperation.End), CancellationToken.None);
            if (ReferenceEquals(_pendingEnd, ended)) _pendingEnd = null;
        }
        catch (Exception error) when (FlyingMouseController.Expected(error)) { }
        finally { _notifyingEnd = false; }
    }

    private async Task<(FlyingMouseDiagnosticReply Reply, double Offset, double Uncertainty)> ExchangeAsync(
        FlyingMouseDiagnosticPeer peer, FlyingMouseDiagnosticRequest request, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, peer.Closed);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient(peer.Address.AddressFamily);
        socket.Client.Bind(new IPEndPoint(peer.LocalAddress, 0));
        var identity = _controller.Identity ?? throw new IOException();
        bool host = _controller.Preferences.Host;
        await socket.ConnectAsync(peer.Address, FlyingMouseDragCopy.DataPort, stop.Token).ConfigureAwait(false);
        using var channel = await FlyingMouseChannel.OpenDataAsync(socket, identity, host, false, stop.Token).ConfigureAwait(false);
        if (channel.PeerFingerprint != peer.Id || !channel.PeerAddress.Equals(peer.Address)) throw new AuthenticationException();
        var sent = DateTimeOffset.UtcNow;
        var start = Stopwatch.GetTimestamp();
        await channel.SendAsync(RequestKind, request, stop.Token).ConfigureAwait(false);
        var frame = await channel.ReceiveAsync(stop.Token).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var reply = frame.Kind == ReplyKind ? frame.Body.Deserialize<FlyingMouseDiagnosticReply>() : null;
        if (reply is null || reply.Session != request.Session || !Enum.IsDefined(reply.Result)) throw new InvalidDataException();
        if (reply.ReceivedUtc == default || reply.SentUtc < reply.ReceivedUtc ||
            (reply.SentUtc - reply.ReceivedUtc).TotalSeconds > 5)
            throw new InvalidDataException();
        if (reply.Snapshot is { } snapshot && !ValidSnapshot(snapshot, request.EndUtc))
            throw new InvalidDataException();
        double offset = ((reply.ReceivedUtc - sent).TotalMilliseconds + (reply.SentUtc - sent.Add(elapsed)).TotalMilliseconds) / 2;
        double uncertainty = Math.Max(0, (elapsed - (reply.SentUtc - reply.ReceivedUtc)).TotalMilliseconds / 2);
        return (reply, offset, uncertainty);
    }

    private static bool ValidSnapshot(FlyingMouseDiagnosticSnapshot snapshot, DateTimeOffset end) =>
        snapshot.Version is { Length: > 0 and <= 32 } && Version.TryParse(snapshot.Version, out _) &&
        snapshot.EndUtc == end && snapshot.EndUtc - snapshot.StartUtc == TimeSpan.FromSeconds(FlyingMouseDiagnosticCapture.WindowSeconds) &&
        OnlineDiagnosticLogs.IsValid(snapshot.Logs) &&
        snapshot.Samples is { Length: <= FlyingMouseDiagnosticCapture.WindowSeconds + 1 } &&
        snapshot.Samples.All(sample => sample is not null && sample.Route is not null &&
            sample.Utc >= snapshot.StartUtc && sample.Utc <= end);

    internal async Task ServeAsync(FlyingMouseChannel channel, FlyingMouseFrame frame, CancellationToken token)
    {
        var received = DateTimeOffset.UtcNow;
        var request = frame.Body.Deserialize<FlyingMouseDiagnosticRequest>();
        if (request is null || request.Session == Guid.Empty || !Enum.IsDefined(request.Operation)) return;
        var (reply, peerClosed, authority) = await _ui.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            var peer = _controller.GetDiagnosticPeer(channel.PeerFingerprint);
            if (peer is null || !peer.Address.Equals(channel.PeerAddress))
                throw new AuthenticationException();
            var response = Handle(peer, request, received);
            var sessionToken = response.Snapshot is not null && _session is { } session ? session.Stop.Token : default;
            return (response, peer.Closed, sessionToken);
        }, DispatcherPriority.Background, token);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, peerClosed, authority);
        stop.Token.ThrowIfCancellationRequested();
        if (reply.Snapshot is { } snapshot)
        {
            var logs = await OnlineDiagnosticLogs.ReadAsync(LogDirectory, stop.Token).ConfigureAwait(false);
            reply = reply with { Snapshot = snapshot with { Logs = logs } };
        }
        var payload = FitResponse(reply with { SentUtc = DateTimeOffset.UtcNow }, stop.Token);
        await channel.SendAsync(ReplyKind, payload, stop.Token).ConfigureAwait(false);
    }

    internal static JsonElement FitResponse(FlyingMouseDiagnosticReply reply, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
            if (bytes.Length <= MaxResponseBytes) return JsonSerializer.Deserialize<JsonElement>(bytes);
            if (reply.Snapshot is not { } snapshot) throw new InvalidDataException("诊断回复超过大小限制。");
            if (snapshot.Samples.Length > 0)
                snapshot = snapshot with { Samples = snapshot.Samples[1..], Truncated = true };
            else if (snapshot.Logs is { Length: > 0 } logs)
                snapshot = snapshot with { Logs = logs[..^1], Truncated = true };
            else throw new InvalidDataException("诊断回复超过大小限制。");
            reply = reply with { Snapshot = snapshot };
        }
    }

    internal FlyingMouseDiagnosticReply Handle(FlyingMouseDiagnosticPeer peer, FlyingMouseDiagnosticRequest request, DateTimeOffset received)
    {
        FlyingMouseDiagnosticReply Result(FlyingMouseDiagnosticResult result, int remaining = 0, FlyingMouseDiagnosticSnapshot? snapshot = null) =>
            new(request.Session, result, received, RemainingSeconds: remaining, Snapshot: snapshot);

        if (_session is { } expired && SecondsLeft(expired) == 0) Close("联机诊断已到期。");
        if (_closed is { } closed && closed.Peer == peer.Id && closed.Id == request.Session)
            return Result(closed.Result);
        var session = _session;
        bool matches = session?.Id == request.Session && session.Peer == peer.Id;
        if (request.Operation == FlyingMouseDiagnosticOperation.End)
        {
            if (matches) Close("对端已结束联机诊断。");
            return Result(FlyingMouseDiagnosticResult.Expired);
        }
        if (request.Operation is FlyingMouseDiagnosticOperation.Collect or FlyingMouseDiagnosticOperation.Clock)
        {
            if (!matches || session is not { Result: FlyingMouseDiagnosticResult.Allowed } || Capture is not { } capture)
                return Result(matches ? FlyingMouseDiagnosticResult.Busy : FlyingMouseDiagnosticResult.Denied);
            if (request.Operation == FlyingMouseDiagnosticOperation.Clock)
                return Result(FlyingMouseDiagnosticResult.Allowed, SecondsLeft(session));
            if (Environment.TickCount64 < _nextPeerCollect) return Result(FlyingMouseDiagnosticResult.Busy);
            _nextPeerCollect = Environment.TickCount64 + PeerCollectIntervalMs;
            if (request.EndUtc < received.AddMilliseconds(-SessionMs) || request.EndUtc > received.AddSeconds(10))
                return Result(FlyingMouseDiagnosticResult.Unavailable);
            session.LastCollect = Environment.TickCount64;
            return Result(FlyingMouseDiagnosticResult.Allowed, SecondsLeft(session),
                capture.Snapshot(request.EndUtc.AddSeconds(-FlyingMouseDiagnosticCapture.WindowSeconds), request.EndUtc, _controller.Preferences.Host));
        }
        if (!peer.Host || _controller.Preferences.Host) return Result(FlyingMouseDiagnosticResult.Denied);
        if (matches) return Result(session!.Result, SecondsLeft(session));
        if (session is not null || Environment.TickCount64 < _nextOffer) return Result(FlyingMouseDiagnosticResult.Busy);

        _nextOffer = Environment.TickCount64 + CollectIntervalMs;
        var incoming = new Session(request.Session, peer.Id, true, Environment.TickCount64 + SessionMs, FlyingMouseDiagnosticResult.Allowed);
        _clockOffset = _clockUncertainty = null;
        _timer.Start();
        StartCapture(incoming, SessionMs / 1000);
        return Result(FlyingMouseDiagnosticResult.Allowed, SessionMs / 1000);
    }

    private static int SecondsLeft(Session session) =>
        (int)Math.Max(0, (Math.Max(session.Ends, session.LastCollect == 0 ? 0 : session.LastCollect + SessionMs)
            - Environment.TickCount64 + 999) / 1000);

    private void SetStatus(string status) { Status = status; Changed?.Invoke(); }
}
