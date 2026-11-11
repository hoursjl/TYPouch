using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;

namespace TYSearch.App.Search;

public sealed record FileActionResult(bool Success, string? Error);

// Call from the WPF STA thread; Shell owns conflict, permission and progress dialogs.
public static class FileActionService
{
    internal static string ExplorerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    public static FileActionResult CopyPath(string path) => Execute(() =>
    {
        var fullPath = ExistingPath(path);
        RequireSta();
        Clipboard.SetText(fullPath);
        return new(true, null);
    });

    public static FileActionResult CopyFile(string path) => Execute(() =>
    {
        var fullPath = ExistingPath(path);
        RequireSta();
        var data = new DataObject();
        data.SetFileDropList(new StringCollection { fullPath });
        // CF_HDROP plus DWORD DROPEFFECT_COPY is Explorer's file-copy contract.
        using var effect = new MemoryStream(new byte[] { 1, 0, 0, 0 }, false);
        data.SetData("Preferred DropEffect", effect);
        Clipboard.SetDataObject(data, true);
        return new(true, null);
    });

    public static FileActionResult OpenContainingFolder(string path) => Execute(() =>
    {
        var fullPath = ExistingPath(path);
        var start = ExplorerStartInfo(fullPath, true);
        using var process = System.Diagnostics.Process.Start(start);
        return new(true, null);
    });

    internal static System.Diagnostics.ProcessStartInfo ExplorerStartInfo(string path, bool select)
    {
        var start = new System.Diagnostics.ProcessStartInfo(ExplorerPath) { UseShellExecute = true };
        // Explorer parses commas itself; quote the selected path separately from its switch.
        if (select) start.Arguments = "/select,\"" + path + "\"";
        else start.ArgumentList.Add(path);
        return start;
    }

    public static FileActionResult Move(string path, string targetDirectory) => Execute(() =>
    {
        var source = ExistingPath(path);
        var target = ExistingPath(targetDirectory);
        if (!Directory.Exists(target)) return new(false, "目标必须是已存在的文件夹。");
        if (string.Equals(Path.GetDirectoryName(source), target, StringComparison.OrdinalIgnoreCase))
            return new(false, "项目已在目标文件夹中。");
        if (Directory.Exists(source) && (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            return new(false, "不能将文件夹移动到自身或其子文件夹。");
        return ShellOperation(source, target);
    });

    public static FileActionResult DeleteToRecycleBin(string path) => Execute(() => ShellOperation(ExistingPath(path), null));

    internal static string ExistingPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.IndexOf('\0') >= 0)
            throw new ArgumentException("请选择有效的完整文件路径。");
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // Do not interpret device paths as ordinary file-system items.
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("不支持设备路径。");
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) throw new FileNotFoundException();
        return fullPath;
    }

    internal static FileActionResult Execute(Func<FileActionResult> action)
    {
        try { return action(); }
        catch (OperationCanceledException) { return new(false, "操作已取消。"); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return new(false, "路径或操作无效，请选择有效的完整路径。"); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException) { return new(false, "没有权限执行此操作。"); }
        catch (FileNotFoundException) { return new(false, "文件或文件夹不存在，可能已移动或删除。"); }
        catch (DirectoryNotFoundException) { return new(false, "文件夹不存在，可能已移动或删除。"); }
        catch (COMException ex) when (ex.HResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004))
        { return new(false, "操作已取消。"); }
        catch (Exception ex) when (ex is IOException or Win32Exception or ExternalException or InvalidOperationException)
        { return new(false, "操作失败，请检查文件占用、关联程序、剪贴板或访问权限。"); }
    }

    private static void RequireSta()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("A Windows STA thread is required.");
    }

    private static FileActionResult ShellOperation(string source, string? target)
    {
        RequireSta();
        if (string.Equals(source, Path.GetPathRoot(source), StringComparison.OrdinalIgnoreCase))
            return new(false, "不能移动或删除磁盘根目录。");
        IFileOperation? operation = null;
        IShellItem? item = null;
        IShellItem? destination = null;
        var sink = new OperationSink(target is null);
        try
        {
            operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!)!;
            // Never suppress Windows conflict/permission UI or enable permanent-delete fallback.
            operation.SetOperationFlags(0x20000000u | (target is null ? 0x00080000u : 0u));
            var iid = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(source, IntPtr.Zero, ref iid, out item));
            if (target is null) operation.DeleteItem(item, sink);
            else
            {
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(target, IntPtr.Zero, ref iid, out destination));
                operation.MoveItem(item, destination, null, sink);
            }
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out var aborted);
            if (sink.RecycleRefused) return new(false, "此项目无法安全放入回收站，已取消删除。");
            if (aborted || sink.ItemResult is null) return new(false, "操作已取消或跳过。");
            Marshal.ThrowExceptionForHR(sink.ItemResult.Value);
            // Shell also returns positive success codes; skipped items remain at the source.
            if (File.Exists(source) || Directory.Exists(source)) return new(false, "操作已取消、跳过或未完成。");
            return new(true, null);
        }
        finally
        {
            if (destination is not null) Marshal.ReleaseComObject(destination);
            if (item is not null) Marshal.ReleaseComObject(item);
            if (operation is not null) Marshal.ReleaseComObject(operation);
            GC.KeepAlive(sink);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog([MarshalAs(UnmanagedType.IUnknown)] object dialog);
        void SetProperties([MarshalAs(UnmanagedType.IUnknown)] object properties);
        void SetOwnerWindow(IntPtr window);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);
        void RenameItems([MarshalAs(UnmanagedType.IUnknown)] object items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink sink);
        void MoveItems([MarshalAs(UnmanagedType.IUnknown)] object items, IShellItem destination);
        void CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink sink);
        void CopyItems([MarshalAs(UnmanagedType.IUnknown)] object items, IShellItem destination);
        void DeleteItem(IShellItem item, IFileOperationProgressSink sink);
        void DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object items);
        void NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created);
        [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class OperationSink(bool recycling) : IFileOperationProgressSink
    {
        public int? ItemResult { get; private set; }
        public bool RecycleRefused { get; private set; }
        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string name) => 0;
        public int PostRenameItem(uint flags, IShellItem item, string name, int result, IShellItem? created) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string? name) => 0;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string? name, int result, IShellItem? created) { ItemResult = result; return 0; }
        public int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string? name) => 0;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string? name, int result, IShellItem? created) => 0;
        public int PreDeleteItem(uint flags, IShellItem item)
        {
            // Veto any Shell attempt that is not explicitly marked for recycling.
            RecycleRefused = recycling && (flags & 0x80u) == 0;
            return RecycleRefused ? unchecked((int)0x80004004) : 0;
        }
        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created) { ItemResult = result; return 0; }
        public int PreNewItem(uint flags, IShellItem destination, string name) => 0;
        public int PostNewItem(uint flags, IShellItem destination, string name, string? template, uint attributes, int result, IShellItem? created) => 0;
        public int UpdateProgress(uint total, uint completed) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }
}
