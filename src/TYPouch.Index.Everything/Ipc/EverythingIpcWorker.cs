using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TYPouch.Core.Searching;
using TYPouch.Index.Everything.Native;
using static TYPouch.Index.Everything.Native.EverythingNative;

namespace TYPouch.Index.Everything.Ipc;

/// <summary>Raised when the Everything taskbar notification window cannot be found.</summary>
public sealed class EngineNotAvailableException : Exception
{
    public EngineNotAvailableException()
        : base("Everything IPC window not found. Is the engine installed and running?")
    {
    }
}

/// <summary>
/// Single dedicated STA thread owning the EVERYTHING_DLL reply window.
/// The customized engine only answers queries whose reply window uses this class,
/// and delivers replies as queued WM_COPYDATA messages, so a real message loop is required.
/// </summary>
internal sealed class EverythingIpcWorker : IDisposable
{
    private const uint SendTimeoutMs = 850;
    private const uint RetrySendTimeoutMs = 2000;
    private const int ProbeBudgetMs = 150;
    private const int PumpSliceMs = 10;
    private const int QueryHeaderSize = 20;

    private readonly BlockingCollection<Action> _queue = new();
    private readonly AutoResetEvent _workSignal = new(false);
    private readonly object _queueGate = new();
    private readonly Func<IntPtr> _findEngine;
    private readonly Action<EverythingIpcDiagnostic>? _diagnostic;
    private readonly ManualResetEventSlim _started = new(false);
    private Thread? _thread;
    private IntPtr _replyHwnd;
    private WndProc? _wndProc;
    private uint _generation;
    private TaskCompletionSource<byte[]>? _pending;
    private uint _pendingGeneration;
    private Exception? _startupError;
    private volatile bool _disposed;

    internal EverythingIpcWorker(Func<IntPtr>? findEngine = null, Action<EverythingIpcDiagnostic>? diagnostic = null)
    {
        _findEngine = findEngine ?? FindEngine;
        _diagnostic = diagnostic;
    }

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _thread = new Thread(Run)
        {
            Name = "ty-everything-ipc",
            IsBackground = true
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _started.Wait();
        if (_startupError is not null)
        {
            throw new InvalidOperationException("IPC worker failed to start", _startupError);
        }
    }

