using System.IO;
using System.Reflection;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentList = System.Windows.Documents.List;

namespace TYPouch.App.Views;

// A local document reader: Markdown remains text and never becomes executable markup.
public sealed class HelpWindow : Window
{
    public HelpWindow()
    {
        var assembly = typeof(HelpWindow).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString(3) ?? "未知版本";
        var releaseDate = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(value => value.Key == "ReleaseDate")?.Value ?? "未标注";
        string channel = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(value => value.Key == "ReleaseChannel")?.Value == "Stable" ? "正式版" : "测试版";
        Title = $"关于 TYPouch · {channel} {version}";
        Icon = BitmapFrame.Create(new Uri($"pack://application:,,,/{assembly.GetName().Name};component/Assets/AppIcon.ico"));
        Width = 940;
        Height = 760;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "WindowBackgroundBrush");
        SetResourceReference(ForegroundProperty, "SearchBoxTextBrush");
        SetResourceReference(FontFamilyProperty, "UiFontFamily");

        var layout = new DockPanel();
        // Keep the complete content surface opaque, including offscreen rendering.
        layout.SetResourceReference(Panel.BackgroundProperty, "WindowBackgroundBrush");
        var header = new StackPanel { Margin = new Thickness(28, 22, 28, 18) };
        var title = new TextBlock { Text = "关于 TYPouch", FontSize = 25, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "ResultTitleBrush");
        var subtitle = new TextBlock { Text = $"{channel} {version} · 发布日期 {releaseDate}\n欢迎反馈:13417122@qq.com", FontSize = 13, Margin = new Thickness(0, 8, 0, 0) };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "ResultPathBrush");
        header.Children.Add(title);
        header.Children.Add(subtitle);
        var headerBorder = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) };
        headerBorder.SetResourceReference(Border.BorderBrushProperty, "WindowBorderBrush");
        DockPanel.SetDock(headerBorder, Dock.Top);
        layout.Children.Add(headerBorder);

        var reader = new FlowDocumentScrollViewer
        {
            IsToolBarVisible = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Document = CreateDocument(ReadGuide()),
            BorderThickness = new Thickness(0)
        };
        reader.SetResourceReference(Control.BackgroundProperty, "ResultBackgroundBrush");
        layout.Children.Add(reader);
        Content = layout;
    }

    private static string ReadGuide()
    {
        try { return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "USER_GUIDE.md"), Encoding.UTF8); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "# 使用手册暂不可用\n\n未找到随软件提供的 `USER_GUIDE.md`。\n\n请重新安装或升级完整安装包，以恢复与软件配套的使用手册。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return "# 使用手册暂不可用\n\n无法读取随软件提供的 `USER_GUIDE.md`。请检查文件访问权限，或重新安装完整安装包。";
        }
    }

    private static FlowDocument CreateDocument(string markdown)
    {
        var document = new FlowDocument { PagePadding = new Thickness(28, 18, 28, 28), FontSize = 14, LineHeight = 25, ColumnWidth = 10000 };
        document.SetResourceReference(TextElement.ForegroundProperty, "SearchBoxTextBrush");
        document.SetResourceReference(TextElement.FontFamilyProperty, "UiFontFamily");
        DocumentList? list = null;
        var paragraph = new StringBuilder();
        void FlushParagraph()
        {
            if (paragraph.Length == 0) return;
            document.Blocks.Add(TextParagraph(paragraph.ToString()));
            paragraph.Clear();
        }

        foreach (var source in markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = source.Trim();
            if (line.Length == 0) { FlushParagraph(); list = null; continue; }
            var heading = Regex.Match(line, @"^(#{1,6})\s+(.+)$");
            if (heading.Success)
            {
                FlushParagraph();
                list = null;
                var block = TextParagraph(heading.Groups[2].Value);
                int level = heading.Groups[1].Length;
                block.FontSize = level == 1 ? 25 : level == 2 ? 20 : 16;
                block.FontWeight = FontWeights.SemiBold;
                block.Margin = new Thickness(0, document.Blocks.Count == 0 ? 0 : 20, 0, 8);
                block.KeepWithNext = true;
                block.SetResourceReference(TextElement.ForegroundProperty, "ResultTitleBrush");
                document.Blocks.Add(block);
                continue;
            }

            var bullet = Regex.Match(line, @"^(?:([-*+])|([0-9]+)\.)\s+(.+)$");
            if (bullet.Success)
            {
                FlushParagraph();
                bool ordered = bullet.Groups[2].Success;
                var style = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc;
                if (list is null || list.MarkerStyle != style)
                {
                    list = new DocumentList { MarkerStyle = style, Margin = new Thickness(20, 0, 0, 12), MarkerOffset = 7 };
                    if (ordered && int.TryParse(bullet.Groups[2].Value, out var start) && start > 0) list.StartIndex = start;
                    document.Blocks.Add(list);
                }
                var item = TextParagraph(bullet.Groups[3].Value);
                item.Margin = new Thickness(0, 0, 0, 5);
                list.ListItems.Add(new ListItem(item));
                continue;
            }

            list = null;
            if (paragraph.Length > 0) paragraph.Append(' ');
            paragraph.Append(line);
        }
        FlushParagraph();
        if (document.Blocks.Count == 0) document.Blocks.Add(TextParagraph("使用手册内容为空。请重新安装完整安装包以恢复手册。"));
        return document;
    }

    private static Paragraph TextParagraph(string text)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 12) };
        int offset = 0;
        while (offset < text.Length)
        {
            int start = text.IndexOf('`', offset);
            int end = start < 0 ? -1 : text.IndexOf('`', start + 1);
            if (start < 0 || end < 0) { paragraph.Inlines.Add(new Run(text[offset..])); break; }
            if (start > offset) paragraph.Inlines.Add(new Run(text[offset..start]));
            var code = new Run(text[(start + 1)..end]);
            code.SetResourceReference(TextElement.FontFamilyProperty, "MonoFontFamily");
            code.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
            code.SetResourceReference(TextElement.BackgroundProperty, "SearchBoxBackgroundBrush");
            paragraph.Inlines.Add(code);
            offset = end + 1;
        }
        return paragraph;
    }
}
