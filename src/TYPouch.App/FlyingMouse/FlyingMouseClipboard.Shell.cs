using System.IO;
using System.Windows.Threading;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed record ClipboardShellFiles(ClipboardPreparation Notice, int Offset, int Count, FlyingMouseShellClipboardEntry[] Entries);

internal sealed partial class FlyingMouseClipboard
{
    private readonly List<FlyingMouseShellClipboardEntry> _shellFileEntries = [];
    private IntPtr _shellOwner;
    private bool _shellPublishing;
    private int _shellFileCount;
    private Task<ClipboardSnapshot?>? _shellFileList;

    private async Task SendShellFilesAsync(ClipboardPreparation notice, string? source, FlyingMouseShellClipboardEntry[] entries, CancellationToken token)
    {
        foreach (string peer in _controller.ClipboardPeers)
        {
            if (peer == source || !PeerAllows(peer, ClipboardKind.Files) || !_peers[peer].ShellFiles) continue;
            for (int offset = 0; offset < entries.Length; offset += FlyingMouseShellClipboardEntry.ChunkSize)
            {
                token.ThrowIfCancellationRequested();
                int end = Math.Min(entries.Length, offset + FlyingMouseShellClipboardEntry.ChunkSize);
                var message = new ClipboardShellFiles(notice, offset, entries.Length, entries[offset..end]);
                await SendAsync(peer, "clipboard-shell-files", message, token);
            }
        }
    }

    private async Task SendShellFileDescriptionAsync(ClipboardPreparation notice, ClipboardSnapshot? snapshot, CancellationToken token)
    {
        if (!_controller.ClipboardPeers.Any(peer => PeerAllows(peer, ClipboardKind.Files) && _peers[peer].ShellFiles)) return;
        try
        {
            if (snapshot is null)
            {
                // Share the metadata-only clipboard read with an overlapping keyboard paste.
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
                var fileList = ReadShellFileListAsync(_retrySequence, reading);
                _shellFileList = fileList;
                try { snapshot = await fileList; }
                finally { if (ReferenceEquals(_shellFileList, fileList)) _shellFileList = null; }
            }
            if (snapshot is null || token.IsCancellationRequested || _preparation?.Notice != notice) return;
            var entries = await Task.Run(() => FlyingMouseShellClipboardEntry.Describe(snapshot.Paths, token), token);
            if (_preparation?.Notice == notice) await SendShellFilesAsync(notice, null, entries, token);
        }
        catch (Exception e) when (ClipboardError(e))
        { if (!token.IsCancellationRequested) Log(FlyingMouseEvent.ClipboardFailed, error: e); }
    }

    private Task<ClipboardSnapshot?> ReadShellFileListAsync(uint expected, CancellationTokenSource reading) => ReadDemandedFilesAsync(expected, reading);

    private void ReceiveShellFileDescription(string peer, ClipboardShellFiles description)
    {
        if (!Allowed(ClipboardKind.Files) || !PeerAllows(peer, ClipboardKind.Files) || !_peers[peer].ShellFiles ||
            _preparation != (description.Notice, peer) || description.Count is < 1 or > ClipboardBundle.MaxEntries ||
            description.Offset != _shellFileEntries.Count || description.Entries is not { Length: > 0 and <= FlyingMouseShellClipboardEntry.ChunkSize } ||
            _shellFileEntries.Count + description.Entries.Length > description.Count) return;
        if (_shellFileCount != 0 && _shellFileCount != description.Count) return;
        _shellFileCount = description.Count;
        _shellFileEntries.AddRange(description.Entries);
        if (_shellFileEntries.Count != description.Count) return;
        var entries = _shellFileEntries.ToArray();
        try { FlyingMouseShellClipboardEntry.Validate(entries); }
        catch (InvalidDataException e) { Log(FlyingMouseEvent.ClipboardFailed, peer: peer, error: e); return; }
        var token = _revisionStop!.Token;
        if (_controller.Preferences.Host)
            Safe(() => SendShellFilesAsync(description.Notice, peer, entries, token));
        if (_clipboard is FlyingMouseClipboardNative native && _pasteBatch is { } batch)
            Safe(() => PublishShellFilesAsync(native, batch, entries, token));
    }

