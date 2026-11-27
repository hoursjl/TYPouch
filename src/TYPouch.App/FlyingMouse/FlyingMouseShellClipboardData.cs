using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Threading;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed record FlyingMouseShellClipboardEntry(string Path, bool Directory, long Length)
{
    internal const int ChunkSize = 24;

    internal static FlyingMouseShellClipboardEntry[] Describe(string[] roots, CancellationToken token)
    {
        var entries = new List<FlyingMouseShellClipboardEntry>();
        foreach (string root in roots)
            Add(root, System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(root)));
        var result = entries.ToArray();
        Validate(result);
        return result;

        void Add(string source, string relative)
        {
            token.ThrowIfCancellationRequested();
            ClipboardBundle.AssertLocalPath(source);
            ValidateName(relative);
            if (entries.Count == ClipboardBundle.MaxEntries) throw new InvalidDataException("剪贴板文件项目过多。");
            bool directory = System.IO.Directory.Exists(source);
            entries.Add(new(relative, directory, directory ? 0 : new FileInfo(source).Length));
            if (directory)
                foreach (string child in System.IO.Directory.EnumerateFileSystemEntries(source))
                    Add(child, relative + "/" + System.IO.Path.GetFileName(child));
        }
    }

    internal static void Validate(FlyingMouseShellClipboardEntry[] items)
    {
        if (items.Length is 0 or > ClipboardBundle.MaxEntries) throw new InvalidDataException("剪贴板文件项目数量无效。");
        var paths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item?.Path is null) throw new InvalidDataException("剪贴板文件路径为空。");
            ValidateName(item.Path);
            if (item.Length < 0 || item.Directory && item.Length != 0 || !paths.TryAdd(item.Path, item.Directory))
                throw new InvalidDataException("剪贴板文件信息无效或重复。");
            int delimiter = item.Path.LastIndexOf('/');
            if (delimiter >= 0 && (!paths.TryGetValue(item.Path[..delimiter], out bool directory) || !directory))
                throw new InvalidDataException("剪贴板文件缺少父目录。");
        }
    }

    private static void ValidateName(string path)
    {
        // FILEDESCRIPTORW has a 260-character filename field including its terminator.
        if (path.Length >= 260) throw new InvalidDataException("此文件路径过长，请用 Ctrl+V 粘贴。");
        ClipboardBundle.ValidateName(path, allowShortcuts: true);
    }
}

