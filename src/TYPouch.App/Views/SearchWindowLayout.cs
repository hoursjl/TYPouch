using System.Windows;
using TYPouch.App.Config;

namespace TYPouch.App.Views;

// Work-area values use WPF device-independent units, including Windows display scaling.
internal static class SearchWindowLayout
{
    internal static Point ClampPosition(Rect workArea, Size window, Point position)
    {
        const double margin = 16;
        return new Point(
            Math.Clamp(position.X, workArea.Left + margin, Math.Max(workArea.Left + margin, workArea.Right - window.Width - margin)),
            Math.Clamp(position.Y, workArea.Top + margin, Math.Max(workArea.Top + margin, workArea.Bottom - window.Height - margin)));
    }

    public static Rect Calculate(Rect workArea, WindowConfig config, bool compact, bool lan)
    {
        var availableWidth = Math.Max(1, workArea.Width - 32);
        var availableHeight = Math.Max(1, workArea.Height - 32);
        var stripWidth = Math.Min(availableWidth, Math.Clamp(workArea.Width * .52, 720, 1160));
        var width = lan ? Math.Min(availableWidth, Math.Clamp(workArea.Width * .72, 1000, 1600)) : compact ? stripWidth : Math.Min(availableWidth, Math.Max(stripWidth, config.Width));
        // Scale the expanded window with the work area, including high-DPI desktops.
        var resultHeight = Math.Max(400, Math.Max(config.Height, workArea.Height * .72));
        var height = Math.Min(availableHeight, lan ? Math.Clamp(workArea.Height * .76, 640, 1000) : compact ? 184 : resultHeight);
        var top = Math.Clamp(workArea.Top + workArea.Height * config.TopPercent, workArea.Top + 16, Math.Max(workArea.Top + 16, workArea.Bottom - height - 16));
        return new Rect(workArea.Left + (workArea.Width - width) / 2, top, width, height);
    }
}
