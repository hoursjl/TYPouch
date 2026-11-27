using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Windows.Threading;
using TYPouch.App.Services;

namespace TYPouch.App.FlyingMouse;

internal enum FlyingMouseDiagnosticOperation { Start = 1, Collect, End }
internal enum FlyingMouseDiagnosticResult { Unavailable, Pending, Allowed, Denied, Busy, Expired }
internal sealed record FlyingMouseDiagnosticRequest(Guid Session, FlyingMouseDiagnosticOperation Operation, DateTimeOffset EndUtc = default);
internal sealed record FlyingMouseDiagnosticReply(Guid Session, FlyingMouseDiagnosticResult Result, DateTimeOffset ReceivedUtc,
    DateTimeOffset SentUtc = default, int RemainingSeconds = 0, FlyingMouseDiagnosticSnapshot? Snapshot = null);
internal sealed record FlyingMouseDiagnosticPeer(string Id, IPAddress Address, IPAddress LocalAddress, CancellationToken Closed);
internal sealed record FlyingMouseDiagnosticReport(int Protocol, Guid Session, DateTimeOffset EndUtc, double? PeerClockOffsetMilliseconds,
    double? ClockUncertaintyMilliseconds, FlyingMouseDiagnosticSnapshot Local, FlyingMouseDiagnosticSnapshot? Peer);

internal sealed class FlyingMouseOnlineDiagnostics
{
    internal const int Protocol = 2;
    internal const string RequestKind = "diag-request", ReplyKind = "diag-reply";
    internal const int MaxResponseBytes = 48 * 1024;
    private const int PendingMs = 90_000, SessionMs = 600_000, CollectIntervalMs = 5000;
    private readonly FlyingMouseController _controller;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _timer;
    private Session? _session;
    private Session? _closed;
    private FlyingMouseDiagnosticCapture? _capture;
    private bool _polling, _collecting;
    private long _nextPoll, _nextOffer, _nextCollect;
    private DateTimeOffset? _wanted;
    private double? _clockOffset, _clockUncertainty;

    private sealed record Session(Guid Id, string Peer, bool Incoming, long Ends, FlyingMouseDiagnosticResult Result)
    {
        internal CancellationTokenSource Stop { get; } = new();
    }