    public Task<T> InvokeAsync<T>(Func<T> func, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_queueGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _queue.Add(() =>
            {
                try
                {
                    // Superseded work must never submit another IPC request.
                    cancellationToken.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    tcs.TrySetResult(func());
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, cancellationToken);
            _workSignal.Set();
        }
        return tcs.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Must run on the IPC thread. Returns null when the engine window is absent.</summary>
    public string? ProbeVersion(CancellationToken token)
    {
        IntPtr engine = _findEngine();
        if (engine == IntPtr.Zero) return null;

        // The optional version label must not hold up an interactive query.
        long started = Stopwatch.GetTimestamp();
        int ReadPart(int part)
        {
            CheckActive(token);
            int remaining = ProbeBudgetMs - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (remaining <= 0) throw new EverythingIpcException(EverythingIpcFailure.ProbeSend, 1460);
            if (SendMessageTimeout(engine, WM_USER, (IntPtr)part, IntPtr.Zero,
                SMTO_ERRORONEXIT, (uint)remaining, out var result) == IntPtr.Zero)
                throw new EverythingIpcException(EverythingIpcFailure.ProbeSend, Marshal.GetLastPInvokeError());
            return result.ToInt32();
        }
        return $"{ReadPart(0)}.{ReadPart(1)}.{ReadPart(2)}.{ReadPart(3)}";
    }

    // Retry the same page once, without letting an abandoned query affect a newer generation.
    public byte[] Query(SearchQuery query, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            CheckActive(cancellationToken);
            long started = Stopwatch.GetTimestamp();
            try
            {
                bool retry = attempt > 1;
                var reply = QueryOnce(query, retry ? RetrySendTimeoutMs : SendTimeoutMs,
                    retry ? 5000 : 2500, cancellationToken);
                Report(EverythingIpcFailure.None, 0, attempt, started);
                return reply;
            }
            catch (EverythingIpcException ex)
            {
                CheckActive(cancellationToken);
                Report(ex.Failure, ex.NativeError, attempt, started);
                if (attempt > 1 || !ex.Retryable) throw;
                WaitForRetry(cancellationToken);
            }
        }
    }

    private byte[] QueryOnce(SearchQuery query, uint sendTimeoutMs, int replyTimeoutMs, CancellationToken token)
    {
        IntPtr engine = _findEngine();
        if (engine == IntPtr.Zero) throw new EngineNotAvailableException();

        uint generation = NextGeneration();
        var completion = new TaskCompletionSource<byte[]>();
        _pending = completion;
        _pendingGeneration = generation;
        try
        {
            Submit(engine, generation, query, sendTimeoutMs);
            long started = Stopwatch.GetTimestamp();
            while (!completion.Task.IsCompleted)
            {
                CheckActive(token);
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= replyTimeoutMs)
                    throw new EverythingIpcException(EverythingIpcFailure.ReplyTimeout);
                MsgWaitForMultipleObjectsEx(0, null, PumpSliceMs, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                PumpMessages();
            }
            CheckActive(token);
            return completion.Task.GetAwaiter().GetResult();
        }
        finally { _pending = null; }
    }

    private void Submit(IntPtr engine, uint generation, SearchQuery query, uint sendTimeoutMs)
    {
        byte[] searchText = System.Text.Encoding.Unicode.GetBytes(query.Text + "\0");
        int cbData = QueryHeaderSize + searchText.Length;
        IntPtr packet = Marshal.AllocHGlobal(cbData);
        try
        {
            Marshal.WriteInt32(packet, 0, _replyHwnd.ToInt32()); // reply_hwnd (DWORD even on x64)
            Marshal.WriteInt32(packet, 4, unchecked((int)generation)); // reply_copydata_message
            Marshal.WriteInt32(packet, 8, BuildSearchFlags(query));
            Marshal.WriteInt32(packet, 12, unchecked((int)query.Offset));
            Marshal.WriteInt32(packet, 16, unchecked((int)query.MaxResults));
            Marshal.Copy(searchText, 0, IntPtr.Add(packet, QueryHeaderSize), searchText.Length);
            var cds = new COPYDATASTRUCT { dwData = (IntPtr)EVERYTHING_IPC_COPYDATAQUERYW, cbData = cbData, lpData = packet };
            if (SendMessageTimeout(engine, WM_COPYDATA, _replyHwnd, ref cds,
                SMTO_ERRORONEXIT, sendTimeoutMs, out var accepted) == IntPtr.Zero)
                throw new EverythingIpcException(EverythingIpcFailure.QuerySend, Marshal.GetLastPInvokeError());
            if (accepted == IntPtr.Zero) throw new EverythingIpcException(EverythingIpcFailure.Rejected);
        }
        finally { Marshal.FreeHGlobal(packet); }
    }

    private void WaitForRetry(CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < 150)
        {
            CheckActive(token);
            MsgWaitForMultipleObjectsEx(0, null, PumpSliceMs, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            PumpMessages();
        }
    }

    private void CheckActive(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void Report(EverythingIpcFailure failure, int nativeError, int attempt, long started) =>
        _diagnostic?.Invoke(new(failure, nativeError, attempt, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));

    public void Dispose()
    {
        lock (_queueGate)
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
            _workSignal.Set();
        }
        // Keep native wait handles alive until the worker leaves the message loop.
        if (_thread is not null && !_thread.Join(2000)) return;
        _queue.Dispose();
        _workSignal.Dispose();
        _started.Dispose();
    }

    private uint NextGeneration()
    {
        _generation++;
        if (_generation == 0)
        {
            _generation = 1;
        }
        return _generation;
    }

    // Prefer our private bundled instance, leaving independently installed engines intact.
    private static IntPtr FindEngine()
    {
        var owned = FindWindow("EVERYTHING_TASKBAR_NOTIFICATION_(TYPouch)", null);
        if (owned == IntPtr.Zero) owned = FindWindow("EVERYTHING_TASKBAR_NOTIFICATION_(TYsearch)", null);
        return owned != IntPtr.Zero ? owned : FindWindow(EngineWindowClass, null);
    }

    private static int BuildSearchFlags(SearchQuery query)
    {
        int flags = 0;
        if (query.MatchCase)
        {
            flags |= 0x1;
        }
        if (query.MatchWholeWord)
        {
            flags |= 0x2;
        }
        if (query.MatchPath)
        {
            flags |= 0x4;
        }
        if (query.Regex)
        {
            flags |= 0x8;
        }
        return flags;
    }

    private void Run()
    {
        try
        {
            _wndProc = WndProc;
            var wce = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = ReplyWindowClass
            };
            RegisterClassEx(ref wce);

            _replyHwnd = CreateWindowEx(
                0, ReplyWindowClass, string.Empty, 0,
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (_replyHwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
            }
            _started.Set();

            IntPtr[] handles = { _workSignal.SafeWaitHandle.DangerousGetHandle() };
            while (true)
            {
                MsgWaitForMultipleObjectsEx(1, handles, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                while (_queue.TryTake(out Action? item))
                {
                    item();
                }
                if (_queue.IsAddingCompleted && _queue.IsCompleted)
                {
                    PumpMessages();
                    break;
                }
                if (!PumpMessages())
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _started.Set();
        }
        finally
        {
            if (_replyHwnd != IntPtr.Zero)
            {
                DestroyWindow(_replyHwnd);
                _replyHwnd = IntPtr.Zero;
            }
        }
    }

    /// <summary>Dispatches queued messages; returns false when WM_QUIT was seen.</summary>
    private bool PumpMessages()
    {
        while (PeekMessage(out MSG msg, IntPtr.Zero, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_QUIT)
            {
                return false;
            }
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        return true;
    }

    private IntPtr WndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_COPYDATA && _pending is not null)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            if (unchecked((uint)cds.dwData.ToInt64()) == _pendingGeneration)
            {
                var bytes = new byte[cds.cbData];
                Marshal.Copy(cds.lpData, bytes, 0, cds.cbData);
                _pending.TrySetResult(bytes);
                return new IntPtr(1);
            }
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }
}


