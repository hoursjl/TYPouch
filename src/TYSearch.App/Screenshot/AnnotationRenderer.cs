using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TYSearch.App.Screenshot;

internal static class AnnotationRenderer
{
    public static BitmapSource Flatten(BitmapSource source, AnnotationDocument document)
    {
        var crop = document.Selection;
        if (crop.IsEmpty || crop.Width < 1 || crop.Height < 1) throw new InvalidOperationException("请先选择截图区域。");
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-crop.X, -crop.Y));
            dc.DrawImage(source, new Rect(0, 0, source.PixelWidth, source.PixelHeight));
            DrawAll(dc, document.Items, source, new Rect(crop.X, crop.Y, crop.Width, crop.Height));
            dc.Pop();
        }
        var result = new RenderTargetBitmap(crop.Width, crop.Height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return result;
    }

    public static void DrawAll(DrawingContext dc, IEnumerable<Annotation> items, BitmapSource source, Rect area)
    {
        var annotations = items.ToArray();
        var holes = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var item in annotations.Where(a => a.Tool == CaptureTool.Highlight))
            holes.Children.Add(new RectangleGeometry(item.Bounds));
        // One mask preserves the union of highlight windows, even where rectangles overlap.
        if (holes.Children.Count > 0)
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)), null,
                new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(area), holes));
        foreach (var item in annotations)
            if (item.Tool != CaptureTool.Highlight) Draw(dc, item, source);
    }

    public static void Draw(DrawingContext dc, Annotation item, BitmapSource source)
    {
        if (item.Points.Length == 0) return;
        var brush = new SolidColorBrush(item.Color);
        var pen = new Pen(brush, item.Width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var first = item.Points[0];
        var last = item.Points[^1];
        var rect = item.Bounds;
        switch (item.Tool)
        {
            case CaptureTool.Marker:
                if (!string.IsNullOrWhiteSpace(item.Note)) MarkerCallout.Draw(dc, item);
                var radius = MarkerCallout.Radius(item);
                dc.DrawEllipse(brush, null, first, radius, radius);
                // Use dark digits on pale colors so every palette color remains readable.
                var ink = item.Color.R * 299 + item.Color.G * 587 + item.Color.B * 114 >= 160000 ? Brushes.Black : Brushes.White;
                var number = new FormattedText(item.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    Math.Max(12, radius * 2 * .58), ink, 1);
                dc.DrawText(number, new(first.X - number.Width / 2, first.Y - number.Height / 2));
                break;
            case CaptureTool.Rectangle: dc.DrawRectangle(null, pen, rect); break;
            case CaptureTool.Ellipse: dc.DrawEllipse(null, pen, new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), rect.Width / 2, rect.Height / 2); break;
            case CaptureTool.Cover: dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(item.Color.R, item.Color.G, item.Color.B)), null, rect); break;
            case CaptureTool.Watermark: DrawWatermark(dc, item); break;
            case CaptureTool.Mosaic:
                if (item.MosaicStroke)
                {
                    // Clip pixelation to the rounded brush path, including single-click dabs.
                    Geometry mask;
                    if (item.Points.Length == 1) mask = new EllipseGeometry(first, item.Width * 4, item.Width * 4);
                    else
                    {
                        var stroke = new StreamGeometry();
                        using (var context = stroke.Open()) { context.BeginFigure(first, false, false); context.PolyLineTo(item.Points.Skip(1).ToArray(), true, false); }
                        mask = stroke.GetWidenedPathGeometry(new Pen(Brushes.Black, item.Width * 8)
                            { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
                    }
                    dc.PushClip(mask); DrawMosaic(dc, source, rect, item.EffectiveMosaicBlockSize); dc.Pop();
                }
                else DrawMosaic(dc, source, rect, item.EffectiveMosaicBlockSize);
                break;
            case CaptureTool.Text:
                dc.DrawText(new FormattedText(item.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei UI"), Math.Max(12, item.Width * 4), brush, 1), first);
                break;
            case CaptureTool.Pen:
                var path = new StreamGeometry();
                using (var context = path.Open()) { context.BeginFigure(first, false, false); context.PolyLineTo(item.Points.Skip(1).ToArray(), true, false); }
                dc.DrawGeometry(null, pen, path);
                break;
            case CaptureTool.Line:
            case CaptureTool.Arrow:
                dc.DrawLine(pen, first, last);
                var direction = first - last;
                if (item.Tool != CaptureTool.Arrow || direction.Length < 1) break;
                direction.Normalize();
                var side = new Vector(-direction.Y, direction.X);
                var size = Math.Max(12, item.Width * 4);
                dc.DrawLine(pen, last, last + direction * size + side * size * .45);
                dc.DrawLine(pen, last, last + direction * size - side * size * .45);
                break;
        }
    }

    private static void DrawWatermark(DrawingContext dc, Annotation item)
    {
        if (string.IsNullOrWhiteSpace(item.Text)) return;
        var text = new FormattedText(item.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"), 20, new SolidColorBrush(item.Color), 1);
        var density = Math.Clamp(item.WatermarkDensity, 1, 5);
        var radians = Math.Abs(item.WatermarkAngle) * Math.PI / 180;
        // Include the rotated text extent so long labels and punctuation are never clipped per tile.
        var width = text.Width * Math.Cos(radians) + text.Height * Math.Sin(radians) + (6 - density) * 35;
        var height = text.Width * Math.Sin(radians) + text.Height * Math.Cos(radians) + (6 - density) * 18;
        var drawing = new DrawingGroup { Opacity = .24 };
        using (var tile = drawing.Open())
        {
            tile.PushTransform(new TranslateTransform(width / 2, height / 2));
            tile.PushTransform(new RotateTransform(-item.WatermarkAngle));
            tile.DrawText(text, new Point(-text.Width / 2, -text.Height / 2));
            tile.Pop(); tile.Pop();
        }
        // Tiling bounds drawing work for very long screenshots instead of emitting each label.
        var brush = new DrawingBrush(drawing) { TileMode = TileMode.Tile, Stretch = Stretch.None,
            ViewportUnits = BrushMappingMode.Absolute, ViewboxUnits = BrushMappingMode.Absolute,
            // Center one tile in the selection so small captures do not show only tile padding.
            Viewport = new Rect(item.Bounds.X + (item.Bounds.Width - width) / 2,
                item.Bounds.Y + (item.Bounds.Height - height) / 2, width, height), Viewbox = new Rect(0, 0, width, height) };
        dc.DrawRectangle(brush, null, item.Bounds);
    }

    private static void DrawMosaic(DrawingContext dc, BitmapSource source, Rect region, int block)
    {
        var crop = CaptureGeometry.Clip(region, source.PixelWidth, source.PixelHeight);
        if (crop.IsEmpty) return;
        var cropped = new CroppedBitmap(source, crop);
        var tiny = new TransformedBitmap(cropped, new ScaleTransform(
            Math.Min(1, (double)Math.Max(1, crop.Width / block) / crop.Width),
            Math.Min(1, (double)Math.Max(1, crop.Height / block) / crop.Height)));
        var group = new DrawingGroup();
        RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.NearestNeighbor);
        group.Children.Add(new ImageDrawing(tiny, new Rect(crop.X, crop.Y, crop.Width, crop.Height)));
        dc.DrawDrawing(group);
    }
}
