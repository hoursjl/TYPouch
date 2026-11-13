using System.Windows;

namespace TYSearch.App.Screenshot;

internal static class CaptureGeometry
{
    // Selection coordinates always refer to physical pixels in the frozen desktop.
    public static Int32Rect Clip(Rect selection, int width, int height)
    {
        if (selection.IsEmpty || !double.IsFinite(selection.X + selection.Y + selection.Width + selection.Height))
            return Int32Rect.Empty;
        var left = (int)Math.Clamp(Math.Floor(selection.Left), 0, width);
        var top = (int)Math.Clamp(Math.Floor(selection.Top), 0, height);
        var right = (int)Math.Clamp(Math.Ceiling(selection.Right), left, width);
        var bottom = (int)Math.Clamp(Math.Ceiling(selection.Bottom), top, height);
        return right == left || bottom == top ? Int32Rect.Empty : new(left, top, right - left, bottom - top);
    }

    // Selection edges are exclusive; reaching the final desktop pixel includes its full cell.
    public static Point BoundaryPoint(Point point, int width, int height) => new(
        point.X >= width - 1 ? width : Math.Clamp(point.X, 0, width),
        point.Y >= height - 1 ? height : Math.Clamp(point.Y, 0, height));

    public static Rect WindowAt(IReadOnlyList<Rect>? windows, Point localPoint, Int32Rect desktop)
    {
        if (windows is null) return Rect.Empty;
        var physical = localPoint + new Vector(desktop.X, desktop.Y);
        foreach (var window in windows)
            if (window.Contains(physical))
            { var local = window; local.Offset(-desktop.X, -desktop.Y); return local; }
        return Rect.Empty;
    }

    public static Rect FromPoints(Point start, Point end) => new(start, end);

    public static Rect MoveInside(Rect value, Vector delta, Rect bounds)
    {
        value.Offset(delta);
        value.X = Math.Clamp(value.X, bounds.Left, Math.Max(bounds.Left, bounds.Right - value.Width));
        value.Y = Math.Clamp(value.Y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - value.Height));
        return value;
    }
}