    internal FlyingMouseOnlineDiagnostics(FlyingMouseController controller, Dispatcher ui)
    {
        _controller = controller;
        _ui = ui;
        _timer = new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, async (_, _) => await TickAsync(), ui);
        _timer.Stop();
    }

    internal string LogDirectory { get; set; } = "";

    internal event Action? Changed;
    internal event Action<string>? ConfirmationRequested;
    internal FlyingMouseDiagnosticCapture? Capture => Volatile.Read(ref _capture);
    internal FlyingMouseDiagnosticReport? Report { get; private set; }
    internal string Status { get; private set; } = "";
    internal string? Peer => _session?.Peer;
    internal bool IsIncoming => _session?.Incoming == true;
    internal bool NeedsConsent => _session is { Incoming: true, Result: FlyingMouseDiagnosticResult.Pending };
    internal bool CanCollect => !_collecting && _session is { Incoming: false, Result: FlyingMouseDiagnosticResult.Allowed } &&
        Environment.TickCount64 >= _nextCollect;
    internal int Remaining => _session is { Result: FlyingMouseDiagnosticResult.Allowed } session ? SecondsLeft(session) : 0;

    internal async Task StartAsync(string peer)
    {
        if (_session is not null || _controller.GetDiagnosticPeer(peer) is null) return;
        _session = new(Guid.NewGuid(), peer, false, Environment.TickCount64 + PendingMs, FlyingMouseDiagnosticResult.Pending);
        Report = null;
        _wanted = null;
        _clockOffset = _clockUncertainty = null;
        _nextPoll = _nextCollect = 0;
        _timer.Start();
        SetStatus("等待对端在「设置 → 常规 → 联机诊断」确认。");
        await PollAsync(_session);
    }

    internal void Confirm(bool allow)
    {
        if (!NeedsConsent || _session is not { } session || SecondsLeft(session) == 0) return;
        if (allow) StartCapture(session, SessionMs / 1000);
        else Close("已拒绝联机诊断。", FlyingMouseDiagnosticResult.Denied);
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
        SetStatus(status);
    }

    private void StartCapture(Session session, int seconds)
    {
        _session = session with { Result = FlyingMouseDiagnosticResult.Allowed, Ends = Environment.TickCount64 + seconds * 1000L };
        var capture = new FlyingMouseDiagnosticCapture();
        Volatile.Write(ref _capture, capture);
        var token = session.Stop.Token;
        _ = Task.Run(() => SampleAsync(capture, token));
        SetStatus(session.Incoming ? "正在采样。可在发起端收集两端记录。" : "正在采样。复现问题后点击「收集两端诊断」。");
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
        if (_polling || Environment.TickCount64 < _nextPoll || _controller.GetDiagnosticPeer(session.Peer) is not { } peer) return;
        _polling = true;
        _nextPoll = Environment.TickCount64 + 3000;
        try
        {
            var (reply, offset, uncertainty) = await ExchangeAsync(peer, new(session.Id, FlyingMouseDiagnosticOperation.Start), session.Stop.Token);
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
                    SetStatus("等待对端确认。");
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
            if (_wanted is null)
            {
                var endUtc = DateTimeOffset.UtcNow;
                var local = capture.Snapshot(endUtc.AddSeconds(-FlyingMouseDiagnosticCapture.WindowSeconds), endUtc, _controller.Preferences.Host);
                var logs = await OnlineDiagnosticLogs.ReadAsync(LogDirectory, session.Stop.Token).ConfigureAwait(true);
                if (!ReferenceEquals(_session, session)) return;
                _wanted = endUtc;
                Report = new(Protocol, session.Id, endUtc, _clockOffset, _clockUncertainty, local with { Logs = logs }, null);
            }
            DateTimeOffset end = _wanted.Value;
            if (_controller.GetDiagnosticPeer(session.Peer) is not { } peer) throw new IOException();
            var (reply, _, _) = await ExchangeAsync(peer, new(session.Id, FlyingMouseDiagnosticOperation.Collect,
                end.AddMilliseconds(_clockOffset ?? 0)), session.Stop.Token);
            if (!ReferenceEquals(_session, session)) return;
            if (reply.Result == FlyingMouseDiagnosticResult.Allowed && reply.Snapshot is { } snapshot)
            {
                Report = Report! with { Peer = snapshot };
                _wanted = null;
                SetStatus($"已收集两端诊断 · 本机 {Report.Local.Samples.Length} 秒，对端 {snapshot.Samples.Length} 秒。");
            }
            else if (reply.Result is FlyingMouseDiagnosticResult.Denied or FlyingMouseDiagnosticResult.Expired)
                Close("对端已结束诊断。本机记录仍可保存。");
            else if (reply.Result == FlyingMouseDiagnosticResult.Unavailable)
            {
                _wanted = null;
                SetStatus("对端无法补取原时间段。本机记录仍可保存。可重新收集当前记录。");
            }
            else SetStatus("已保留本机记录，对端暂忙，可重试收集同一时间段。");
        }
        catch (Exception error) when (FlyingMouseController.Expected(error))
        {
            if (ReferenceEquals(_session, session)) SetStatus("已保留本机记录。配对设备重连后可补取同一时间段。");
        }
        finally { _collecting = false; Changed?.Invoke(); }
    }

    private async Task NotifyEndAsync(Session ended)
    {
        if (_notifyingEnd || _controller.GetDiagnosticPeer(ended.Peer) is not { } peer) return;
        _notifyingEnd = true;
        try
        {
            await ExchangeAsync(peer, new(ended.Id, FlyingMouseDiagnosticOperation.End), CancellationToken.None);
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
            var response = Handle(peer.Id, request, received);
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

    internal FlyingMouseDiagnosticReply Handle(string peer, FlyingMouseDiagnosticRequest request, DateTimeOffset received)
    {
        FlyingMouseDiagnosticReply Result(FlyingMouseDiagnosticResult result, int remaining = 0, FlyingMouseDiagnosticSnapshot? snapshot = null) =>
            new(request.Session, result, received, RemainingSeconds: remaining, Snapshot: snapshot);

        if (_session is { } expired && SecondsLeft(expired) == 0) Close("联机诊断已到期。");
        if (_closed is { } closed && closed.Peer == peer && closed.Id == request.Session)
            return Result(closed.Result);
        var session = _session;
        bool matches = session?.Id == request.Session && session.Peer == peer;
        if (request.Operation == FlyingMouseDiagnosticOperation.End)
        {
            if (matches) Close("对端已结束联机诊断。");
            return Result(FlyingMouseDiagnosticResult.Expired);
        }
        if (request.Operation == FlyingMouseDiagnosticOperation.Collect)
        {
            if (!matches || session is not { Incoming: true, Result: FlyingMouseDiagnosticResult.Allowed } || Capture is not { } capture)
                return Result(FlyingMouseDiagnosticResult.Denied);
            if (Environment.TickCount64 < _nextCollect) return Result(FlyingMouseDiagnosticResult.Busy);
            _nextCollect = Environment.TickCount64 + CollectIntervalMs;
            if (request.EndUtc < received.AddMilliseconds(-SessionMs) || request.EndUtc > received.AddSeconds(10))
                return Result(FlyingMouseDiagnosticResult.Unavailable);
            return Result(FlyingMouseDiagnosticResult.Allowed, SecondsLeft(session),
                capture.Snapshot(request.EndUtc.AddSeconds(-FlyingMouseDiagnosticCapture.WindowSeconds), request.EndUtc, _controller.Preferences.Host));
        }
        if (matches) return Result(session!.Result, SecondsLeft(session));
        if (session is not null || Environment.TickCount64 < _nextOffer) return Result(FlyingMouseDiagnosticResult.Busy);

        _nextOffer = Environment.TickCount64 + CollectIntervalMs;
        _nextCollect = 0;
        _session = new(request.Session, peer, true, Environment.TickCount64 + PendingMs, FlyingMouseDiagnosticResult.Pending);
        _timer.Start();
        SetStatus($"{_controller.DeviceName(peer)} 请求联机诊断。");
        ConfirmationRequested?.Invoke(peer);
        return Result(FlyingMouseDiagnosticResult.Pending);
    }

    private static int SecondsLeft(Session session) =>
        (int)Math.Max(0, (session.Ends - Environment.TickCount64 + 999) / 1000);

    private void SetStatus(string status) { Status = status; Changed?.Invoke(); }
}
