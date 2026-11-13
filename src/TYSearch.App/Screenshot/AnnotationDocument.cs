using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TYSearch.App.Screenshot;

internal enum CaptureTool { Select, Rectangle, Ellipse, Arrow, Line, Pen, Text, Mosaic, Cover, Highlight, Marker, Watermark }

internal sealed record Annotation(CaptureTool Tool, Point[] Points, Color Color, double Width, string Text = "")
{
    public string Note { get; init; } = "";
    public Rect NoteArea { get; init; } = Rect.Empty;
    public int MosaicBlockSize { get; init; }
    public bool MosaicStroke { get; init; }
    public int WatermarkDensity { get; init; } = 3;
    public double WatermarkAngle { get; init; } = 45;
    public int EffectiveMosaicBlockSize => MosaicBlockSize == 0 ? Math.Max(8, (int)Width * 3) : MosaicBlockSize;
    public Rect Bounds
    {
        get
        {
            if (Points.Length == 0) return Rect.Empty;
            var rect = new Rect(Points[0], Points[0]);
            foreach (var point in Points) rect.Union(point);
            if (Tool == CaptureTool.Mosaic && MosaicStroke) rect.Inflate(Width * 4, Width * 4);
            if (Tool == CaptureTool.Marker)
            {
                // A marker is anchored at its center, so its whole circle can be selected and moved.
                var diameter = Math.Clamp(Width * 4 + 14, 22, 128);
                var bounds = new Rect(Points[0].X - diameter / 2, Points[0].Y - diameter / 2, diameter, diameter);
                if (!string.IsNullOrWhiteSpace(Note)) bounds.Union(MarkerCallout.Measure(this).Box);
                return bounds;
            }
            if (Tool == CaptureTool.Text)
            {
                var text = new FormattedText(Text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei UI"), Math.Max(12, Width * 4), Brushes.Black, 1);
                rect = new(Points[0], new Size(Math.Max(text.Width, 1), Math.Max(text.Height, 1)));
            }
            return rect;
        }
    }

    public Annotation Move(Vector offset)
    {
        var area = NoteArea;
        if (!area.IsEmpty) area.Offset(offset);
        return this with { Points = Points.Select(p => p + offset).ToArray(), NoteArea = area };
    }
}

internal sealed class AnnotationDocument(int width, int height)
{
    private const int HistoryLimit = 64;
    private sealed record HistoryEntry(Annotation[] Items, Int32Rect? Selection = null);
    private readonly List<HistoryEntry> _undo = new();
    private readonly Stack<HistoryEntry> _redo = new();
    private readonly List<Annotation> _items = new();
    private long _revision;
    public IReadOnlyList<Annotation> Items => _items;
    public Int32Rect Selection { get; private set; }
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int NextMarkerNumber
    {
        get
        {
            // Derive numbering from restored document state rather than a separate history counter.
            var highest = _items.Where(item => item.Tool == CaptureTool.Marker)
                .Select(item => int.TryParse(item.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0)
                .DefaultIfEmpty(0).Max();
            return highest < 99 ? highest + 1 : throw new InvalidOperationException("序号已达到99，请撤销或删除最高序号后继续。");
        }
    }
    public event Action? Changed;

    public bool MatchesCanvas(int canvasWidth, int canvasHeight) => width == canvasWidth && height == canvasHeight;

    public AnnotationDocument Fork()
    {
        // Clone each record once, retaining shared history without sharing mutable point arrays or subscribers.
        var records = new Dictionary<Annotation, Annotation>(ReferenceEqualityComparer.Instance);
        Annotation Copy(Annotation item)
        {
            if (!records.TryGetValue(item, out var copy))
            { copy = item with { Points = item.Points.ToArray() }; records.Add(item, copy); }
            return copy;
        }
        var document = new AnnotationDocument(width, height) { Selection = Selection };
        document._items.AddRange(_items.Select(Copy));
        HistoryEntry CopyEntry(HistoryEntry entry) => entry with { Items = entry.Items.Select(Copy).ToArray() };
        document._undo.AddRange(_undo.Select(CopyEntry));
        foreach (var entry in _redo.Reverse()) document._redo.Push(CopyEntry(entry));
        return document;
    }

    public void SetSelection(Rect selection)
    {
        Selection = CaptureGeometry.Clip(selection, width, height);
        NotifyChanged();
    }

    public void CropSelection(Rect selection)
    {
        var crop = CaptureGeometry.Clip(selection, width, height);
        if (crop.Width < 1 || crop.Height < 1 || crop == Selection) return;
        // Only explicit crops record selection history; ordinary screenshot selection stays transient.
        Snapshot(true);
        Selection = crop;
        NotifyChanged();
    }

    public void Add(Annotation item)
    {
        if (_items.Count >= 256) throw new InvalidOperationException("标注已达到256项，请完成当前截图。");
        if (item.Points.Length is 0 or > 8192 || item.Text.Length > 4096)
            throw new InvalidOperationException("此标注内容过长，请分成多个标注。");
        ValidateMarker(item);
        ValidateMosaic(item);
        ValidateEffects(item);
        Snapshot();
        _items.Add(item with { Points = item.Points.ToArray() });
        NotifyChanged();
    }

    public void Replace(int index, Annotation item)
        => ReplaceStyle(index, item, null);

    internal long ReplaceStyle(int index, Annotation item, long? expectedRevision)
    {
        if (index < 0 || index >= _items.Count) return -1;
        ValidateMarker(item);
        ValidateMosaic(item);
        ValidateEffects(item);
        // Merge only an uninterrupted slider drag; other document changes invalidate its token.
        if (expectedRevision != _revision || _undo.Count == 0 || _redo.Count != 0) Snapshot();
        _items[index] = item with { Points = item.Points.ToArray() };
        return NotifyChanged();
    }

    public void Delete(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        Snapshot();
        _items.RemoveAt(index);
        NotifyChanged();
    }

    public int HitTest(Point point, double tolerance)
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var bounds = _items[i].Bounds;
            bounds.Inflate(tolerance, tolerance);
            if (bounds.Contains(point) && (!_items[i].MosaicStroke || _items[i].Tool != CaptureTool.Mosaic || HitsMosaicStroke(_items[i], point, tolerance))) return i;
        }
        return -1;
    }