    private async Task PublishShellFilesAsync(FlyingMouseClipboardNative native, PasteBatch batch, FlyingMouseShellClipboardEntry[] entries, CancellationToken token)
    {
        if (_shellPublishing || Volatile.Read(ref batch.Queued) != 0 || batch.Sequence != _clipboard.Sequence) return;
        _shellPublishing = true;
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var data = new FlyingMouseShellClipboardData(entries, path => OpenShellFileAsync(batch, completed, path, token), result =>
        {
            completed.TrySetResult(result);
            // Empty directories have no FileContents callback.
            _ui.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                if (batch.Operation == Guid.Empty && Volatile.Read(ref batch.Queued) == 0 && ReferenceEquals(_pasteBatch, batch))
                    ClearShellFiles();
            });
        });
        try
        {
            for (int attempt = 0; attempt < 6 && !token.IsCancellationRequested && Volatile.Read(ref batch.Queued) == 0 &&
                ReferenceEquals(_pasteBatch, batch) && batch.Sequence == native.Sequence; attempt++)
            {
                var owner = await native.PublishShellFilesAsync(data, batch.Sequence, token);
                if (owner != IntPtr.Zero)
                {
                    if (!token.IsCancellationRequested && ReferenceEquals(_pasteBatch, batch) && native.IsShellOwner(owner))
                    {
                        _shellOwner = owner;
                        _observed = _retrySequence = batch.Sequence = native.Sequence;
                    }
                    else native.TryClearShellFiles(owner);
                    return;
                }
                await Task.Delay(35, token);
            }
        }
        finally { _shellPublishing = false; Poll(); }
    }

    private async Task<string?> OpenShellFileAsync(PasteBatch batch, TaskCompletionSource<bool> completion, string relative, CancellationToken revision)
    {
        var ready = await _ui.InvokeAsync(() =>
        {
            SyncShellClipboardSequence();
            if (!CanDeliverFilePaste(batch) || revision.IsCancellationRequested || completion.Task.IsCompleted) return (Task<InstalledFiles?>?)null;
            if (!batch.ShellPaste)
            {
                if (Interlocked.Exchange(ref batch.Queued, 1) != 0) return null;
                batch.ShellPaste = true;
                Log(FlyingMouseEvent.ClipboardPasteQueued);
                if (!StartFilePaste(batch)) { batch.ShellPaste = false; Interlocked.Exchange(ref batch.Queued, 0); return null; }
                batch.Delivery = CompleteShellPasteAsync(batch, completion.Task);
            }
            return batch.Ready.Task;
        }, DispatcherPriority.Normal);
        if (ready is null) return null;
        var installed = await ready.ConfigureAwait(false);
        return installed is null ? null : Path.Combine(installed.Directory, "items", relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private async Task CompleteShellPasteAsync(PasteBatch batch, Task<bool> completion)
    {
        InstalledFiles? installed = null;
        var token = batch.Stop!.Token;
        try
        {
            installed = await batch.Ready.Task.WaitAsync(token);
            if (installed is null) return;
            // Windows owns destination progress once the verified files are available to its data object.
            if (_progressOperation == batch.Operation) EndProgress();
            using var hold = _cache.Hold(installed.Directory);
            bool finished = await completion.WaitAsync(TimeSpan.FromMinutes(25), token);
            if (finished)
            {
                Log(FlyingMouseEvent.ClipboardPasteCopied, batch.Transfer?.Offer, batch.Transfer?.Peer ?? "");
                Notice("跨机剪贴板文件已粘贴");
                await Task.Run(() => ReclaimFiles(installed));
            }
            else OfferFileDelivery(batch, installed, "Windows 未完成文件粘贴，请保存到文件夹或放弃");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            if (installed is not null) OfferFileDelivery(batch, installed, "Windows 粘贴超时，请保存到文件夹或放弃");
        }
        finally
        {
            if (ReferenceEquals(_pasteBatch, batch)) ClearShellFiles();
            FinishFilePaste(batch);
        }
    }

    private bool MatchesFilePasteSequence(uint expected) => _clipboard.Sequence == expected ||
        _observed == expected && _shellOwner != IntPtr.Zero && _clipboard is FlyingMouseClipboardNative native && native.IsShellOwner(_shellOwner);

    private bool SyncShellClipboardSequence()
    {
        if (_shellOwner == IntPtr.Zero || _clipboard is not FlyingMouseClipboardNative native || !native.IsShellOwner(_shellOwner)) return false;
        if (_pasteBatch is { } batch && batch.Operation == Guid.Empty)
            _observed = _retrySequence = batch.Sequence = native.Sequence;
        return true;
    }

    private void ClearShellFiles()
    {
        _shellFileEntries.Clear();
        _shellFileCount = 0;
        _shellFileList = null;
        if (_shellOwner != IntPtr.Zero && _clipboard is FlyingMouseClipboardNative native && native.TryClearShellFiles(_shellOwner))
        {
            _observed = _retrySequence = native.Sequence;
            if (_pasteBatch is { } batch) batch.Sequence = _observed;
        }
        _shellOwner = IntPtr.Zero;
    }
}
