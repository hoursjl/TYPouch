using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TYPouch.App.Tray;

public static class TrayGlyph
{
    private const int FrameSize = 256;
    private const int FrameCount = 2;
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
        bool attention = unread > 0 || pending > 0;
        // The pouch and its badge share the same visible phase.
        if (!attention || frameIndex == 0)
            g.DrawImage(Frames.Value, new Rectangle(0, 0, size, size),
                0, 0, FrameSize, FrameSize, GraphicsUnit.Pixel);

        if (attention && frameIndex == 0)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 48f, size / 48f);
            DrawBadge(g, unread > 0, pending > 0);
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
        using var stream = typeof(TrayGlyph).Assembly.GetManifestResourceStream("TYPouch.App.Assets.PouchFrames.png")
            ?? throw new InvalidOperationException("Pouch animation resource is missing.");
        using var bitmap = new Bitmap(stream);
        return new Bitmap(bitmap);
    }

    private static void DrawBadge(Graphics g, bool message, bool file)
    {
        var color = message && file ? Color.FromArgb(168, 85, 247)
            : message ? Color.FromArgb(239, 68, 68) : Color.FromArgb(59, 130, 246);
        using var background = new SolidBrush(color);
        using var outline = new Pen(Color.FromArgb(160, 24, 24, 24), 3.2f);
        using var border = new Pen(Color.White, 1.8f);
        g.DrawEllipse(outline, 28, 2, 18, 18);
        g.FillEllipse(background, 28, 2, 18, 18);
        g.DrawEllipse(border, 28, 2, 18, 18);
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
