using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

// Keep real filesystem sources readable until their immutable archive has been prepared.
internal sealed class FlyingMouseDragFiles : IDisposable
{
    internal string[] Paths { get; }
    private readonly List<IDisposable> _handles = [];
    private readonly List<(string Name, FileStream? File)> _entries = [];
    private FlyingMouseDragFiles(string[] paths) => Paths = paths;
    internal static FlyingMouseDragFiles Capture(string[] paths, CancellationToken token, bool allowShortcuts = false)
    {
        if (paths.Length is < 1 or > ClipboardBundle.MaxEntries) throw new InvalidDataException("拖放文件数量超限。");
        var captured = new FlyingMouseDragFiles(paths.Select(Path.GetFullPath).ToArray());
        int count = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            void Pin(string path, string name)
            {
                token.ThrowIfCancellationRequested(); ClipboardBundle.AssertLocalPath(path);
                ClipboardBundle.ValidateName(name, allowShortcuts);
                if (!seen.Add(path) || ++count > ClipboardBundle.MaxEntries) throw new InvalidDataException("拖放项目重复或超过 4096 项。");
                if (Directory.Exists(path))
                {
                    var handle = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    if (handle.IsInvalid) { handle.Dispose(); throw new IOException("无法锁定拖放目录。"); }
                    captured._handles.Add(handle);
                    captured._entries.Add((name + "/", null));
                    foreach (var child in Directory.EnumerateFileSystemEntries(path)) Pin(child, name + "/" + Path.GetFileName(child));
                }
                else
                {
                    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    captured._handles.Add(stream);
                    captured._entries.Add((name, stream));
                }
            }
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in captured.Paths)
            {
                string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                if (!roots.Add(name)) throw new InvalidDataException("拖放根项目不能重名。");
                Pin(path, name);
            }
            return captured;
        }
        catch { captured.Dispose(); throw; }
    }
    internal ClipboardBundle Archive(string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory); ClipboardBundle.AssertLocalPath(directory);
        string path = Path.Combine(directory, "bundle.zip");
        try
        {
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
                foreach (var entry in _entries)
                {
                    token.ThrowIfCancellationRequested();
                    var item = zip.CreateEntry("files/" + entry.Name, CompressionLevel.NoCompression);
                    if (entry.File is { } file)
                    {
                        file.Position = 0;
                        using var destination = item.Open();
                        ClipboardBundle.CopyExact(file, destination, file.Length, token);
                    }
                }
            using var input = File.OpenRead(path);
            return new(Guid.NewGuid(), ClipboardKind.Files, path, input.Length, Convert.ToHexString(SHA256.HashDataAsync(input, token).GetAwaiter().GetResult()));
        }
        catch { File.Delete(path); throw; }
    }
    public void Dispose() { foreach (var handle in _handles) handle.Dispose(); _handles.Clear(); }

    internal static int CopyTo(ClipboardBundle bundle, string destination, CancellationToken token) =>
        CopyTo(destination, token, staging => ClipboardBundle.Extract(bundle.Path, staging, ClipboardKind.Files, token).Paths);

    internal static int CopyLocalTo(string[] paths, string destination, CancellationToken token)
    {
        using var captured = Capture(paths, token, allowShortcuts: true);
        return CopyTo(destination, token, staging =>
        {
            Directory.CreateDirectory(staging);
            foreach (var (name, file) in captured._entries)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(staging, name.Replace('/', Path.DirectorySeparatorChar));
                if (file is null) Directory.CreateDirectory(path);
                else
                {
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    ClipboardBundle.CopyExact(file, output, file.Length, token);
                }
            }
            return paths.Select(path => Path.Combine(staging, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)))).ToArray();
        });
    }

    private static int CopyTo(string destination, CancellationToken token, Func<string, string[]> prepare)
    {
        destination = Path.GetFullPath(destination); ClipboardBundle.AssertLocalPath(destination);
        if (!Directory.Exists(destination)) throw new DirectoryNotFoundException();
        string staging = Path.Combine(destination, ".typouch-copy-" + Guid.NewGuid().ToString("N"));
        int count = 0;
        try
        {
            foreach (string source in prepare(staging))
            {
                token.ThrowIfCancellationRequested(); ClipboardBundle.AssertLocalPath(destination);
                bool folder = Directory.Exists(source);
                string original = Path.GetFileName(source), extension = folder ? "" : Path.GetExtension(original);
                string stem = original[..(original.Length - extension.Length)];
                for (int suffix = 1; ; suffix++)
                {
                    if (suffix > 10000) throw new IOException("目标目录的同名项目过多。");
                    string target = Path.Combine(destination, suffix == 1 ? original : $"{stem} ({suffix}){extension}");
                    if (File.Exists(target) || Directory.Exists(target)) continue;
                    try
                    {
                        // Moves stay on the destination volume and never replace existing user files.
                        if (folder) Directory.Move(source, target); else File.Move(source, target, false);
                        count++; break;
                    }
                    catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
                }
            }
            return count;
        }
        catch (Exception e) when (count > 0 && (e is IOException or OperationCanceledException or UnauthorizedAccessException))
        { throw new IOException($"已复制 {count} 项，其余项目未完成。", e); }
        finally { FlyingMouseClipboardCache.Remove(staging); }
    }
    internal static IDisposable PinDirectory(string path)
    {
        ClipboardBundle.AssertLocalPath(path);
        var handles = new List<SafeFileHandle>();
        try
        {
            for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            {
                var handle = CreateFile(current, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw new IOException("目标目录已变化或无法访问。"); }
                handles.Add(handle);
            }
            ClipboardBundle.AssertLocalPath(path);
            return new DirectoryLease(handles);
        }
        catch { foreach (var handle in handles) handle.Dispose(); throw; }
    }
    private sealed class DirectoryLease(List<SafeFileHandle> handles) : IDisposable
    { public void Dispose() { foreach (var handle in handles) handle.Dispose(); } }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
