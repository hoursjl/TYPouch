using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TYSearch.Web;

namespace TYSearch.App.Search;

// Built-in brand assets are local resources; displaying a logo never contacts an engine.
internal static class SearchEngineIconProvider
{
    private static readonly Dictionary<string, ImageSource> BuiltIn = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource Get(SearchEngine engine)
    {
        if (engine.Id is "bing" or "baidu" or "google")
        {
            if (!BuiltIn.TryGetValue(engine.Id, out var image))
            {
                image = engine.Id == "google" ? GoogleIcon() : LoadResource(engine.Id);
                BuiltIn[engine.Id] = image;
            }
            return image;
        }
        // Custom icons must be local files; remote and UNC URIs are never fetched.
        try
        {
            if (!string.IsNullOrWhiteSpace(engine.IconPath) && Path.IsPathFullyQualified(engine.IconPath)
                && !engine.IconPath.StartsWith(@"\\", StringComparison.Ordinal)
                && new DriveInfo(Path.GetPathRoot(engine.IconPath)!).DriveType != DriveType.Network
                && new FileInfo(engine.IconPath) is { Exists: true, Length: <= 2097152 })
            {
                using var stream = File.OpenRead(engine.IconPath);
                var bitmap = new BitmapImage();
                bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream;
                bitmap.EndInit(); bitmap.Freeze(); return bitmap;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        if (!BuiltIn.TryGetValue("custom", out var fallback)) BuiltIn["custom"] = fallback = GlobeIcon();
        return fallback;
    }

    private static ImageSource LoadResource(string id)
    {
        var bitmap = new BitmapImage(new Uri($"pack://application:,,,/TYSearch;component/Assets/SearchEngines/{id}.ico"));
        bitmap.Freeze(); return bitmap;
    }

    private static DrawingImage GoogleIcon()
    {
        var group = new DrawingGroup();
        Add(group, "#4285F4", "M21.6,12.23 C21.6,11.52 21.54,10.84 21.42,10.18 L12,10.18 L12,14.05 L17.38,14.05 C17.15,15.3 16.44,16.36 15.38,17.07 L15.38,19.58 L18.61,19.58 C20.5,17.84 21.6,15.28 21.6,12.23Z");
        Add(group, "#34A853", "M12,22 C14.7,22 16.96,21.1 18.61,19.58 L15.38,17.07 C14.48,17.67 13.33,18.04 12,18.04 C9.39,18.04 7.17,16.28 6.38,13.91 L3.04,13.91 L3.04,16.5 C4.69,19.77 8.08,22 12,22Z");
        Add(group, "#FBBC05", "M6.38,13.91 C6.18,13.31 6.07,12.67 6.07,12 C6.07,11.33 6.18,10.69 6.38,10.09 L6.38,7.5 L3.04,7.5 C2.36,8.85 2,10.38 2,12 C2,13.62 2.36,15.15 3.04,16.5Z");
        Add(group, "#EA4335", "M12,5.96 C13.47,5.96 14.79,6.47 15.83,7.47 L18.7,4.6 C16.96,2.98 14.7,2 12,2 C8.08,2 4.69,4.23 3.04,7.5 L6.38,10.09 C7.17,7.72 9.39,5.96 12,5.96Z");
        return Freeze(group);
    }

    private static void Add(DrawingGroup group, string color, string path) => group.Children.Add(
        new GeometryDrawing(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), null, Geometry.Parse(path)));

    private static DrawingImage GlobeIcon()
    {
        var group = new DrawingGroup();
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x72, 0x82, 0x99)), 1.6);
        group.Children.Add(new GeometryDrawing(null, pen, new EllipseGeometry(new Point(12, 12), 9, 9)));
        group.Children.Add(new GeometryDrawing(null, pen, new EllipseGeometry(new Point(12, 12), 4, 9)));
        group.Children.Add(new GeometryDrawing(null, pen, Geometry.Parse("M3,12 L21,12 M5,7.5 L19,7.5 M5,16.5 L19,16.5")));
        return Freeze(group);
    }

    private static DrawingImage Freeze(DrawingGroup group)
    {
        group.Freeze(); var image = new DrawingImage(group); image.Freeze(); return image;
    }
}
