using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace TYSearch.App.Screenshot;

internal static class CaptureOutputService
{
    internal const string ImageFileFilter = "PNG 图片|*.png|JPEG 图片|*.jpg;*.jpeg|BMP 图片|*.bmp";
    public static void CopyText(string text)
    {
        try { Clipboard.SetDataObject(text, true); }
        catch (ExternalException) { throw new InvalidOperationException("剪贴板正被占用，请松开 C 后重试。"); }
    }

    public static Task CopyAsync(BitmapSource image)
    {
        // A single persistent clipboard transaction cannot later overwrite a newer user copy.
        using var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(png);
        png.Position = 0;
        var data = new DataObject();
        data.SetImage(image);
        data.SetData("PNG", png);
        try { Clipboard.SetDataObject(data, true); }
        catch (ExternalException) { throw new InvalidOperationException("剪贴板正被占用，请稍后再次点击复制。"); }
        return Task.CompletedTask;
    }

    public static void Save(BitmapSource image, string path)
    {
        var extension = Path.GetExtension(path);
        BitmapEncoder encoder = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
            ".bmp" => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };
        encoder.Frames.Add(BitmapFrame.Create(image));
        // Replace only after a complete image has reached the destination volume.
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, ".tysearch-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { encoder.Save(stream); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
