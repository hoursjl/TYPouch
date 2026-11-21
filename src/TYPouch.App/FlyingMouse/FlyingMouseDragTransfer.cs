using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace TYPouch.App.FlyingMouse;

// Resume only authenticated, immutable archives; application delivery is a separate one-shot stage.
internal static class FlyingMouseDragTransfer
{
    internal sealed record Ready(long Offset);
    internal static bool Transient(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is IOException or SocketException or TimeoutException or OperationCanceledException;

    internal static async Task SendAsync(Func<CancellationToken, Task<FlyingMouseChannel>> connect, string kind,
        DragReceive receive, string path, CancellationToken token, Action<int, Exception>? retry = null)
    {
        long started = Environment.TickCount64;
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var channel = await connect(token).ConfigureAwait(false);
                await channel.SendAsync(kind, receive, token).ConfigureAwait(false);
                using var ready = CancellationTokenSource.CreateLinkedTokenSource(token); ready.CancelAfter(TimeSpan.FromSeconds(20));
                var frame = await channel.ReceiveAsync(ready.Token).ConfigureAwait(false);
                if (frame.Kind != "drag-data-ready") throw new AuthenticationException("Invalid drag receive authorization.");
                var response = frame.Body.Deserialize<Ready>() ?? throw new InvalidDataException("Missing resume offset.");
                if (response.Offset < 0 || response.Offset > receive.Length) throw new InvalidDataException("Invalid resume offset.");
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                if (input.Length != receive.Length) throw new InvalidDataException("Drag archive changed.");
                input.Position = response.Offset;
                await FlyingMouseClipboard.CopyAsync(input, channel.BulkStream, receive.Length - response.Offset, token).ConfigureAwait(false);
                await channel.BulkStream.FlushAsync(token).ConfigureAwait(false);
                using var verified = CancellationTokenSource.CreateLinkedTokenSource(token); verified.CancelAfter(TimeSpan.FromMinutes(2));
                if ((await channel.ReceiveAsync(verified.Token).ConfigureAwait(false)).Kind != "drag-data-verified")
                    throw new InvalidDataException("Drag archive was not verified.");
                return;
            }
            catch (Exception e) when (Transient(e, token) && attempt < 7 && Environment.TickCount64 - started < 120000)
            {
                retry?.Invoke(attempt + 1, e);
                await Task.Delay(Math.Min(4000, 300 * (attempt + 1)), token).ConfigureAwait(false);
            }
        }
    }

    internal sealed class Receiver(DragReceive receive)
    {
        private readonly SemaphoreSlim _gate = new(1);
        private bool _verified;
        internal bool Matches(DragReceive value) => value == receive;
        internal async Task ReceiveAsync(FlyingMouseChannel channel, string path, CancellationToken token, Action<long>? progress = null)
        {
            // A retry cannot write while an earlier socket is still unwinding.
            if (!await _gate.WaitAsync(0, token).ConfigureAwait(false)) throw new IOException("Drag receive is busy.");
            try
            {
                await using var output = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536, true);
                long offset = output.Length;
                if (offset > receive.Length) throw new InvalidDataException("Invalid partial archive length.");
                output.Position = offset;
                await channel.SendAsync("drag-data-ready", new Ready(offset), token).ConfigureAwait(false);
                progress?.Invoke(offset);
                await FlyingMouseClipboard.CopyAsync(channel.BulkStream, output, receive.Length - offset, token,
                    copied => progress?.Invoke(offset + copied)).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                if (!_verified)
                {
                    output.Position = 0;
                    string hash = Convert.ToHexString(await SHA256.HashDataAsync(output, token).ConfigureAwait(false));
                    if (!hash.Equals(receive.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Drag archive checksum failed.");
                    _verified = true;
                }
                await channel.SendAsync("drag-data-verified", new { }, token).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }
}
