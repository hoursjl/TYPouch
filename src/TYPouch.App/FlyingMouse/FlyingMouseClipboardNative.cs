using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal interface IFlyingMouseClipboard
{
    uint Sequence { get; }
    ClipboardSnapshot? Read(uint expected);
    Task<ClipboardSnapshot?> ReadAsync(uint expected, CancellationToken token) => Task.FromResult(Read(expected));
    bool TryWrite(ClipboardSnapshot snapshot, uint expected);
    bool TryClear(uint expected) => false;
    Task<IFlyingMouseClipboardWrite> PrepareAsync(ClipboardSnapshot snapshot, CancellationToken token) =>
        Task.FromResult<IFlyingMouseClipboardWrite>(new FlyingMouseClipboardWrite(this, snapshot));
}
internal interface IFlyingMouseClipboardWrite : IDisposable { bool TryWrite(uint expected); }
internal sealed class FlyingMouseClipboardWrite(IFlyingMouseClipboard clipboard, ClipboardSnapshot snapshot) : IFlyingMouseClipboardWrite
{
    public bool TryWrite(uint expected) => clipboard.TryWrite(snapshot, expected);
    public void Dispose() { }
}

// Only explicit native formats cross the wire; OLE objects are never deserialized.
internal sealed class FlyingMouseClipboardNative : IFlyingMouseClipboard, IDisposable
{
    private FlyingMouseClipboardReader? _reader;
    private bool _listening;
    internal event Action? Changed;

    internal void StartListening()
    {
        if (_listening) return;
        _listening = AddClipboardFormatListener(_window.Handle);
        if (_listening) _window.AddHook(ClipboardChanged);
    }

