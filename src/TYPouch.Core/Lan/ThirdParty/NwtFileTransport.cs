using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace TYPouch.Core.Lan.ThirdParty;

public sealed partial class NwtAdapter
{
    private sealed class OutgoingFile(Session session, LanPeer peer, string id, TransferManifest manifest, ulong taskId, ulong fileId, string password, CancellationTokenSource cancellation)
    {
        public Session Session { get; } = session;
        public LanPeer Peer { get; } = peer;
        public string Id { get; } = id;
        public TransferManifest Manifest { get; } = manifest;
        public ulong TaskId { get; } = taskId;
        public ulong FileId { get; } = fileId;
        public string Password { get; } = password;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Serving;
        public bool DownloadStarted;
        public long BytesSent;
        public long BytesReceived = -1;
    }
    private sealed class IncomingFile(Session session, string id, ulong taskId, CancellationTokenSource cancellation)
    {
        public Session Session { get; } = session;
        public string Id { get; } = id;
        public ulong TaskId { get; } = taskId;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public TaskCompletionSource<string> AutomaticRoot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ReceiveDecision?>? Choice;
        public bool DecisionTaken;
        public string? RemoteState;
        public bool Committing;
    }
    private readonly ConcurrentDictionary<ulong, OutgoingFile> _outgoingFiles = new();
    private readonly ConcurrentDictionary<string, IncomingFile> _incomingFiles = new();
    private readonly HashSet<string> _fileHistory = [];
    private readonly SemaphoreSlim _tcpSlots = new(8);
    private TcpListener? _fileListener;
    private Task? _fileLoop;
    private string? _activeReceiveRoot;
    public Func<TransferOffer, CancellationToken, Task<ReceiveDecision?>>? AcceptOffer { get; set; }
    public Func<TransferProgress, Task>? OnTransferCompleted { get; set; }
    public event Action<TransferProgress>? Progress;

    public void ConfigureActiveReceive(string? directory)
    {
        var root = directory is null ? null : Path.GetFullPath(directory);
        lock (_gate)
        {
            var permissionChanged = (_activeReceiveRoot is null) != (root is null);
            _activeReceiveRoot = root;
            if (!permissionChanged) return;
            var profile = ProfileInfo("X_CHANGE_INFO");
            profile.SetAttributeValue("docver", 1);
            foreach (var session in _sessions.Values.Where(s => s.ProfileSent && s.Peer.IsConnected))
                TryQueue(session, 0x3eb, profile);
        }
    }

    private void StartFileListener()
    {
        var listener = new TcpListener(_address, FilePort);
        listener.Server.ExclusiveAddressUse = true;
        listener.Start(8); _fileListener = listener;
        _fileLoop = AcceptDownloadsAsync(listener, _lifetime.Token);
    }

