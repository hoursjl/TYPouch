using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TYSearch.Core.Lan.ThirdParty;

public sealed partial class IpmsgAdapter
{
    private sealed class OutgoingFiles(LanPeer peer, string id, TransferManifest manifest)
    {
        public LanPeer Peer { get; } = peer;
        public string Id { get; } = id;
        public TransferManifest Manifest { get; } = manifest;
        public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim Gate { get; } = new(1);
        public HashSet<int> Finished { get; } = new();
    }
    private readonly ConcurrentDictionary<long, OutgoingFiles> _offers = new();
    private readonly ConcurrentDictionary<(string Peer, string Id), CancellationTokenSource> _fileCancellation = new();
    private readonly SemaphoreSlim _fileSlots = new(8);
    private TcpListener? _fileListener;
    private Task? _fileLoop;
    public string DefaultReceiveDirectory { get; set; } = "";
    public Func<TransferOffer, CancellationToken, Task<ReceiveDecision?>>? AcceptOffer { get; set; }
    public Func<TransferProgress, Task>? OnTransferCompleted { get; set; }
    public event Action<TransferProgress>? Progress;

    private void StartFileListener()
    {
        var listener = new TcpListener(_address, Port);
        listener.Server.ExclusiveAddressUse = true;
        listener.Start(8);
        _fileListener = listener;
        _fileLoop = AcceptFilesAsync(listener, _lifetime.Token);
    }

    public void CancelTransfer(string id)
    {
        foreach (var item in _fileCancellation.Where(item => item.Key.Id == id))
            try { item.Value.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task<string> SendFilesAsync(LanPeer peer, TransferManifest manifest, string id, CancellationToken token = default)
    {
        if (manifest.Entries.Any(entry => entry.IsDirectory || entry.RelativePath.Contains('/')))
            throw new InvalidOperationException("第三方目录传输尚待适配；当前请发送普通文件。");
        if (_offers.Count >= 8) throw new InvalidOperationException("第三方文件任务已达到8个上限。");
        var list = manifest.Entries.Select((entry, index) => new IpmsgFile(index, entry.RelativePath, entry.Length, 0, 1)).ToArray();
        var packet = Packet(IpmsgPacket.SendMessage | IpmsgPacket.SendCheck | IpmsgPacket.FileAttach | (peer.SupportsUtf8 ? IpmsgPacket.Utf8 : 0), "发送文件", IpmsgFiles.EncodeOffer(list));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromMinutes(10));
        var offer = new OutgoingFiles(peer, id, manifest);
        _offers[packet.Number] = offer;
        _fileCancellation[(peer.Id, id)] = linked;
        try
        {
            ReportFile(peer, id, false, manifest, 0, "Waiting");
            await SendAsync(packet, Endpoint(peer), linked.Token);
            var result = await offer.Result.Task.WaitAsync(linked.Token);
            ReportFile(peer, id, false, manifest, manifest.TotalBytes, result);
            return result;
        }
        catch (TransferRejectedException) { ReportFile(peer, id, false, manifest, 0, "Rejected"); throw; }
        catch { ReportFile(peer, id, false, manifest, 0, linked.IsCancellationRequested ? "Canceled" : "Unknown"); throw; }
        finally { _offers.TryRemove(packet.Number, out _); _fileCancellation.TryRemove((peer.Id, id), out _); }
    }

    private void ReportFile(LanPeer peer, string id, bool incoming, TransferManifest manifest, long bytes, string state, TransferEntry? entry = null, long current = 0, string? saved = null)
        => Progress?.Invoke(new(id, peer.Id, incoming, bytes, manifest.TotalBytes, entry?.RelativePath ?? manifest.Entries.First().RelativePath, current, entry?.Length ?? 0, state, saved));

    private async Task AcceptFilesAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _fileSlots.WaitAsync(token);
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(token); }
                catch { _fileSlots.Release(); throw; }
                var key = Interlocked.Increment(ref _handlerSequence);
                var task = HandleDownloadAsync(client, token);
                _handlers[key] = task;
                _ = task.ContinueWith(_ => { _handlers.TryRemove(key, out var ignored); _fileSlots.Release(); }, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
    }

