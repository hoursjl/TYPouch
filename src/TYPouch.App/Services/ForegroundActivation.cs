using System.Runtime.InteropServices;

namespace TYPouch.App.Services;

internal interface IForegroundActivationNative
{
    IntPtr ForegroundWindow { get; }
    uint? LastInputTimestamp { get; }
    uint CurrentThreadId { get; }
    uint CurrentProcessId { get; }
    uint WindowThread(IntPtr window, out uint process);
    bool IsVisible(IntPtr window);
    bool IsHung(IntPtr window);
    bool SetForeground(IntPtr window);
    void EnsureMessageQueue();
    bool Attach(uint thread, uint foregroundThread, bool attach);
}

internal static class ForegroundActivation
{
    private static readonly SemaphoreSlim WorkerGate = new(1, 1);

    internal static IForegroundActivationNative SystemNative { get; } = new Native();

    internal static async Task<bool> RequestAsync(IForegroundActivationNative native, IntPtr target,
        IntPtr previousForeground, CancellationToken cancellation, uint? unchangedInput = null)
    {
        // A new invocation may wait for an obsolete worker, but never outlive its own deadline.
        try { await WorkerGate.WaitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Never attach the WPF input queue to another application or block the keyboard hook.
        var worker = new Thread(() =>
        {
            var activated = false;
            try { activated = TryActivate(native, target, previousForeground, cancellation, unchangedInput); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            { }
            finally
            {
                WorkerGate.Release();
                completion.TrySetResult(activated);
            }
        }) { IsBackground = true, Name = "Search foreground activation" };
        try { worker.Start(); }
        catch (Exception ex) when (ex is ThreadStateException or System.ComponentModel.Win32Exception)
        { WorkerGate.Release(); return false; }
        return await completion.Task.ConfigureAwait(false);
    }

    internal static bool TryActivate(IForegroundActivationNative native, IntPtr target,
        IntPtr previousForeground, CancellationToken cancellation, uint? unchangedInput = null)
    {
        bool CanContinue(IntPtr foreground) => !cancellation.IsCancellationRequested && native.IsVisible(target)
            && (foreground == previousForeground || foreground == IntPtr.Zero || foreground == target)
            && (unchangedInput is null || native.LastInputTimestamp == unchangedInput);
        if (cancellation.IsCancellationRequested || !native.IsVisible(target)) return false;
        var targetThread = native.WindowThread(target, out var targetProcess);
        if (targetThread == 0 || targetProcess != native.CurrentProcessId) return false;
        // Recovery after a recent activation uses one direct foreground request.
        if (unchangedInput.HasValue)
        {
            var foreground = native.ForegroundWindow;
            return CanContinue(foreground) && (foreground == target
                || (foreground == previousForeground && native.SetForeground(target) && WaitForForeground(24)));
        }
        // A foreground transition can briefly leave the desktop without a foreground window.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var foreground = native.ForegroundWindow;
            if (!CanContinue(foreground)) return false;
            if (foreground == target) return true;
            if (!native.SetForeground(target) && foreground != IntPtr.Zero) break;
            if (WaitForForeground(24)) return true;
        }
        if (!CanContinue(native.ForegroundWindow) || previousForeground == IntPtr.Zero) return false;
        var foregroundThread = native.WindowThread(previousForeground, out var foregroundProcess);
        var callerThread = native.CurrentThreadId;
        if (foregroundThread == 0 || targetThread == 0 || foregroundThread == callerThread
            || targetThread == callerThread || targetThread == foregroundThread
            || foregroundProcess == native.CurrentProcessId || native.IsHung(previousForeground)) return false;
        native.EnsureMessageQueue();
        if (!CanContinue(native.ForegroundWindow) || native.ForegroundWindow != previousForeground
            || !native.Attach(callerThread, foregroundThread, true)) return false;
        try
        {
            // The target uses a separate queue, so its activation remains asynchronous.
            if (CanContinue(native.ForegroundWindow)) native.SetForeground(target);
        }
        finally { native.Attach(callerThread, foregroundThread, false); }
        return WaitForForeground(160);

        bool WaitForForeground(int milliseconds)
        {
            long deadline = Environment.TickCount64 + milliseconds;
            while (true)
            {
                var foreground = native.ForegroundWindow;
                if (!CanContinue(foreground)) return false;
                if (foreground == target) return true;
                if (Environment.TickCount64 >= deadline || cancellation.WaitHandle.WaitOne(8)) return false;
            }
        }
    }

    internal static bool OwnsKeyboard(IntPtr window, IntPtr foreground) =>
        window != IntPtr.Zero && (foreground == window
            || (foreground == IntPtr.Zero && GetActiveWindow() == window));

    private sealed class Native : IForegroundActivationNative
    {
        public IntPtr ForegroundWindow => GetForegroundWindow();
        public uint? LastInputTimestamp
        {
            get
            {
                var input = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
                return GetLastInputInfo(ref input) ? input.Timestamp : null;
            }
        }
        public uint CurrentThreadId => GetCurrentThreadId();
        public uint CurrentProcessId => (uint)Environment.ProcessId;
        public uint WindowThread(IntPtr window, out uint process) => GetWindowThreadProcessId(window, out process);
        public bool IsVisible(IntPtr window) => IsWindowVisible(window);
        public bool IsHung(IntPtr window) => IsHungAppWindow(window);
        public bool SetForeground(IntPtr window) => SetForegroundWindow(window);
        public void EnsureMessageQueue() => PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        public bool Attach(uint thread, uint foregroundThread, bool attach) => AttachThreadInput(thread, foregroundThread, attach);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Timestamp;
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInputInfo input);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsHungAppWindow(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint thread, uint other, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);
}