    private static bool HitsMosaicStroke(Annotation item, Point point, double tolerance)
    {
        var radius = item.Width * 4 + Math.Max(0, tolerance);
        var previous = item.Points[0];
        foreach (var current in item.Points)
        {
            var segment = current - previous;
            var fraction = segment.LengthSquared > 0 ? Math.Clamp(Vector.Multiply(point - previous, segment) / segment.LengthSquared, 0, 1) : 0;
            if ((point - (previous + segment * fraction)).LengthSquared <= radius * radius) return true;
            previous = current;
        }
        return false;
    }

    public void Undo()
    {
        if (!CanUndo) return;
        _redo.Push(new(_items.ToArray(), _undo[^1].Selection.HasValue ? Selection : null));
        Restore(_undo[^1]);
        _undo.RemoveAt(_undo.Count - 1);
    }

    public void Redo()
    {
        if (!CanRedo) return;
        _undo.Add(new(_items.ToArray(), _redo.Peek().Selection.HasValue ? Selection : null));
        Restore(_redo.Pop());
    }

    private void Snapshot(bool includeSelection = false)
    {
        _undo.Add(new(_items.ToArray(), includeSelection ? Selection : null));
        if (_undo.Count > HistoryLimit) _undo.RemoveAt(0);
        _redo.Clear();
    }

    private static void ValidateMarker(Annotation item)
    {
        if (item.Tool != CaptureTool.Marker) return;
        if (item.Points.Length != 1 || !double.IsFinite(item.Points[0].X) || !double.IsFinite(item.Points[0].Y)
            || !double.IsFinite(item.Width) || item.Width <= 0
            || !int.TryParse(item.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 99)
            throw new InvalidOperationException("序号标记需使用单个位置和1至99的编号。");
        if (item.Note.Length > 4096 || (!string.IsNullOrEmpty(item.Note) && (item.NoteArea.IsEmpty
            || !double.IsFinite(item.NoteArea.X) || !double.IsFinite(item.NoteArea.Y)
            || !double.IsFinite(item.NoteArea.Width) || !double.IsFinite(item.NoteArea.Height)
            || item.NoteArea.Width <= 0 || item.NoteArea.Height <= 0)))
            throw new InvalidOperationException("序号附注需使用有效区域，且不能超过4096个字符。");
    }

    private static void ValidateMosaic(Annotation item)
    {
        if (item.Tool != CaptureTool.Mosaic) return;
        if (item.Points.Length is 0 or > 8192 || item.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))
            || !double.IsFinite(item.Width) || item.Width <= 0 || item.Width > 64
            || item.MosaicBlockSize != 0 && item.MosaicBlockSize is not (>= 8 and <= 64))
            throw new InvalidOperationException("马赛克需使用有效笔迹、粗细及8至64像素的模糊度。");
    }

    private long NotifyChanged()
    {
        // Return our own revision, never a later mutation made by a reentrant subscriber.
        var revision = ++_revision; Changed?.Invoke(); return revision;
    }

    private static void ValidateEffects(Annotation item)
    {
        if (item.Tool is not (CaptureTool.Highlight or CaptureTool.Watermark)) return;
        if (item.Points.Length != 2 || item.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))
            || item.Bounds.Width < 1 || item.Bounds.Height < 1)
            throw new InvalidOperationException("高亮或水印需使用有效的矩形区域。");
        if (item.Tool == CaptureTool.Watermark && (item.Text.Length > 80 || item.Text.Any(char.IsControl)
            || item.WatermarkDensity is < 1 or > 5 || !double.IsFinite(item.WatermarkAngle) || Math.Abs(item.WatermarkAngle) > 90))
            throw new InvalidOperationException("水印文字最多80个字符且为单行，密度为1至5，角度为-90至90度。");
    }

    private void Restore(HistoryEntry entry)
    {
        _items.Clear();
        _items.AddRange(entry.Items);
        if (entry.Selection is { } selection) Selection = selection;
        NotifyChanged();
    }
}