    private static async Task<IpmsgPacket> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        while (buffer.Length < 8192)
        {
            var count = await stream.ReadAsync(chunk, token);
            if (count == 0) throw new EndOfStreamException("Incomplete IPMSG request.");
            buffer.Write(chunk, 0, count);
            if (Array.IndexOf(chunk, (byte)0, 0, count) >= 0) return IpmsgPacket.Parse(buffer.ToArray());
        }
        throw new InvalidDataException("IPMSG request is too large.");
    }

    private async Task HandleDownloadAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, timeout.Token);
                if (request.Mode != IpmsgPacket.GetFile) throw new InvalidDataException("Unsupported IPMSG download request.");
                var fields = IpmsgFiles.ParseRequest(request.Body);
                if (!_offers.TryGetValue(fields.Packet, out var offer) || offer.Peer.Address != ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString() ||
                    offer.Peer.User != request.User || offer.Peer.Host != request.Host || fields.File >= offer.Manifest.Entries.Count || fields.Offset != 0)
                    throw new InvalidDataException("IPMSG request does not match an active invitation.");
                using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token, _fileCancellation[(offer.Peer.Id, offer.Id)].Token);
                var acquired = false;
                try
                {
                    await offer.Gate.WaitAsync(transfer.Token); acquired = true;
                    // The invitation deadline ends once an actual download starts.
                    if (_fileCancellation.TryGetValue((offer.Peer.Id, offer.Id), out var invitation)) invitation.CancelAfter(Timeout.InfiniteTimeSpan);
                    var entry = offer.Manifest.Entries[fields.File];
                    var path = entry.SourcePath ?? throw new InvalidDataException("Source file missing.");
                    SafePaths.CheckExistingAncestors(path);
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (input.Length != entry.Length || (entry.ModifiedUtc is { } modified && File.GetLastWriteTimeUtc(path) != modified.UtcDateTime)) throw new InvalidDataException("Source file changed after its invitation.");
                    var completed = offer.Finished.Sum(index => offer.Manifest.Entries[index].Length);
                    var prior = offer.Finished.Contains(fields.File) ? entry.Length : 0;
                    ReportFile(offer.Peer, offer.Id, false, offer.Manifest, completed, "Accepted", entry);
                    await CopyFileAsync(input, stream, entry.Length, transfer.Token, current => ReportFile(offer.Peer, offer.Id, false, offer.Manifest, completed - prior + current, "Transferring", entry, current));
                    offer.Finished.Add(fields.File);
                    if (offer.Finished.Count == offer.Manifest.Entries.Count) offer.Result.TrySetResult("DataSent");
                }
                catch (Exception ex) { offer.Result.TrySetException(ex); throw; }
                finally { if (acquired) offer.Gate.Release(); }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or KeyNotFoundException or ObjectDisposedException)
            { if (!token.IsCancellationRequested) Error?.Invoke(ex.Message); }
        }
    }

    private async Task ReceiveFilesAsync(LanPeer peer, IpmsgPacket packet, IPEndPoint endpoint, CancellationToken token)
    {
        var files = IpmsgFiles.ParseOffer(packet.Extra);
        var manifest = IpmsgFiles.Manifest(files);
        var id = packet.Number.ToString(CultureInfo.InvariantCulture);
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        transfer.CancelAfter(TimeSpan.FromMinutes(10));
        _fileCancellation[(peer.Id, id)] = transfer;
        string? staging = null;
        long bytes = 0;
        try
        {
            ReportFile(peer, id, true, manifest, 0, "Waiting");
            if ((packet.Command & IpmsgPacket.SendCheck) != 0)
                await SendAsync(Packet(IpmsgPacket.ReceiveMessage, id), endpoint, transfer.Token);
            if (files.Any(file => file.IsDirectory)) throw new InvalidDataException("第三方目录接收尚待适配。");
            var decision = AcceptOffer is null ? null : await AcceptOffer(new(id, peer, manifest, false), transfer.Token).WaitAsync(transfer.Token);
            if (decision is null)
            {
                await SendAsync(Packet(IpmsgPacket.ReleaseFiles, id), endpoint, transfer.Token);
                ReportFile(peer, id, true, manifest, 0, "Rejected"); return;
            }
            if (decision.Skip)
            {
                await SendAsync(Packet(IpmsgPacket.ReleaseFiles, id), endpoint, transfer.Token);
                ReportFile(peer, id, true, manifest, 0, "Skipped"); return;
            }
            transfer.CancelAfter(Timeout.InfiniteTimeSpan);
            if (decision.SingleFileName is not null)
            {
                if (files.Count != 1) throw new InvalidDataException("Save-as filename requires one file.");
                SafePaths.ValidateName(decision.SingleFileName);
            }
            var destination = Path.GetFullPath(decision.Directory);
            SafePaths.CheckExistingAncestors(destination); Directory.CreateDirectory(destination); SafePaths.CheckExistingAncestors(destination);
            staging = Path.Combine(destination, ".tysearch-part-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i]; var entry = manifest.Entries[i];
                using var client = new TcpClient(AddressFamily.InterNetwork);
                using (var connection = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token))
                {
                    connection.CancelAfter(TimeSpan.FromSeconds(10));
                    await client.ConnectAsync(endpoint.Address, endpoint.Port, connection.Token);
                }
                var stream = client.GetStream();
                var request = Packet(IpmsgPacket.GetFile | (peer.SupportsUtf8 ? IpmsgPacket.Utf8 : 0), FormattableString.Invariant($"{packet.Number:x}:{file.Id:x}:0:"));
                await stream.WriteAsync(request.Encode(), transfer.Token);
                var path = SafePaths.Under(staging, decision.SingleFileName ?? file.Name);
                await using (var output = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 128 * 1024, PreallocationSize = file.Size }))
                {
                    var before = bytes;
                    await CopyFileAsync(stream, output, file.Size, transfer.Token, current => { bytes = before + current; ReportFile(peer, id, true, manifest, bytes, "Transferring", entry, current); });
                    await output.FlushAsync(transfer.Token); output.Flush(true);
                }
            }
            var saved = await LanNode.PublishAsync(staging, destination, manifest, decision.SingleFileName, transfer.Token, decision); staging = null;
            var completed = new TransferProgress(id, peer.Id, true, bytes, manifest.TotalBytes, files[0].Name, 0, 0, "Completed", saved);
            if (OnTransferCompleted is not null) await OnTransferCompleted(completed).WaitAsync(TimeSpan.FromSeconds(20), transfer.Token);
            ReportFile(peer, id, true, manifest, bytes, "Completed", saved: saved);
        }
        catch
        {
            ReportFile(peer, id, true, manifest, bytes, transfer.IsCancellationRequested ? "Canceled" : staging is null ? "Unknown" : "Failed");
            throw;
        }
        finally
        {
            _fileCancellation.TryRemove((peer.Id, id), out _);
            if (staging is not null) { try { SafePaths.CheckExistingAncestors(staging); Directory.Delete(staging, true); } catch (IOException) { } }
        }
    }

    private static async Task CopyFileAsync(Stream input, Stream output, long length, CancellationToken token, Action<long> progress)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        long bytes = 0, lastReport = Environment.TickCount64;
        try
        {
            while (bytes < length)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - bytes)), idle.Token);
                if (count == 0) throw new EndOfStreamException("IPMSG transfer ended before advertised size.");
                await output.WriteAsync(buffer.AsMemory(0, count), idle.Token); bytes += count;
                if (bytes == length || Environment.TickCount64 - lastReport >= 100) { progress(bytes); lastReport = Environment.TickCount64; }
            }
            if (length == 0) progress(0);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
