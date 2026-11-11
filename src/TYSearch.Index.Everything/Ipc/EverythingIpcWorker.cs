using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using TYSearch.Core.Searching;
using TYSearch.Index.Everything.Native;
using static TYSearch.Index.Everything.Native.EverythingNative;

namespace TYSearch.Index.Everything.Ipc;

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
    private const int QueryTimeoutMs = 8000;
    private const int PumpSliceMs = 100;
    private const int QueryHeaderSize = 20;

    private readonly BlockingCollection<Action> _queue = new();
    private readonly ManualResetEventSlim _workSignal = new(false);
    private readonly ManualResetEventSlim _started = new(false);
    private Thread? _thread;
    private IntPtr _replyHwnd;
    private WndProc? _wndProc;
    private uint _generation;
    private TaskCompletionSource<byte[]>? _pending;
    private uint _pendingGeneration;
    private Exception? _startupError;
    private bool _disposed;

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
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try
            {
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
        return tcs.Task;
    }

    /// <summary>Must run on the IPC thread. Returns null when the engine window is absent.</summary>
    public string? ProbeVersion()
    {
        IntPtr engine = FindEngine();
        if (engine == IntPtr.Zero)
        {
            return null;
        }

        int major = SendMessage(engine, WM_USER, IntPtr.Zero, IntPtr.Zero).ToInt32();
        int minor = SendMessage(engine, WM_USER, (IntPtr)1, IntPtr.Zero).ToInt32();
        int revision = SendMessage(engine, WM_USER, (IntPtr)2, IntPtr.Zero).ToInt32();
        int build = SendMessage(engine, WM_USER, (IntPtr)3, IntPtr.Zero).ToInt32();
        return $"{major}.{minor}.{revision}.{build}";
    }

    /// <summary>Must run on the IPC thread.</summary>
    public byte[] Query(SearchQuery query, CancellationToken cancellationToken)
    {
        IntPtr engine = FindEngine();
        if (engine == IntPtr.Zero)
        {
            throw new EngineNotAvailableException();
        }

        uint generation = NextGeneration();
        _pending?.TrySetCanceled(CancellationToken.None);
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = tcs;
        _pendingGeneration = generation;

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

            var cds = new COPYDATASTRUCT
            {
                dwData = (IntPtr)EVERYTHING_IPC_COPYDATAQUERYW,
                cbData = cbData,
                lpData = packet
            };

            IntPtr accepted = SendMessage(engine, WM_COPYDATA, _replyHwnd, ref cds);
            if (accepted == IntPtr.Zero)
            {
                throw new InvalidOperationException("Engine rejected the WM_COPYDATA query.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(packet);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!tcs.Task.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sw.ElapsedMilliseconds > QueryTimeoutMs)
            {
                throw new TimeoutException($"Everything IPC reply timed out after {QueryTimeoutMs} ms.");
            }

            MsgWaitForMultipleObjectsEx(0, null, PumpSliceMs, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            PumpMessages();
        }

        return tcs.Task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _queue.CompleteAdding();
        if (_thread is not null && !_thread.Join(2000))
        {
            PostThreadMessage((uint)_thread.ManagedThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(2000);
        }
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
        var owned = FindWindow("EVERYTHING_TASKBAR_NOTIFICATION_(TYsearch)", null);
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

            IntPtr[] handles = { _workSignal.WaitHandle.SafeWaitHandle.DangerousGetHandle() };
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
                if (_queue.Count == 0)
                {
                    _workSignal.Reset();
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


