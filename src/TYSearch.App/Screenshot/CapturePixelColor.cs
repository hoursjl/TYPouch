using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TYSearch.App.Screenshot;

internal static class CapturePixelColor
{
    public static Color? At(BitmapSource image, Point point)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || point.X < 0 || point.Y < 0 ||
            point.X > image.PixelWidth || point.Y > image.PixelHeight || image.PixelWidth < 1 || image.PixelHeight < 1) return null;
        // Selection coordinates can reach the exclusive right and bottom boundary.
        var region = new Int32Rect((int)Math.Min(Math.Floor(point.X), image.PixelWidth - 1),
            (int)Math.Min(Math.Floor(point.Y), image.PixelHeight - 1), 1, 1);
        var pixels = new byte[4];
        if (image.Format == PixelFormats.Bgr32 || image.Format == PixelFormats.Bgra32)
            image.CopyPixels(region, pixels, 4, 0);
        else
        {
            // Convert one pixel, avoiding a full-desktop allocation on every mouse move.
            var pixel = new FormatConvertedBitmap(new CroppedBitmap(image, region), PixelFormats.Bgra32, null, 0);
            pixel.CopyPixels(pixels, 4, 0);
        }
        return Color.FromRgb(pixels[2], pixels[1], pixels[0]);
    }

    public static string Hex(Color color) => string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");
}
