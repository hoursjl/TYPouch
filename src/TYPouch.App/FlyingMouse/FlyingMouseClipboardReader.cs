using System.Windows.Threading;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

// Delayed clipboard rendering may block; keep its STA and message window off the UI.
internal sealed class FlyingMouseClipboardReader : IDisposable
{
    private readonly TaskCompletionSource<Dispatcher> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private IFlyingMouseClipboard? _backend;
    private int _disposed;
    internal FlyingMouseClipboardReader(Func<IFlyingMouseClipboard> create)
    {
        _thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                _backend = create(); _ready.TrySetResult(dispatcher);
                if (Volatile.Read(ref _disposed) == 0) Dispatcher.Run();
            }
            catch (Exception e) { _ready.TrySetException(e); }
            finally { (_backend as IDisposable)?.Dispose(); }
        }) { IsBackground = true, Name = "TYPouch.FlyingMouse.Clipboard" };
        _thread.SetApartmentState(ApartmentState.STA); _thread.Start();
    }
    internal async Task<ClipboardSnapshot?> ReadAsync(uint expected, CancellationToken token)
        => await RunAsync(backend => backend.Read(expected), token).ConfigureAwait(false);
    internal async Task<T> RunAsync<T>(Func<IFlyingMouseClipboard, T> action, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var dispatcher = await _ready.Task.WaitAsync(token).ConfigureAwait(false);
        return await dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return action(_backend!);
        }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Never wait for another application's delayed-rendering callback during shutdown.
        if (_ready.Task.IsCompletedSuccessfully) _ready.Task.Result.BeginInvokeShutdown(DispatcherPriority.Send);
    }
}
