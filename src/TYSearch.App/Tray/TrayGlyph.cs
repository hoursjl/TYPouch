using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TYSearch.App.Tray;

// The search glyph follows the appearance accent with contrasting strokes.
public static class TrayGlyph
{
    public static Bitmap Render(int size, int unread, int pending)
        => RenderWithAccent(size, unread, pending, Color.FromArgb(10, 132, 255));

    // Keep the original name and arity for existing reflection callers.
    public static Bitmap RenderWithAccent(int size, int unread, int pending, Color accent)
        => RenderFrame(size, unread, pending, accent, attentionFrame: false);

    public static Bitmap RenderFrame(int size, int unread, int pending, Color accent, bool attentionFrame)
    {
        size = Math.Clamp(size, 16, 128);
        var image = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(image); g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(size / 48f, size / 48f); g.Clear(Color.Transparent);
        using var shape = new GraphicsPath();
        shape.AddArc(2, 2, 18, 18, 180, 90); shape.AddArc(28, 2, 18, 18, 270, 90);
        shape.AddArc(28, 28, 18, 18, 0, 90); shape.AddArc(2, 28, 18, 18, 90, 90); shape.CloseFigure();
        // Keep the badge/counts in both frames and pulse only the search glyph background.
        double luminance = accent.R * .2126 + accent.G * .7152 + accent.B * .0722;
        var fill = attentionFrame ? luminance > 180 ? Color.FromArgb(35, 39, 46) : Color.FromArgb(255, 243, 205) : accent;
        using var background = new SolidBrush(fill);
        var foreground = fill.R * .2126 + fill.G * .7152 + fill.B * .0722 > 180 ? Color.FromArgb(35, 39, 46) : Color.White;
        using var outline = new Pen(foreground, 2f);
        using var white = new Pen(Color.White, 2f);
        g.FillPath(background, shape); g.DrawPath(outline, shape);
        using var search = new Pen(foreground, 5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawEllipse(search, 10, 11, 22, 22); g.DrawLine(search, 29, 30, 38, 39);
        if (unread > 0 || pending > 0)
        {
            using var badge = new SolidBrush(unread > 0 ? Color.FromArgb(227, 52, 72) : Color.FromArgb(230, 128, 18));
            g.FillEllipse(badge, 23, 0, 25, 25); g.DrawEllipse(white, 23, 0, 25, 25);
            var label = unread > 0 ? unread > 9 ? "9+" : unread.ToString() : "↓";
            using var font = new Font("Segoe UI", label.Length > 1 ? 14 : 18, FontStyle.Bold, GraphicsUnit.Pixel);
            using var ink = new SolidBrush(Color.White);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(label, font, ink, new RectangleF(23, 0, 25, 24), format);
        }
        return image;
    }
    public static Icon CreateIcon(int size, int unread, int pending, Color? accent = null, bool attentionFrame = false)
    {
        using var bitmap = RenderFrame(size, unread, pending, accent ?? Color.FromArgb(10, 132, 255), attentionFrame);
        var handle = bitmap.GetHicon();
        try { using var borrowed = Icon.FromHandle(handle); return (Icon)borrowed.Clone(); }
        finally { DestroyIcon(handle); }
    }
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