[ComVisible(true), Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IFlyingMouseShellDataAsync
{
    [PreserveSig] int SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool enabled);
    [PreserveSig] int GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool enabled);
    [PreserveSig] int StartOperation(IntPtr bindContext);
    [PreserveSig] int InOperation([MarshalAs(UnmanagedType.Bool)] out bool running);
    [PreserveSig] int EndOperation(int result, IntPtr bindContext, uint effects);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class FlyingMouseShellClipboardData : IDataObject, IFlyingMouseShellDataAsync
{
    private const int InvalidFormat = unchecked((int)0x80040064);
    private const int ClipboardUnavailable = unchecked((int)0x80004004);
    private static readonly short Descriptor = RegisterClipboardFormat("FileGroupDescriptorW");
    private static readonly short Contents = RegisterClipboardFormat("FileContents");
    private static readonly short CopyEffect = RegisterClipboardFormat("Preferred DropEffect");
    private static readonly short PerformedEffect = RegisterClipboardFormat("Performed DropEffect");
    private static readonly short LogicalPerformedEffect = RegisterClipboardFormat("Logical Performed DropEffect");
    private static readonly short PasteSucceeded = RegisterClipboardFormat("Paste Succeeded");
    internal static readonly short Exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private readonly FlyingMouseShellClipboardEntry[] _entries;
    private readonly byte[] _descriptors;
    private readonly Func<string, Task<string?>> _open;
    private readonly Action<bool> _completed;
    private volatile bool _async = true;
    private volatile bool _inOperation;
    private volatile bool _reportedCopy;
    private int _finished;

    internal FlyingMouseShellClipboardData(FlyingMouseShellClipboardEntry[] entries, Func<string, Task<string?>> open, Action<bool> completed)
    {
        FlyingMouseShellClipboardEntry.Validate(entries);
        _entries = entries;
        _open = open;
        _completed = completed;
        _descriptors = BuildDescriptors(entries);
    }

    private static byte[] BuildDescriptors(FlyingMouseShellClipboardEntry[] entries)
    {
        const int descriptorSize = 592;
        var bytes = new byte[4 + descriptorSize * entries.Length];
        BitConverter.GetBytes(entries.Length).CopyTo(bytes, 0);
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            int offset = 4 + descriptorSize * index;
            BitConverter.GetBytes(entry.Directory ? 0x80000004u : 0x80000044u).CopyTo(bytes, offset);
            BitConverter.GetBytes(entry.Directory ? 0x10 : 0x80).CopyTo(bytes, offset + 36);
            BitConverter.GetBytes((uint)((ulong)entry.Length >> 32)).CopyTo(bytes, offset + 64);
            BitConverter.GetBytes(unchecked((uint)entry.Length)).CopyTo(bytes, offset + 68);
            Encoding.Unicode.GetBytes(entry.Path.Replace('/', '\\') + '\0').CopyTo(bytes, offset + 72);
        }
        return bytes;
    }

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT || format.ptd != IntPtr.Zero) return InvalidFormat;
        if (format.cfFormat == Contents)
            return (format.tymed & TYMED.TYMED_ISTREAM) != 0 &&
                (format.lindex == -1 || (uint)format.lindex < (uint)_entries.Length && !_entries[format.lindex].Directory) ? 0 : InvalidFormat;
        return (format.tymed & TYMED.TYMED_HGLOBAL) != 0 && (format.cfFormat == Descriptor || format.cfFormat == CopyEffect || format.cfFormat == Exclude)
            ? 0 : InvalidFormat;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        Marshal.ThrowExceptionForHR(QueryGetData(ref format));
        if (format.cfFormat == Contents)
        {
            if (format.lindex < 0) Marshal.ThrowExceptionForHR(InvalidFormat);
            var entry = _entries[format.lindex];
            try
            {
                string? file = WaitForFile(_open(entry.Path));
                if (file is null || new FileInfo(file).Length != entry.Length) Marshal.ThrowExceptionForHR(ClipboardUnavailable);
                Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(file!, 0x20, 0, false, IntPtr.Zero, out var stream));
                medium = new STGMEDIUM { tymed = TYMED.TYMED_ISTREAM, unionmember = stream };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            { throw new COMException("无法读取跨机剪贴板文件。", ClipboardUnavailable); }
            return;
        }
        byte[] bytes = format.cfFormat == Descriptor ? _descriptors : BitConverter.GetBytes(1);
        IntPtr handle = GlobalAlloc(2, (nuint)bytes.Length);
        if (handle == IntPtr.Zero) throw new OutOfMemoryException();
        IntPtr pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero) { GlobalFree(handle); throw new OutOfMemoryException(); }
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
        finally { GlobalUnlock(handle); }
        medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = handle };
    }

    private static string? WaitForFile(Task<string?> file)
    {
        // When OLE calls the clipboard STA, keep serving clipboard-owner messages during the transfer.
        if (!file.IsCompleted && Dispatcher.FromThread(Thread.CurrentThread) is { HasShutdownStarted: false } dispatcher)
        {
            var frame = new DispatcherFrame();
            _ = file.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, () => frame.Continue = false),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            if (!file.IsCompleted) throw new OperationCanceledException();
        }
        return file.GetAwaiter().GetResult();
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new NotImplementedException();
        var formats = new[] { Format(Descriptor, TYMED.TYMED_HGLOBAL), Format(Contents, TYMED.TYMED_ISTREAM),
            Format(CopyEffect, TYMED.TYMED_HGLOBAL), Format(Exclude, TYMED.TYMED_HGLOBAL) };
        Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)formats.Length, formats, out var enumerator));
        return enumerator;
    }

    public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release)
    {
        try
        {
            if (format.cfFormat != PerformedEffect && format.cfFormat != LogicalPerformedEffect && format.cfFormat != PasteSucceeded) return;
            if (medium.tymed != TYMED.TYMED_HGLOBAL || GlobalSize(medium.unionmember) < sizeof(int)) return;
            IntPtr pointer = GlobalLock(medium.unionmember);
            if (pointer == IntPtr.Zero) return;
            try { if ((Marshal.ReadInt32(pointer) & 1) != 0) _reportedCopy = true; }
            finally { GlobalUnlock(medium.unionmember); }
            // Explorer can report COPY through SetData without starting an asynchronous operation.
            if (_reportedCopy && !_inOperation) Finish(true);
        }
        finally { if (release) ReleaseStgMedium(ref medium); }
    }
    public int SetAsyncMode(bool enabled) { _async = enabled; return 0; }
    public int GetAsyncMode(out bool enabled) { enabled = _async; return 0; }
    public int StartOperation(IntPtr bindContext) { _inOperation = true; return 0; }
    public int InOperation(out bool running) { running = _inOperation; return 0; }
    public int EndOperation(int result, IntPtr bindContext, uint effects)
    {
        _inOperation = false;
        Finish(result >= 0 && (_reportedCopy || (effects & 1) != 0));
        return 0;
    }
    private void Finish(bool copied) { if (Interlocked.Exchange(ref _finished, 1) == 0) _completed(copied); }
    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new NotImplementedException();
    public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output) { output = default; return 0x40130; }
    public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection) { connection = 0; return unchecked((int)0x80040003); }
    public void DUnadvise(int connection) => throw new NotImplementedException();
    public int EnumDAdvise(out IEnumSTATDATA? enumerator) { enumerator = null; return unchecked((int)0x80040003); }
    private static FORMATETC Format(short format, TYMED medium) => new() { cfFormat = format, lindex = -1, tymed = medium, dwAspect = DVASPECT.DVASPECT_CONTENT };
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern short RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr handle);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("shell32.dll")] private static extern int SHCreateStdEnumFmtEtc(uint count, FORMATETC[] formats, out IEnumFORMATETC enumerator);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateStreamOnFileEx(string name, uint mode, uint attributes,
        [MarshalAs(UnmanagedType.Bool)] bool create, IntPtr template, out IntPtr stream);
}
