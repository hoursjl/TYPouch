using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TYSearch.App.Screenshot;

// Keep the reference toolbar's compact icon geometry independent of the search-window theme.
internal static class ScreenshotToolbarVisuals
{
    internal static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(68, 68, 68));
    internal static readonly Brush Active = new SolidColorBrush(Color.FromRgb(218, 237, 251));

    internal static Button Button(string name, string tip, string icon, Action? action, string? text = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new Image { Source = Icon(icon), Width = 18, Height = 18 });
        if (text is not null) content.Children.Add(new TextBlock { Text = text, Margin = new(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Name = name, Content = content, ToolTip = tip, Width = text is null ? 22 : 60,
            Height = 22, Margin = new(0, 0, 6, 0), Padding = new(2), Background = Brushes.Transparent,
            Foreground = Ink, BorderBrush = Brushes.Transparent, BorderThickness = new(1), FontSize = 12,
            Cursor = System.Windows.Input.Cursors.Hand, IsEnabled = action is not null, Template = Template() };
        ToolTipService.SetShowOnDisabled(button, true);
        if (action is not null) button.Click += (_, _) => action();
        return button;
    }

    internal static ControlTemplate Template()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromRgb(237, 237, 237))));
        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Control.BackgroundProperty, Active));
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .35));
        template.Triggers.Add(hover); template.Triggers.Add(pressed); template.Triggers.Add(disabled);
        return template;
    }

    internal static Border Frame(UIElement child) => new() { Child = child, Background = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(198, 198, 198)), BorderThickness = new(1),
        CornerRadius = new(3), Padding = new(7) };

    internal static StackPanel MosaicOptions(Slider slider, Action<bool> chooseMode)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Name = "CaptureMosaicOption" };
        foreach (var (stroke, label, icon) in new[] { (false, "框选", "rectangle"), (true, "涂抹", "pen") })
        {
            var button = Button(stroke ? "MosaicBrush" : "MosaicRectangle", label + "马赛克", icon, () => chooseMode(stroke), label);
            button.Tag = stroke; button.Width = 57; panel.Children.Add(button);
        }
        panel.Children.Add(new TextBlock { Text = "模糊度", VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 3, 0) });
        slider.Name = "MosaicSize"; slider.Minimum = 8; slider.Maximum = 64; slider.Value = 12;
        slider.Width = 111; slider.Height = 22; slider.Margin = new(3, 0, 5, 0); slider.VerticalAlignment = VerticalAlignment.Center;
        slider.TickFrequency = 1; slider.IsSnapToTickEnabled = true; slider.SmallChange = 1; slider.LargeChange = 4;
        slider.ToolTip = "模糊度"; System.Windows.Automation.AutomationProperties.SetName(slider, "马赛克模糊度");
        panel.Children.Add(slider); return panel;
    }

    internal static void SyncMosaicMode(StackPanel options, bool stroke)
    {
        foreach (var button in options.Children.OfType<Button>())
            button.Background = button.Tag is bool mode && mode == stroke ? Active : Brushes.Transparent;
    }

    internal static bool IsEffect(CaptureTool tool) => tool is CaptureTool.Mosaic or CaptureTool.Highlight or CaptureTool.Watermark;

    internal static void AttachEffectsMenu(Button button, Action<CaptureTool> choose, Func<bool> available)
    {
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (tool, label) in new[] { (CaptureTool.Mosaic, "马赛克"), (CaptureTool.Highlight, "高亮"), (CaptureTool.Watermark, "水印") })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => { if (available()) choose(tool); }; menu.Items.Add(item);
        }
        button.ContextMenu = menu; button.Width = 32; button.ToolTip = "马赛克 / 高亮 / 水印";
        if (button.Content is StackPanel content)
            content.Children.Add(new TextBlock { Text = "▾", FontSize = 9, Margin = new(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        button.Click += (_, _) => { if (available()) menu.IsOpen = true; };
        button.Unloaded += (_, _) => menu.IsOpen = false;
    }

    internal static FrameworkElement Separator() => new Border { Width = 1, Height = 13, Margin = new(2, 4, 8, 4),
        Background = new SolidColorBrush(Color.FromRgb(210, 210, 210)), VerticalAlignment = VerticalAlignment.Center };

    internal static ImageSource Icon(string kind)
    {
        var group = new DrawingGroup();
        // Transparent bounds keep every authored icon on the same 18-pixel canvas.
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 18, 18))));
        var pen = new Pen(Ink, 1.25) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        string path = kind switch
        {
            "rectangle" => "M2,3 L16,3 16,15 2,15 Z",
            "ellipse" => "M16,9 A7,6 0 1 1 2,9 A7,6 0 1 1 16,9",
            "arrow" => "M3,15 L15,3 M7,3 L15,3 15,11",
            "pen" => "M3,12 L11,3 15,7 7,15 2,16 Z M10,4 L14,8 M3,12 L7,15",
            "mosaic" => "M2,2 L7,2 7,7 2,7 Z M10,2 L15,2 15,7 10,7 Z M2,10 L7,10 7,15 2,15 Z M10,10 L15,10 15,15 10,15 Z",
            "text" => "M2,3 L16,3 M9,3 L9,15 M6,15 L12,15 M2,3 L2,6 M16,3 L16,6",
            "marker" => "M16,9 A7,7 0 1 1 2,9 A7,7 0 1 1 16,9 M7,7 L9,5 9,13 M7,13 L11,13",
            "undo" => "M7,3 L2,7 7,11 M3,7 L10,7 Q16,7 15,12 Q14,15 10,15",
            "crop" => "M5,1 L5,13 17,13 M1,5 L13,5 13,17 M8,2 L16,2 16,10",
            "reset-crop" => "M5,2 L2,5 5,8 M2,5 L11,5 Q16,5 16,10 Q16,15 11,15 L6,15",
            "save" => "M2,2 L14,2 16,4 16,16 2,16 Z M5,2 L5,7 12,7 12,2 M5,16 L5,11 13,11 13,16",
            "scroll" => "M2,9 L2,2 16,2 16,9 M6,6 L12,12 M12,6 L6,12 M7,14 A2,2 0 1 1 3,14 A2,2 0 1 1 7,14 M15,14 A2,2 0 1 1 11,14 A2,2 0 1 1 15,14",
            "scroll-down" => "M3,2 L15,2 15,16 3,16 Z M6,5 L12,5 M6,8 L12,8 M9,10 L9,14 M7,12 L9,14 11,12",
            "translate" => "M2,4 L10,4 M6,2 L6,4 M4,4 Q5,10 10,12 M9,4 Q8,9 2,12 M10,16 L13,8 16,16 M11,13 L15,13",
            "ocr" => "M2,6 L2,2 6,2 M12,2 L16,2 16,6 M16,12 L16,16 12,16 M6,16 L2,16 2,12 M6,6 L12,6 M9,6 L9,12 M6,12 L12,12",
            "pin" => "M6,2 L14,6 M7,3 L5,8 4,8 3,10 8,12 10,11 10,10 13,6 M6,11 L3,16",
            "exit" => "M4,4 L14,14 M14,4 L4,14",
            "finish" => "M2,9 L7,14 16,4",
            _ => ""
        };
        group.Children.Add(new GeometryDrawing(null, pen, Geometry.Parse(path)));
        group.Freeze(); return new DrawingImage(group);
    }
}
