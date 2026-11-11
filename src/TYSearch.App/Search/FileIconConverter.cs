using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using TYSearch.Core.Searching;

namespace TYSearch.App.Search;

public sealed class FileIconConverter : IValueConverter
{
    private const int CacheLimit = 2048;
    private static readonly ConcurrentDictionary<string, Lazy<ImageSource?>> Icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<ImageSource?>> TypeIcons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentQueue<string> CacheOrder = new();
    private static readonly SemaphoreSlim Workers = new(4, 4);
    private static readonly ImageSource FilePlaceholder = CreatePlaceholder(false);
    private static readonly ImageSource FolderPlaceholder = CreatePlaceholder(true);

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is SearchHit hit) return GetIcon(hit.FullPath, hit.IsFolder);
        if (value is not string path || string.IsNullOrWhiteSpace(path)) return null;
        // Folder metadata comes from the index.
        bool isFolder = parameter is true;
        return GetIcon(path, isFolder);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    public static ImageSource? GetIcon(string path, bool isFolder)
    {
        try
        {
            // Direct network results retain type icons; local Shell handlers own their icon sources.
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                return GetDefaultIcon(path, isFolder);
            var fullPath = Path.GetFullPath(path);
            if (new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Network)
                return GetDefaultIcon(path, isFolder);
            // File edits invalidate immediately; a minute bucket also refreshes indirect icon resources.
            var key = (isFolder ? "directory|" : "file|") + fullPath + "|" +
                File.GetLastWriteTimeUtc(fullPath).Ticks + "|" + DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;
            var pending = new Lazy<ImageSource?>(() => LoadIcon(fullPath, isFolder, false) ?? GetDefaultIcon(path, isFolder));
            var cached = Icons.GetOrAdd(key, pending);
            if (ReferenceEquals(cached, pending))
            {
                CacheOrder.Enqueue(key);
                while (Icons.Count > CacheLimit && CacheOrder.TryDequeue(out var oldest)) Icons.TryRemove(oldest, out _);
            }
            return cached.Value;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or ExternalException or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
        { return GetDefaultIcon(path, isFolder); }
    }

    public static ImageSource? GetDefaultIcon(string path, bool isFolder)
    {
        try
        {
            var extension = isFolder ? "<directory>" : Path.GetExtension(path);
            return TypeIcons.GetOrAdd(extension, _ => new Lazy<ImageSource?>(() =>
                LoadIcon(isFolder ? "folder" : "file" + extension, isFolder, true) ?? LoadIcon("file", false, true))).Value;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or ExternalException or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
        { return null; }
    }

    // Layout must never enter a Shell/COM call or wait for another icon request.
    public static ImageSource GetPlaceholderIcon(string path, bool isFolder)
    {
        try
        {
            var key = isFolder ? "<directory>" : Path.GetExtension(path);
            if (TypeIcons.TryGetValue(key, out var cached) && cached.IsValueCreated && cached.Value is { } image)
                return image;
        }
        catch (ArgumentException) { }
        return isFolder ? FolderPlaceholder : FilePlaceholder;
    }

    private static ImageSource CreatePlaceholder(bool folder)
    {
        var geometry = Geometry.Parse(folder
            ? "M1,4 L6,4 L8,6 L15,6 L15,14 L1,14 Z"
            : "M3,1 L10,1 L14,5 L14,15 L3,15 Z M10,1 L10,5 L14,5");
        var drawing = new GeometryDrawing(new SolidColorBrush(Color.FromRgb(186, 193, 202)),
            new Pen(new SolidColorBrush(Color.FromRgb(123, 132, 144)), 1), geometry);
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    public static async Task<ImageSource?> GetIconAsync(string path, bool isFolder, CancellationToken cancellationToken = default)
    {
        await Workers.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => GetIcon(path, isFolder), cancellationToken).ConfigureAwait(false); }
        finally { Workers.Release(); }
    }

    private static ImageSource? LoadIcon(string name, bool isFolder, bool useFileAttributes)
    {
        var info = new ShellFileInfo();
        var initialized = CoInitializeEx(IntPtr.Zero, 2);
        try
        {
            // Actual paths preserve executable, shortcut and customized folder icons; never request thumbnails.
            var flags = 0x100u | 0x1u | (useFileAttributes ? 0x10u : 0u);
            if (SHGetFileInfo(name, isFolder ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == IntPtr.Zero || info.Icon == IntPtr.Zero)
                return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally
        {
            if (info.Icon != IntPtr.Zero) DestroyIcon(info.Icon);
            if (initialized >= 0) CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
