using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TYSearch.App.Tray;

public static class TrayGlyph
{
    private const int FrameSize = 256;
    private const int FrameCount = 8;
    private static readonly Lazy<Bitmap> Frames = new(LoadFrames);

    public static Bitmap Render(int size, int unread, int pending)
        => RenderWithAccent(size, unread, pending, Color.Empty);

    // Keep the theme-accent signature for existing callers.
    public static Bitmap RenderWithAccent(int size, int unread, int pending, Color accent)
        => RenderAnimationFrame(size, unread, pending, 0);

    public static Bitmap RenderFrame(int size, int unread, int pending, Color accent, bool attentionFrame)
        => RenderAnimationFrame(size, unread, pending, attentionFrame ? 1 : 0);

    public static Bitmap RenderAnimationFrame(int size, int unread, int pending, int frameIndex)
    {
        size = Math.Clamp(size, 16, 128);
        frameIndex = Math.Clamp(frameIndex, 0, FrameCount - 1);
        var image = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(image);
        g.CompositingMode = CompositingMode.SourceOver;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(Frames.Value, new Rectangle(0, 0, size, size),
            frameIndex * FrameSize, 0, FrameSize, FrameSize, GraphicsUnit.Pixel);

        if (unread > 0 || pending > 0)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 48f, size / 48f);
            DrawBadge(g, unread > 0);
        }

        return image;
    }

    public static Icon CreateIcon(int size, int unread, int pending, Color? accent = null, bool attentionFrame = false)
        => CreateFrameIcon(size, unread, pending, attentionFrame ? 1 : 0);

    public static Icon CreateFrameIcon(int size, int unread, int pending, int frameIndex)
    {
        using var bitmap = RenderAnimationFrame(size, unread, pending, frameIndex);
        var handle = bitmap.GetHicon();
        try { using var borrowed = Icon.FromHandle(handle); return (Icon)borrowed.Clone(); }
        finally { DestroyIcon(handle); }
    }

    private static Bitmap LoadFrames()
    {
        using var stream = typeof(TrayGlyph).Assembly.GetManifestResourceStream("TYSearch.App.Assets.PouchFrames.png")
            ?? throw new InvalidOperationException("Pouch animation resource is missing.");
        using var bitmap = new Bitmap(stream);
        return new Bitmap(bitmap);
    }

    private static void DrawBadge(Graphics g, bool message)
    {
        using var background = new SolidBrush(message ? Color.FromArgb(255, 248, 229) : Color.FromArgb(35, 135, 126));
        using var border = new Pen(message ? Color.FromArgb(122, 38, 52) : Color.FromArgb(227, 245, 232), 1.4f);
        g.FillEllipse(background, 35, 1, 12, 12);
        g.DrawEllipse(border, 35, 1, 12, 12);
        using var mark = new Pen(message ? Color.FromArgb(166, 59, 68) : Color.White, 1.5f)
        { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (message)
        {
            g.DrawRectangle(mark, 38, 4.5f, 6, 4.5f);
            g.DrawLine(mark, 38, 4.5f, 41, 7);
            g.DrawLine(mark, 41, 7, 44, 4.5f);
        }
        else
        {
            g.DrawLine(mark, 41, 3.5f, 41, 9);
            g.DrawLine(mark, 38.7f, 6.8f, 41, 9);
            g.DrawLine(mark, 41, 9, 43.3f, 6.8f);
        }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
