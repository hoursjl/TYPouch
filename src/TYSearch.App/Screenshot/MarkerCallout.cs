using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TYSearch.App.Screenshot;

// Share pixel geometry between live input, hit bounds and flattened output.
internal static class MarkerCallout
{
    internal sealed record Layout(Rect Box, Point Tip, Point Upper, Point Lower, FormattedText Text);
    internal static readonly Brush Background = new SolidColorBrush(Color.FromArgb(153, 0, 0, 0));
    internal static double Radius(Annotation item) => Math.Clamp(item.Width * 4 + 14, 22, 128) / 2;

    internal static Layout Measure(Annotation item)
    {
        var area = item.NoteArea;
        if (area.IsEmpty || area.Width <= 0 || area.Height <= 0)
            throw new InvalidOperationException("序号附注缺少有效的编辑区域。");
        var anchor = item.Points[0];
        var text = new FormattedText(item.Note, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"), Math.Clamp(item.Width * 4, 12, 256), Brushes.White, 1);
        var desired = Math.Max(62, Math.Min(4096, text.WidthIncludingTrailingWhitespace) + 12);
        var gap = Radius(item) + 9;
        var right = Math.Max(0, area.Right - anchor.X - gap);
        var left = Math.Max(0, anchor.X - gap - area.Left);
        var onLeft = right < Math.Min(desired, 62) && left > right;
        var available = onLeft ? left : right;
        var width = Math.Max(1, Math.Min(desired, available > 12 ? available : area.Width));
        text.MaxTextWidth = Math.Max(1, width - 12);
        text.MaxTextHeight = Math.Max(1, area.Height - 12);
        text.Trimming = TextTrimming.CharacterEllipsis;
        var height = Math.Min(area.Height, Math.Max(12, text.Height) + 12);
        var x = onLeft ? anchor.X - gap - width : anchor.X + gap;
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width));
        var y = Math.Clamp(anchor.Y - 20, area.Top, Math.Max(area.Top, area.Bottom - height));
        var box = new Rect(x, y, width, height);
        var edge = onLeft ? box.Right : box.Left;
        var half = Math.Min(5, height / 2);
        var center = Math.Clamp(anchor.Y, box.Top + half, box.Bottom - half);
        var tip = new Point(anchor.X + (onLeft ? -1 : 1) * (Radius(item) + 4), anchor.Y);
        return new(box, tip, new Point(edge, center - half), new Point(edge, center + half), text);
    }

    internal static void DrawPointer(DrawingContext dc, Layout layout)
    {
        var path = new StreamGeometry();
        using (var context = path.Open())
        { context.BeginFigure(layout.Tip, true, true); context.LineTo(layout.Upper, true, false); context.LineTo(layout.Lower, true, false); }
        dc.DrawGeometry(Background, null, path);
    }

    internal static void Draw(DrawingContext dc, Annotation item)
    {
        var layout = Measure(item);
        DrawPointer(dc, layout);
        dc.DrawRoundedRectangle(Background, null, layout.Box, 3, 3);
        dc.PushClip(new RectangleGeometry(layout.Box));
        dc.DrawText(layout.Text, new Point(layout.Box.X + 6, layout.Box.Y + 6));
        dc.Pop();
    }

    internal static TextBox Editor(Annotation item) => new()
    {
        MaxLength = 4096, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = item.Note,
        FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = Math.Clamp(item.Width * 4, 12, 256),
        Foreground = Brushes.White, Background = Background, BorderThickness = new(0), Padding = new(6)
    };
}
