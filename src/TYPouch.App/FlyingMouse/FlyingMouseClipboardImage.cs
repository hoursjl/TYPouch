using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal static class FlyingMouseClipboardImage
{
    internal static IReadOnlyDictionary<string, byte[]> Normalize(IReadOnlyDictionary<string, byte[]> formats)
    {
        if (!formats.Keys.Any(k => k is "png" or "dib" or "dibv5")) return formats;
        foreach (var (name, bytes) in formats) ClipboardBundle.ValidateContent(name, bytes);
        byte[] pixels;
        int width, height;
        if (formats.TryGetValue("png", out var png))
        {
            // All advertised bitmap formats must describe the same decoded image.
            using var stream = new MemoryStream(png, false);
            try
            {
                var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                width = frame.PixelWidth; height = frame.PixelHeight;
                if (width <= 0 || height <= 0 || (long)width * height > 16000000) throw new InvalidDataException("剪贴板图片过大。");
                var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                pixels = new byte[checked(width * height * 4)]; image.CopyPixels(pixels, width * 4, 0);
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException or FileFormatException)
            { throw new InvalidDataException("剪贴板 PNG 无法解码。", ex); }
        }
        else
        {
            var dib = formats.TryGetValue("dibv5", out var v5) ? v5 : formats["dib"];
            int header = BitConverter.ToInt32(dib), signedHeight = BitConverter.ToInt32(dib, 8);
            width = BitConverter.ToInt32(dib, 4); height = Math.Abs(signedHeight);
            int bytesPerPixel = BitConverter.ToUInt16(dib, 14) / 8, stride = (width * bytesPerPixel + 3) & ~3;
            bool alpha = bytesPerPixel == 4 && header >= 108 && BitConverter.ToUInt32(dib, 52) == 0xff000000;
            int offset = checked(header + (int)BitConverter.ToUInt32(dib, 32) * 4);
            if (offset < header || (long)offset + (long)stride * height > dib.Length) throw new InvalidDataException("剪贴板位图数据不完整。");
            pixels = new byte[checked(width * height * 4)];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int source = offset + (signedHeight < 0 ? y : height - 1 - y) * stride + x * bytesPerPixel, target = (y * width + x) * 4;
                dib.AsSpan(source, 3).CopyTo(pixels.AsSpan(target));
                // BI_RGB's unused fourth byte is not a transparency channel.
                pixels[target + 3] = alpha ? dib[source + 3] : (byte)255;
            }
            using var stream = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
            encoder.Save(stream); png = stream.ToArray();
        }
        var result = formats.Where(p => p.Key is not ("png" or "dib" or "dibv5")).ToDictionary(p => p.Key, p => p.Value);
        var bitmap = new byte[checked(124 + pixels.Length)];
        void Set(int offset, uint value) => BitConverter.GetBytes(value).CopyTo(bitmap, offset);
        Set(0, 124); Set(4, (uint)width); Set(8, unchecked((uint)-height)); Set(12, 0x00200001); Set(16, 3);
        Set(20, (uint)pixels.Length); Set(40, 0xff0000); Set(44, 0xff00); Set(48, 0xff); Set(52, 0xff000000); Set(56, 0x73524742);
        pixels.CopyTo(bitmap, 124); result.Add("png", png); result.Add("dibv5", bitmap);
        int rgbStride = (width * 3 + 3) & ~3;
        long size = result.Values.Sum(b => (long)b.Length);
        if (size + 40L + (long)rgbStride * height <= ClipboardBundle.MaxContent)
        {
            var rgb = new byte[checked(40 + rgbStride * height)];
            BitConverter.GetBytes(40).CopyTo(rgb, 0); BitConverter.GetBytes(width).CopyTo(rgb, 4); BitConverter.GetBytes(-height).CopyTo(rgb, 8);
            BitConverter.GetBytes((ushort)1).CopyTo(rgb, 12); BitConverter.GetBytes((ushort)24).CopyTo(rgb, 14);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int source = (y * width + x) * 4, target = 40 + y * rgbStride + x * 3, alpha = pixels[source + 3];
                // Legacy RGB consumers receive the image composited on white.
                for (int c = 0; c < 3; c++) rgb[target + c] = (byte)((pixels[source + c] * alpha + 255 * (255 - alpha) + 127) / 255);
            }
            result.Add("dib", rgb);
        }
        if (size > ClipboardBundle.MaxContent) throw new InvalidDataException("剪贴板图片超过大小上限。");
        return result;
    }
}