    public async Task<string> SendFilesAsync(LanPeer peer, TransferManifest manifest, string id, CancellationToken token = default)
    {
        if (manifest.Entries.Count != 1 || manifest.Entries[0].IsDirectory || manifest.Entries[0].RelativePath.Contains('/'))
            throw new InvalidOperationException("内网通目前支持普通文件，请分开发送；目录协议尚未适配。");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        cancellation.CancelAfter(TimeSpan.FromMinutes(10));
        OutgoingFile offer;
        lock (_gate)
        {
            if (_outgoingFiles.Count >= 8) throw new InvalidOperationException("内网通文件任务已达8个，请等待后重试。");
            var session = Route(peer); var taskId = NextNumber();
            // The official online UI drops PWD. Bind an unpredictable file capability to the active peer instead.
            ulong fileId;
            do { fileId = BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8)) & long.MaxValue; }
            while (fileId == 0 || _outgoingFiles.Values.Any(o => o.FileId == fileId));
            offer = new(session, peer, id, manifest, taskId, fileId, "", cancellation);
            _outgoingFiles[taskId] = offer;
            try
            {
                Queue(session, 0x3f1, Xml("X_SEND_FILE", ("TASK_ID", taskId), ("FILE_ID", fileId), ("NAME", manifest.Entries[0].RelativePath),
                    ("PWD", offer.Password), ("SIZE", manifest.TotalBytes), ("LAST_MODIFY", 0), ("OFFLINE", 0)));
            }
            catch { _outgoingFiles.TryRemove(taskId, out _); throw; }
        }
        try
        {
            Report(offer, 0, "Waiting");
            var result = await offer.Result.Task.WaitAsync(cancellation.Token);
            Report(offer, result == "Completed" ? offer.Manifest.TotalBytes : offer.BytesSent, result); return result;
        }
        catch (TransferRejectedException) { Report(offer, 0, "Rejected"); throw; }
        catch (OperationCanceledException)
        {
            TryQueue(offer.Session, 0x3f2, Xml("X_OPERATE_SEND_FILE", ("TASK_ID", offer.TaskId), ("OP", 1)));
            Report(offer, offer.BytesSent, "SenderCanceled"); throw;
        }
        catch { Report(offer, offer.BytesSent, "Unknown"); throw; }
        finally { _outgoingFiles.TryRemove(offer.TaskId, out _); cancellation.Cancel(); }
    }

    public bool CancelTransfer(string id)
    {
        lock (_gate)
        {
            var incoming = _incomingFiles.GetValueOrDefault(id);
            if (incoming is not null)
            {
                if (incoming.Committing) return false;
                incoming.RemoteState = "ReceiverCanceled";
                TryQueue(incoming.Session, 0x3f3, Xml("X_OPERATE_RECV_FILE", ("TASK_ID", incoming.TaskId), ("OP", 4)));
                incoming.Cancellation.Cancel();
            }
            foreach (var offer in _outgoingFiles.Values.Where(o => o.Id == id)) offer.Cancellation.Cancel();
            return true;
        }
    }

    private void ReceiveFileControl(Session session, NwtXmlPacket packet)
    {
        var taskId = packet.GetUInt64("TASK_ID");
        if (packet.Operation == 0x3f2)
        {
            var id = session.Tag + ":" + taskId.ToString(CultureInfo.InvariantCulture);
            if (!_incomingFiles.TryGetValue(id, out var incoming) || !ReferenceEquals(incoming.Session, session)) return;
            switch (packet.GetUInt64("OP"))
            {
                case 1 when !incoming.Committing:
                    incoming.RemoteState = "SenderCanceled";
                    incoming.Cancellation.Cancel();
                    break;
                case 2 when _activeReceiveRoot is { } root && !incoming.DecisionTaken &&
                            !incoming.Cancellation.IsCancellationRequested && incoming.Choice?.IsCompleted != true:
                    incoming.AutomaticRoot.TrySetResult(root);
                    break;
            }
            return;
        }
        if (!_outgoingFiles.TryGetValue(taskId, out var offer) || !ReferenceEquals(offer.Session, session)) return;
        if (packet.Operation == 0x3f3)
        {
            switch (packet.GetUInt64("OP"))
            {
                case 1: offer.Result.TrySetException(new IOException("对方文件接收异常中断。")); break;
                case 2: Report(offer, 0, "Accepted"); break;
                case 3: offer.Result.TrySetException(new TransferRejectedException()); break;
                case 4: offer.Result.TrySetResult("ReceiverCanceled"); break;
            }
        }
        else
        {
            var total = packet.GetUInt64("TOTAL_SIZE"); var received = packet.GetUInt64("RECVD_SIZE");
            if (total != (ulong)offer.Manifest.TotalBytes || received > total || (long)received < offer.BytesReceived) throw new InvalidDataException("NWT receiver progress does not match its invitation.");
            offer.BytesReceived = (long)received;
            CompleteOutgoing(offer);
        }
    }

    private static void CompleteOutgoing(OutgoingFile offer)
    {
        // Require both the registered TCP download and the matching receiver business progress.
        if (offer.DownloadStarted && Interlocked.Read(ref offer.BytesSent) == offer.Manifest.TotalBytes && offer.BytesReceived == offer.Manifest.TotalBytes)
            offer.Result.TrySetResult("Completed");
    }

    private async Task AcceptDownloadsAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _tcpSlots.WaitAsync(token);
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(token); }
                catch { _tcpSlots.Release(); throw; }
                if (!RunHandler(async () => { try { await ServeDownloadAsync(client, token); } finally { _tcpSlots.Release(); } }))
                { client.Dispose(); _tcpSlots.Release(); }
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeDownloadAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            System.Diagnostics.Trace.WriteLine($"NWT TCP request connected source={client.Client.RemoteEndPoint}");
            idle.CancelAfter(TimeSpan.FromSeconds(15));
            var stream = client.GetStream(); var request = await NwtTransferPacket.ReadAsync(stream, idle.Token);
            System.Diagnostics.Trace.WriteLine($"NWT TCP request operation={request.Operation}");
            var offer = _outgoingFiles.Values.FirstOrDefault(o => o.FileId == request.FileId);
            System.Diagnostics.Trace.WriteLine($"NWT TCP match registered={offer is not null} endpoint={offer?.Peer.Address == ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString()} firstLength={request.Password.Length} secondLength={request.SecondaryText.Length} firstPassword={request.Password == offer?.Password} secondPassword={request.SecondaryText == offer?.Password} firstSender={request.Password == _user} firstReceiver={request.Password == offer?.Peer.User} secondSender={request.SecondaryText == _user} secondReceiver={request.SecondaryText == offer?.Peer.User}");
            if (request.Operation != 1 || offer is null || offer.Peer.Address != ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString() ||
                !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.Unicode.GetBytes(offer.Password), System.Text.Encoding.Unicode.GetBytes(request.Password)))
                throw new InvalidDataException("NWT file request does not match an active invitation.");
            if (Interlocked.CompareExchange(ref offer.Serving, 1, 0) != 0) throw new InvalidDataException("NWT file is already being downloaded.");
            using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token, offer.Cancellation.Token);
            transfer.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                var entry = offer.Manifest.Entries[0]; var path = entry.SourcePath ?? throw new InvalidDataException("Source file is unavailable.");
                SafePaths.CheckExistingAncestors(path);
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (input.Length != entry.Length || (entry.ModifiedUtc is { } modified && File.GetLastWriteTimeUtc(path) != modified.UtcDateTime)) throw new InvalidDataException("发送前原文件已修改，请重新发送。");
                await stream.WriteAsync(NwtTransferPacket.Reply(offer.FileId, (ulong)entry.Length, 0).Encode(), transfer.Token);
                var start = await NwtTransferPacket.ReadAsync(stream, transfer.Token);
                if (start.Operation != 3 || start.FileId != offer.FileId || start.Offset != 0) throw new InvalidDataException("NWT download start does not match the invitation.");
                offer.Cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                lock (_gate) offer.DownloadStarted = true;
                var buffer = new byte[32768]; long bytes = 0, lastReport = Environment.TickCount64;
                Report(offer, 0, "Accepted");
                while (bytes < entry.Length)
                {
                    transfer.CancelAfter(TimeSpan.FromSeconds(60));
                    var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, entry.Length - bytes)), transfer.Token);
                    if (count == 0) throw new EndOfStreamException("Source file ended prematurely.");
                    await stream.WriteAsync(NwtTransferPacket.Data(offer.FileId, (ulong)entry.Length, (ulong)bytes, buffer.AsSpan(0, count).ToArray()).Encode(), transfer.Token);
                    bytes += count; Interlocked.Exchange(ref offer.BytesSent, bytes);
                    if (bytes == entry.Length || Environment.TickCount64 - lastReport >= 100) { Report(offer, bytes, "Transferring"); lastReport = Environment.TickCount64; }
                }
                lock (_gate) CompleteOutgoing(offer);
                // A completed socket write alone is not a receiver save confirmation.
                if (!offer.Result.Task.IsCompleted)
                {
                    Report(offer, bytes, "AwaitingReceipt");
                    await offer.Result.Task.WaitAsync(TimeSpan.FromSeconds(30), transfer.Token);
                }
            }
            catch (Exception ex) { offer.Result.TrySetException(ex); throw; }
            finally { Interlocked.Exchange(ref offer.Serving, 0); }
        }
    }

    private void ReceiveFileOffer(Session session, NwtXmlPacket packet)
    {
        var taskId = packet.GetUInt64("TASK_ID"); var fileId = packet.GetUInt64("FILE_ID"); var size = packet.GetUInt64("SIZE");
        var name = packet.GetText("NAME"); var password = packet.GetText("PWD");
        System.Diagnostics.Trace.WriteLine($"NWT file invitation name={System.Text.Json.JsonSerializer.Serialize(name)} offline={packet.GetUInt64("OFFLINE")} bytes={size}");
        if (name.Length > 32767) throw new InvalidDataException("NWT file invitation path is too long.");
        // Official NAME includes the sender's full Windows path. Never use its directories.
        name = name[(Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/')) + 1)..];
        SafePaths.ValidateName(name);
        if (size > TransferManifest.MaximumTotalBytes || password.Length > 49 || password.Contains('\0') || packet.GetUInt64("OFFLINE") != 0)
            throw new InvalidDataException("Unsupported NWT file invitation.");
        var id = session.Tag + ":" + taskId.ToString(CultureInfo.InvariantCulture);
        if (_fileHistory.Contains(id)) return;
        if (_fileHistory.Count >= 2000 || _incomingFiles.Count >= 8) { TryQueue(session, 0x3f3, Xml("X_OPERATE_RECV_FILE", ("TASK_ID", taskId), ("OP", 3))); return; }
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); cancellation.CancelAfter(TimeSpan.FromMinutes(10));
        var incoming = new IncomingFile(session, id, taskId, cancellation);
        _fileHistory.Add(id); _incomingFiles[id] = incoming;
        if (!RunHandler(() => ReceiveFileAsync(incoming, fileId, password, new([new(name, (long)size, false)]))))
        { _incomingFiles.TryRemove(id, out _); _fileHistory.Remove(id); cancellation.Dispose(); TryQueue(session, 0x3f3, Xml("X_OPERATE_RECV_FILE", ("TASK_ID", taskId), ("OP", 3))); }
    }

    private async Task<ReceiveDecision?> DecideReceiveAsync(IncomingFile incoming, LanPeer peer, TransferManifest manifest, CancellationToken token)
    {
        using var choiceLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<ReceiveDecision?> choice;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (incoming.AutomaticRoot.Task.IsCompletedSuccessfully)
            {
                incoming.DecisionTaken = true;
                return new(SafePaths.SenderDirectory(incoming.AutomaticRoot.Task.Result, peer));
            }
            choice = AcceptOffer?.Invoke(new(incoming.Id, peer, manifest, false), choiceLifetime.Token)
                ?? Task.FromResult<ReceiveDecision?>(null);
            incoming.Choice = choice;
        }
        try
        {
            await Task.WhenAny(choice, incoming.AutomaticRoot.Task).WaitAsync(token);
            lock (_gate) incoming.DecisionTaken = true;
            if (incoming.AutomaticRoot.Task.IsCompletedSuccessfully)
                return new(SafePaths.SenderDirectory(incoming.AutomaticRoot.Task.Result, peer));
            return await choice;
        }
        finally
        {
            choiceLifetime.Cancel();
            // Observe a fault if the invitation handler finishes after the automatic decision.
            _ = choice.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task ReceiveFileAsync(IncomingFile incoming, ulong fileId, string password, TransferManifest manifest)
    {
        var peer = incoming.Session.Identity!; var token = incoming.Cancellation.Token;
        string? staging = null; long bytes = 0; var published = false;
        bool Forced() => incoming.AutomaticRoot.Task.IsCompletedSuccessfully;
        void ReportIncoming(long transferred, string state, string? saved = null, double? bytesPerSecond = null)
            => Report(peer, incoming.Id, true, manifest, transferred, state, saved, Forced(), bytesPerSecond);
        try
        {
            ReportIncoming(0, "Waiting");
            var decision = await DecideReceiveAsync(incoming, peer, manifest, token);
            token.ThrowIfCancellationRequested();
            if (decision is null || decision.Skip)
            {
                TryQueue(incoming.Session, 0x3f3, Xml("X_OPERATE_RECV_FILE", ("TASK_ID", incoming.TaskId), ("OP", 3)));
                ReportIncoming(0, decision?.Skip == true ? "Skipped" : "Rejected"); return;
            }
            if (decision.SingleFileName is not null) SafePaths.ValidateName(decision.SingleFileName);
            incoming.Cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
            var destination = Path.GetFullPath(decision.Directory);
            SafePaths.CheckExistingAncestors(destination); Directory.CreateDirectory(destination); SafePaths.CheckExistingAncestors(destination);
            staging = Path.Combine(destination, ".typouch-part-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
            TryQueue(incoming.Session, 0x3f3, Xml("X_OPERATE_RECV_FILE", ("TASK_ID", incoming.TaskId), ("OP", 2)));
            ReportIncoming(0, "Accepted");
            using var client = new TcpClient(new IPEndPoint(_address, 0));
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(IPAddress.Parse(peer.Address), peer.Port, idle.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(NwtTransferPacket.Request(fileId, password, "").Encode(), idle.Token);
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            var reply = await NwtTransferPacket.ReadAsync(stream, idle.Token);
            if (reply.Operation != 2 || reply.FileId != fileId || reply.TotalBytes != (ulong)manifest.TotalBytes) throw new InvalidDataException("NWT file reply does not match the invitation.");
            await stream.WriteAsync(NwtTransferPacket.Start(fileId, 0).Encode(), idle.Token);
            var path = SafePaths.Under(staging, decision.SingleFileName ?? manifest.Entries[0].RelativePath);
            await using (var output = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 128 * 1024, PreallocationSize = manifest.TotalBytes }))
            {
                var lastReport = Environment.TickCount64;
                long lastReportedBytes = 0;
                double bytesPerSecond = 0;
                while (bytes < manifest.TotalBytes)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    var data = await NwtTransferPacket.ReadAsync(stream, idle.Token);
                    if (data.Operation != 4 || data.FileId != fileId || data.TotalBytes != (ulong)manifest.TotalBytes || data.Offset != (ulong)bytes || data.Payload.Length == 0) throw new InvalidDataException("NWT file data is not contiguous or does not match its invitation.");
                    await output.WriteAsync(data.Payload, idle.Token); bytes += data.Payload.Length;
                    var now = Environment.TickCount64;
                    var elapsed = now - lastReport;
                    if (elapsed >= 200 || bytes == manifest.TotalBytes)
                    {
                        // Measure bytes written between samples with a monotonic clock.
                        if (elapsed >= 200 || lastReportedBytes == 0)
                            bytesPerSecond = (bytes - lastReportedBytes) * 1000d / Math.Max(1, elapsed);
                        ReportIncoming(bytes, "Transferring", bytesPerSecond: bytesPerSecond);
                        lastReport = now;
                        lastReportedBytes = bytes;
                        // Hold the final count until publish and the journal callback both succeed.
                        if (bytes < manifest.TotalBytes)
                            SendProgress(incoming, manifest, bytes, NwtSpeedText(bytesPerSecond, manifest.TotalBytes - bytes));
                    }
                }
                await output.FlushAsync(token); output.Flush(true);
            }
            lock (_gate) { token.ThrowIfCancellationRequested(); incoming.Committing = true; }
            var saved = await LanNode.PublishAsync(staging, destination, manifest, decision.SingleFileName, token, decision); staging = null; published = true;
            var complete = new TransferProgress(incoming.Id, peer.Id, true, bytes, manifest.TotalBytes, manifest.Entries[0].RelativePath, bytes, manifest.TotalBytes, "Completed", saved, Forced());
            if (OnTransferCompleted is not null) await OnTransferCompleted(complete).WaitAsync(TimeSpan.FromSeconds(20), token);
            ReportIncoming(bytes, "Completed", saved);
            SendProgress(incoming, manifest, bytes);
        }
        catch (Exception ex) when (ProtocolFailure(ex) || ex is UnauthorizedAccessException)
        {
            if (!published) TryQueue(incoming.Session, 0x3f3, Xml("X_OPERATE_RECV_FILE", ("TASK_ID", incoming.TaskId), ("OP", token.IsCancellationRequested ? 4 : 1)));
            ReportIncoming(bytes, published ? "Unknown" : incoming.RemoteState ?? (token.IsCancellationRequested ? "Canceled" : "Failed"));
            if (!token.IsCancellationRequested) Error?.Invoke(ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                _incomingFiles.TryRemove(incoming.Id, out _);
                incoming.Cancellation.Dispose();
            }
            if (staging is not null) try { SafePaths.CheckExistingAncestors(staging); Directory.Delete(staging, true); } catch (IOException) { }
        }
    }

    private void SendProgress(IncomingFile incoming, TransferManifest manifest, long bytes, string speed = "0") => TryQueue(incoming.Session, 0x3f4,
        Xml("X_PROGRESS_RECV_FILE", ("TASK_ID", incoming.TaskId), ("TOTAL_SIZE", manifest.TotalBytes), ("RECVD_SIZE", bytes), ("SPEED", speed)));

    // NWT displays SPEED as UTF-8 text containing the rate and the remaining time.
    private static string NwtSpeedText(double bytesPerSecond, long remainingBytes)
    {
        var speed = bytesPerSecond switch
        {
            >= 1073741824 => FormattableString.Invariant($"{bytesPerSecond / 1073741824:F2} GB/s"),
            >= 1048576 => FormattableString.Invariant($"{bytesPerSecond / 1048576:F2} MB/s"),
            >= 1024 => FormattableString.Invariant($"{bytesPerSecond / 1024:F2} KB/s"),
            >= 1 => FormattableString.Invariant($"{bytesPerSecond:F0} B/s"),
            _ => FormattableString.Invariant($"{bytesPerSecond:F2} B/s")
        };
        var remaining = (long)Math.Ceiling(remainingBytes / bytesPerSecond);
        return FormattableString.Invariant($"{speed}，剩余时间: {remaining / 3600:00}:{remaining / 60 % 60:00}:{remaining % 60:00}");
    }
    private void TryQueue(Session session, uint operation, System.Xml.Linq.XElement xml)
    {
        try { lock (_gate) Queue(session, operation, xml); }
        catch (Exception ex) when (ProtocolFailure(ex)) { if (!_lifetime.IsCancellationRequested) Error?.Invoke(ex.Message); }
    }
    private void Report(OutgoingFile offer, long bytes, string state) => Report(offer.Peer, offer.Id, false, offer.Manifest, bytes, state);
    private void Report(LanPeer peer, string id, bool incoming, TransferManifest manifest, long bytes, string state, string? saved = null, bool forced = false, double? bytesPerSecond = null)
        => Progress?.Invoke(new(id, peer.Id, incoming, bytes, manifest.TotalBytes, manifest.Entries[0].RelativePath, bytes, manifest.TotalBytes, state, saved, forced)
        { BytesPerSecond = bytesPerSecond });
}
