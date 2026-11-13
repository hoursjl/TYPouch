using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace TYSearch.App.Screenshot;

// Both image editors expose the same compact watermark controls and drag lifetime.
internal sealed class WatermarkOptions : StackPanel
{
    internal TextBox Text { get; } = new() { Name = "WatermarkText", Text = "仅供参考", MaxLength = 80,
        Width = 150, Height = 24, Margin = new(4, 0, 6, 0), ToolTip = "水印文字（最多80字）", VerticalContentAlignment = VerticalAlignment.Center };
    internal Slider Density { get; } = new() { Name = "WatermarkDensity", Minimum = 1, Maximum = 5,
        Value = 3, Width = 78, TickFrequency = 1, IsSnapToTickEnabled = true, SmallChange = 1,
        LargeChange = 1, ToolTip = "水印密度：左疏右密", VerticalAlignment = VerticalAlignment.Center };
    internal bool Dragging { get; private set; }
    internal long? Revision { get; set; }
    internal long? TextRevision { get; set; }
    internal Slider Angle { get; } = new() { Name = "WatermarkAngle", Minimum = -90, Maximum = 90,
        Value = 45, Width = 75, TickFrequency = 1, IsSnapToTickEnabled = true, SmallChange = 1,
        LargeChange = 15, ToolTip = "水印倾斜度（-90°至90°）", VerticalAlignment = VerticalAlignment.Center };
    private bool _syncing;
    private string? _lastText;
    internal event Action<int>? DensityChanged;
    internal event Action<double>? AngleChanged;
    internal event Action<string>? TextChanged;

    internal WatermarkOptions()
    {
        Orientation = Orientation.Horizontal;
        Children.Add(Text); Children.Add(new TextBlock { Text = "密度", VerticalAlignment = VerticalAlignment.Center });
        Children.Add(Density);
        Children.Add(new TextBlock { Text = "倾斜", Margin = new(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });Children.Add(Angle);
        var value = new TextBlock { Text = "45°", Width = 30, VerticalAlignment = VerticalAlignment.Center }; Children.Add(value);
        foreach (var slider in new[] { Density, Angle })
        {
            slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => { Dragging = true; Revision = null; }));
            slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { Dragging = false; Revision = null; }));
        }
        Density.ValueChanged += (_, e) => { if (!_syncing) DensityChanged?.Invoke((int)Math.Round(e.NewValue)); };
        Angle.ValueChanged += (_, e) => { value.Text = $"{e.NewValue:0}°"; if (!_syncing) AngleChanged?.Invoke(e.NewValue); };
        Text.TextChanged += (_, _) =>
        {
            if (_syncing) return;
            var value = new string(Text.Text.Select(c => char.IsControl(c) ? ' ' : c).Take(80).ToArray());
            if (value != Text.Text)
            {
                var caret = Text.CaretIndex; _syncing = true;
                try { Text.Text = value; Text.CaretIndex = Math.Min(caret, value.Length); }
                finally { _syncing = false; }
            }
            TextChanged?.Invoke(value);
        };
        Text.GotKeyboardFocus += (_, _) => TextRevision = null;
        Text.LostKeyboardFocus += (_, _) => TextRevision = null;
    }

    internal void Sync(Annotation? item)
    {
        if (item is not { Tool: CaptureTool.Watermark }) return;
        _syncing = true;
        try
        {
            // Suppress feedback while the shared document synchronizes every monitor.
            if (_lastText != item.Text) { Text.Text = item.Text; _lastText = item.Text; }
            Density.Value = item.WatermarkDensity;
            Angle.Value = item.WatermarkAngle;
        }
        finally { _syncing = false; }
    }

    internal void Reset()
    {
        _syncing = true;
        try { _lastText = null; Text.Text = "仅供参考"; Density.Value = 3; Angle.Value = 45; Revision = null; TextRevision = null; Dragging = false; }
        finally { _syncing = false; }
    }

    internal static int ApplyTo(AnnotationDocument document, int index, string text, int density, double angle, Rect area)
    {
        // A screenshot has one watermark layer; applying again edits that layer with undo support.
        if (index < 0 || index >= document.Items.Count || document.Items[index].Tool != CaptureTool.Watermark)
            index = document.Items.ToList().FindLastIndex(a => a.Tool == CaptureTool.Watermark);
        var item = new Annotation(CaptureTool.Watermark, new[] { area.TopLeft, area.BottomRight }, System.Windows.Media.Colors.Black, 3, text.Trim())
            { WatermarkDensity = density, WatermarkAngle = angle };
        if (index >= 0) document.Replace(index, item);
        else { document.Add(item); index = document.Items.Count - 1; }
        return index;
    }
}
