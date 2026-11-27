using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal interface IFlyingMouseNativeDragSession : IDisposable
{
    Task<DragDropEffects> Completion { get; }
    string? Failure => null;
    (int X, int Y)? DropPosition => null;
    bool MatchesTarget(FlyingMouseDropPoint point) => true;
    void CaptureRelease(int? x = null, int? y = null) { }
    void Release();
}
internal interface IFlyingMouseNativeDragDesktop
{
    IFlyingMouseNativeDragSession BeginNativeDrag(Task<string[]> files, CancellationToken token);
    void NativeReleased(int x, int y) { }
    void NativeProgress(string text) { }
    void NativeTransferProgress(long copied, long total) => NativeProgress($"复制 {Math.Min(99, copied * 100 / Math.Max(1, total))}%");
}

// OLE owns the target interaction on its own STA; file preparation never blocks input or UI.
internal sealed class FlyingMouseNativeDrag : IFlyingMouseNativeDragSession
{
    private readonly CancellationTokenSource _stop;
    private readonly TaskCompletionSource<DragDropEffects> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FlyingMouseDropSource _source;
    private readonly Func<(int X, int Y)>? _pointer;
    private readonly MessageHook _messageHook;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed record CapturedPosition(int X, int Y);
    private CapturedPosition? _dropPosition;
    private FlyingMouseDropTargetAnchor? _target;
    public string? Failure { get; private set; }
    public (int X, int Y)? DropPosition => _dropPosition is { } point ? (point.X, point.Y) : null;
    private int _threadId;
    public Task<DragDropEffects> Completion => _completion.Task;
    public bool MatchesTarget(FlyingMouseDropPoint point) => _target?.Matches(point) == true;
    internal FlyingMouseNativeDrag(Task<string[]> files, CancellationToken token, Func<(int X, int Y)>? pointer = null,
        FlyingMouseDropTargetAnchor? target = null)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _source = new(_stop.Token);
        _pointer = pointer;
        _target = target;
        _messageHook = NormalizeMouseMessage;
        var thread = new Thread(() => Run(files)) { IsBackground = true, Name = "FlyingMouse.NativeDrop" };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
    }
    public void Release()
    {
        CaptureRelease();
        _source.Release(); _released.TrySetResult(); Wake();
    }
    public void CaptureRelease(int? x = null, int? y = null)
    {
        if (_target is not null || _dropPosition is not null) return;
        if (x is { } px && y is { } py) _dropPosition = new(px, py);
        else if (_pointer is { } pointer) { var position = pointer(); _dropPosition = new(position.X, position.Y); }
        else if (GetCursorPos(out var position)) _dropPosition = new(position.X, position.Y);
        else { _stop.Cancel(); return; }
        _target = FlyingMouseDropTargetAnchor.Capture(_dropPosition.X, _dropPosition.Y);
    }
    public void Dispose() { _stop.Cancel(); Wake(); }
    private void Wake()
    {
        int id = Volatile.Read(ref _threadId);
        if (id == 0) return;
        Point point;
        if (_target?.Ready(out var anchored) == true) point = new() { X = anchored.X, Y = anchored.Y };
        else if (_dropPosition is { } drop) point = new() { X = drop.X, Y = drop.Y };
        else if (_pointer is { } pointer) { var current = pointer(); point = new() { X = current.X, Y = current.Y }; }
        else if (!GetCursorPos(out point))
        {
            // Never drop at an invented position when the desktop cannot report its cursor.
            if (!_stop.IsCancellationRequested) _stop.Cancel();
            point = default;
        }
        // OLE interprets thread mouse coordinates as screen coordinates, including negative monitors.
        // A zero-coordinate wake changes the target before QueryContinueDrag authorizes the drop.
        int position = unchecked((ushort)point.X | ((ushort)point.Y << 16));
        PostThreadMessage((uint)id, 0x200, _source.Released || _stop.IsCancellationRequested ? IntPtr.Zero : (IntPtr)1, new IntPtr(position));
    }
    private IntPtr NormalizeMouseMessage(int code, IntPtr removed, IntPtr data)
    {
        if (code >= 0 && removed != IntPtr.Zero)
        {
            var message = Marshal.PtrToStructure<NativeMessage>(data);
            if (message.Id == 0x200)
            {
                // Remote dragging has no physical down on this computer. Keep OLE's
                // logical left button in its own STA queue without clicking the target.
                long keys = message.WParam.ToInt64();
                message.WParam = new(_source.Released || _stop.IsCancellationRequested ? keys & ~1L : keys | 1L);
                if (_target?.Ready(out var point) == true)
                {
                    message.Position = new() { X = point.X, Y = point.Y };
                    message.LParam = new(unchecked((ushort)point.X | ((ushort)point.Y << 16)));
                }
                Marshal.StructureToPtr(message, data, false);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, removed, data);
    }
    private void Run(Task<string[]> files)
    {
        bool initialized = false;
        try
        {
            // Never let a target's synchronous DragEnter/GetData wait for network or UI work.
            // Capture the released position first, then hand complete local files to OLE.
            _released.Task.WaitAsync(_stop.Token).GetAwaiter().GetResult();
            var paths = files.WaitAsync(_stop.Token).GetAwaiter().GetResult();
            if (_target?.Ready(out _) != true)
            {
                RejectTarget();
                return;
            }
            int hr = OleInitialize(IntPtr.Zero); Marshal.ThrowExceptionForHR(hr); initialized = true;
            Volatile.Write(ref _threadId, (int)GetCurrentThreadId());
            using var wake = _stop.Token.Register(Wake);
            IntPtr hook = SetWindowsHookEx(3, _messageHook, IntPtr.Zero, GetCurrentThreadId());
            if (hook == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            try
            {
                // Expose the Shell file object's native formats and feedback directly to the target.
                var data = FlyingMouseShellDropData.Create(paths, _stop.Token);
                // Chromium targets may acknowledge COPY on a later DragOver round trip.
                // Keep the captured point alive without moving or capturing the real cursor.
                using var refresh = new System.Threading.Timer(_ => Wake(), null, 20, 20);
                // Seed the native loop even when the pointer has not moved since entry.
                _source = new(_stop.Token, () => _target.Ready(out _));
                _source.Release(); Wake();
                int result = DoDragDrop(data, _source, 1, out uint effect);
                if (result < 0) Marshal.ThrowExceptionForHR(result);
                if (result == 0x40100 && (effect & 1) != 0)
                    _completion.TrySetResult(DragDropEffects.Copy);
                else RejectTarget();
            }
            finally { UnhookWindowsHookEx(hook); }
        }
        catch (Exception e) { _completion.TrySetException(e); }
        finally { Volatile.Write(ref _threadId, 0); if (initialized) OleUninitialize(); }
    }
    private void RejectTarget()
    {
        Failure = _target?.Alive != true ? "目标窗口已关闭或不存在" :
            !_target.Ready(out _) ? "原目标窗口当前不可投递" : "目标应用未接收文件";
        _completion.TrySetResult(DragDropEffects.None);
    }
    internal static bool DragLocalFiles(string[] paths)
    {
        Marshal.ThrowExceptionForHR(OleInitialize(IntPtr.Zero));
        try
        {
            var data = FlyingMouseShellDropData.Create(paths, default);
            try
            {
                int hr = DoDragDrop(data, new FlyingMouseDropSource(default, physicalDrag: true), 1, out uint effect);
                Marshal.ThrowExceptionForHR(hr);
                return hr == 0x40100 && (effect & 1) != 0;
            }
            finally { Marshal.ReleaseComObject(data); }
        }
        finally { OleUninitialize(); }
    }

    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int DoDragDrop([MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data,
        [MarshalAs(UnmanagedType.Interface)] IFlyingMouseDropSource source, uint effects, out uint effect);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMessage
    { public IntPtr Window; public uint Id; public IntPtr WParam, LParam; public uint Time; public Point Position; public uint Private; }
    private delegate IntPtr MessageHook(int code, IntPtr removed, IntPtr message);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int hook, MessageHook callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr removed, IntPtr message);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
}

[ComVisible(true), Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFlyingMouseDropSource
{
    [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escape, uint keys);
    [PreserveSig] int GiveFeedback(uint effect);
}
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class FlyingMouseDropSource(CancellationToken token, Func<bool>? targetReady = null, bool physicalDrag = false) : IFlyingMouseDropSource
{
    private int _released, _feedback;
    private readonly long _started = Environment.TickCount64;
    // A first NONE response can mean the target has not finished its asynchronous hit test.
    internal bool Released => Volatile.Read(ref _released) != 0 && Volatile.Read(ref _feedback) != 0;
    internal void Release() => Volatile.Write(ref _released, 1);
    public int QueryContinueDrag(bool escape, uint keys)
    {
        if (escape || token.IsCancellationRequested) return 0x40101;
        if (physicalDrag) return (keys & 1) == 0 ? 0x40100 : 0;
        if (targetReady?.Invoke() == false) return 0x40101;
        if (Released) return 0x40100;
        // Allow asynchronous DragOver feedback, including targets that never report COPY.
        return Environment.TickCount64 - _started >= 2000 ? 0x40101 : 0;
    }
    // The physical button is already up; never replace its normal cursor with an OLE cursor.
    public int GiveFeedback(uint effect)
    {
        if (physicalDrag) return 0x40102;
        Volatile.Write(ref _feedback, (effect & 1) != 0 ? 1 : 0);
        return 0;
    }
}

// Build the same Shell data object used for local filesystem items.
internal static class FlyingMouseShellDropData
{
    internal static System.Runtime.InteropServices.ComTypes.IDataObject Create(string[] paths, CancellationToken token)
    {
        if (paths.Length is < 1 or > ClipboardBundle.MaxEntries) throw new InvalidDataException("Invalid drag file count.");
        var pidls = new IntPtr[paths.Length];
        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                string path = paths[i];
                if (!Path.IsPathFullyQualified(path) || path.IndexOf('\0') >= 0 || !File.Exists(path) && !Directory.Exists(path))
                    throw new InvalidDataException("Drag files are unavailable.");
                // Shell parsing requires canonical Windows separators.
                path = Path.GetFullPath(path);
                ClipboardBundle.AssertLocalPath(path);
                pidls[i] = ILCreateFromPath(path);
                if (pidls[i] == IntPtr.Zero) throw new IOException("Cannot create a Shell file item.");
            }
            Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)pidls.Length, pidls, out var items));
            try
            {
                Guid handler = new("b8c0bd9f-ed24-455c-83e6-d5390c4fe8c4"), iid = typeof(System.Runtime.InteropServices.ComTypes.IDataObject).GUID;
                items.BindToHandler(IntPtr.Zero, ref handler, ref iid, out var data);
                token.ThrowIfCancellationRequested();
                return (System.Runtime.InteropServices.ComTypes.IDataObject)data;
            }
            finally { Marshal.ReleaseComObject(items); }
        }
        finally { foreach (IntPtr pidl in pidls) if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl); }
    }
    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object data);
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "ILCreateFromPathW")] private static extern IntPtr ILCreateFromPath(string path);
    [DllImport("shell32.dll")] private static extern int SHCreateShellItemArrayFromIDLists(uint count,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] pidls, out IShellItemArray items);
}