    private IntPtr ClipboardChanged(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x031D) Changed?.Invoke();
        return IntPtr.Zero;
    }
    private readonly HwndSource _window = new(new HwndSourceParameters("TYPouch clipboard") { ParentWindow = new IntPtr(-3) });
    private static readonly Dictionary<string, uint> Formats = new()
    {
        ["text"] = 13, ["html"] = RegisterClipboardFormat("HTML Format"), ["rtf"] = RegisterClipboardFormat("Rich Text Format"),
        ["png"] = RegisterClipboardFormat("PNG"), ["dibv5"] = 17, ["dib"] = 8
    };
    private static readonly uint Exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint Effect = RegisterClipboardFormat("Preferred DropEffect");
    public uint Sequence => GetClipboardSequenceNumber();
    public Task<ClipboardSnapshot?> ReadAsync(uint expected, CancellationToken token) =>
        (_reader ??= new(() => new FlyingMouseClipboardNative())).ReadAsync(expected, token);
    public Task<IFlyingMouseClipboardWrite> PrepareAsync(ClipboardSnapshot snapshot, CancellationToken token)
    {
        IntPtr owner = _window.Handle;
        return (_reader ??= new(() => new FlyingMouseClipboardNative())).RunAsync(_ => Prepare(snapshot, owner), token);
    }
    public ClipboardSnapshot? Read(uint expected)
    {
        if (!OpenClipboard(_window.Handle)) throw new System.Runtime.InteropServices.ExternalException("剪贴板暂时被其他应用占用。");
        try
        {
            if (Sequence != expected || IsClipboardFormatAvailable(Exclude)) return null;
            if (IsClipboardFormatAvailable(15))
            {
                IntPtr drop = GetClipboardData(15); uint count = DragQueryFile(drop, uint.MaxValue, null, 0);
                if (count is 0 or > ClipboardBundle.MaxEntries) throw new InvalidDataException("剪贴板文件超过 4096 项。");
                var paths = new string[count];
                for (uint i = 0; i < count; i++)
                {
                    uint length = DragQueryFile(drop, i, null, 0);
                    if (length is 0 or > 30000) throw new InvalidDataException("剪贴板文件路径无效。");
                    var text = new StringBuilder((int)length + 1); DragQueryFile(drop, i, text, (uint)text.Capacity); paths[i] = text.ToString();
                }
                return Sequence == expected ? new(ClipboardKind.Files, new Dictionary<string, byte[]>(), paths) : null;
            }
            var result = new Dictionary<string, byte[]>(); long total = 0;
            foreach (var (name, format) in Formats)
            {
                // Send one image representation; the receiver regenerates consistent native formats.
                if (name is "png" or "dibv5" or "dib" && result.Keys.Any(k => k is "png" or "dibv5" or "dib")) continue;
                if (!IsClipboardFormatAvailable(format)) continue;
                IntPtr data = GetClipboardData(format); ulong size = GlobalSize(data).ToUInt64();
                long limit = name is "text" or "html" or "rtf" ? 4 * 1024 * 1024 : ClipboardBundle.MaxContent;
                if (size == 0 || size > (ulong)limit || total + (long)size > ClipboardBundle.MaxContent) throw new InvalidDataException("剪贴板内容超过大小上限。");
                IntPtr pointer = GlobalLock(data); if (pointer == IntPtr.Zero) throw new IOException("无法读取剪贴板。");
                var bytes = new byte[(int)size]; try { Marshal.Copy(pointer, bytes, 0, bytes.Length); } finally { GlobalUnlock(data); }
                // Global allocations can include padding beyond a text terminator.
                if (name == "text")
                {
                    int end = 0; while (end + 1 < bytes.Length && (bytes[end] != 0 || bytes[end + 1] != 0)) end += 2;
                    if (end + 1 >= bytes.Length) throw new InvalidDataException("Unicode 剪贴板缺少终止符。");
                    Array.Resize(ref bytes, end + 2);
                }
                try { ClipboardBundle.ValidateContent(name, bytes); }
                catch (InvalidDataException) when (name is "dib" or "dibv5" or "png") { continue; }
                total += bytes.Length; result.Add(name, bytes);
            }
            return result.Count > 0 && Sequence == expected ? new(ClipboardKind.Content, result, []) : null;
        }
        finally { CloseClipboard(); }
    }
    public bool TryWrite(ClipboardSnapshot snapshot, uint expected)
    {
        using var prepared = Prepare(snapshot, _window.Handle);
        return prepared.TryWrite(expected);
    }
    public bool TryClear(uint expected)
    {
        if (!OpenClipboard(_window.Handle)) return false;
        try { return Sequence == expected && EmptyClipboard(); }
        finally { CloseClipboard(); }
    }
    private static IFlyingMouseClipboardWrite Prepare(ClipboardSnapshot snapshot, IntPtr owner)
    {
        var prepared = new List<(uint Format, IntPtr Handle)>();
        try
        {
            void Prepare(uint format, byte[] bytes)
            {
                IntPtr handle = GlobalAlloc(0x42, (UIntPtr)bytes.Length);
                if (handle == IntPtr.Zero) throw new IOException("无法准备剪贴板内存。");
                IntPtr pointer = GlobalLock(handle);
                if (pointer == IntPtr.Zero) { GlobalFree(handle); throw new IOException("无法准备剪贴板内存。"); }
                try { Marshal.Copy(bytes, 0, pointer, bytes.Length); } finally { GlobalUnlock(handle); }
                prepared.Add((format, handle));
            }
            if (snapshot.Kind == ClipboardKind.Files)
            {
                if (snapshot.Paths.Length == 0) return new PreparedWrite(owner, prepared);
                byte[] paths = Encoding.Unicode.GetBytes(string.Join('\0', snapshot.Paths) + "\0\0");
                byte[] drop = new byte[20 + paths.Length]; BitConverter.GetBytes(20).CopyTo(drop, 0); BitConverter.GetBytes(1).CopyTo(drop, 16); paths.CopyTo(drop, 20);
                Prepare(15, drop); Prepare(Effect, BitConverter.GetBytes(1));
            }
            else foreach (var (name, bytes) in FlyingMouseClipboardImage.Normalize(snapshot.Formats)) { ClipboardBundle.ValidateContent(name, bytes); Prepare(Formats[name], bytes); }
            return new PreparedWrite(owner, prepared);
        }
        catch { foreach (var item in prepared) if (item.Handle != IntPtr.Zero) GlobalFree(item.Handle); throw; }
    }
    private sealed class PreparedWrite(IntPtr owner, List<(uint Format, IntPtr Handle)> prepared) : IFlyingMouseClipboardWrite
    {
        public bool TryWrite(uint expected)
        {
            if (prepared.Count == 0 || !OpenClipboard(owner)) return false;
            try
            {
                // The sequence check and replacement occur under the same native lock.
                if (GetClipboardSequenceNumber() != expected || !EmptyClipboard()) return false;
                for (int i = 0; i < prepared.Count; i++)
                {
                    var item = prepared[i];
                    if (SetClipboardData(item.Format, item.Handle) == IntPtr.Zero) throw new IOException("系统拒绝写入剪贴板。");
                    prepared[i] = (item.Format, IntPtr.Zero);
                }
                return true;
            }
            finally { CloseClipboard(); }
        }
        public void Dispose()
        { foreach (var item in prepared) if (item.Handle != IntPtr.Zero) GlobalFree(item.Handle); prepared.Clear(); }
    }
    public void Dispose()
    {
        if (_listening) RemoveClipboardFormatListener(_window.Handle);
        _reader?.Dispose(); _window.Dispose();
    }
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder? text, uint length);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
}
