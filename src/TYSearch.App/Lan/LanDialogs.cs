using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TYSearch.Core.Lan;

namespace TYSearch.App.Lan;

internal static class LanDialogs
{
    public static Window Create(Window? owner, string title, double width = 460, double height = 260)
    {
        var window = new Window { Title = title, Width = width, Height = height, MinWidth = 350, MinHeight = 180, ResizeMode = ResizeMode.CanResize, WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        if (owner is not null) window.Owner = owner;
        window.SetResourceReference(Window.BackgroundProperty, "WindowBackgroundBrush");
        window.SetResourceReference(Window.ForegroundProperty, "ResultTitleBrush");
        window.SetResourceReference(Window.FontFamilyProperty, "UiFontFamily");
        window.FontSize = 12;
        return window;
    }

    public static Button Button(string label, Action action)
    {
        var button = new Button { Content = label, Padding = new Thickness(13, 7, 13, 7), Margin = new Thickness(4), MinWidth = 64 };
        button.SetResourceReference(Control.BackgroundProperty, "SearchBoxBackgroundBrush");
        button.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        button.SetResourceReference(Control.BorderBrushProperty, "SearchBoxBorderBrush");
        button.Click += (_, _) => action();
        return button;
    }

    public static TextBox Input(string text = "")
    {
        var box = new TextBox { Text = text, Padding = new Thickness(7), Margin = new Thickness(0, 6, 0, 8) };
        box.SetResourceReference(Control.BackgroundProperty, "SearchBoxBackgroundBrush");
        box.SetResourceReference(Control.ForegroundProperty, "SearchBoxTextBrush");
        box.SetResourceReference(Control.BorderBrushProperty, "SearchBoxBorderBrush");
        return box;
    }

    public static string? Prompt(Window? owner, string title, string label, string initial)
    {
        var window = Create(owner, title);
        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        var input = Input(initial); root.Children.Add(input);
        string? result = null;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Button("取消", window.Close));
        actions.Children.Add(Button("保存", () => { result = input.Text; window.Close(); }));
        root.Children.Add(actions); window.Content = root;
        window.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        window.ShowDialog(); return result;
    }
}

public sealed class LanReceiveWindow : Window
{
    public ReceiveDecision? Decision { get; private set; }
    public Button SaveButton { get; }
    public Button SaveAsButton { get; }
    public Button RejectButton { get; }
    private readonly TransferOffer _offer;
    private readonly string _directory;

    public LanReceiveWindow(Window? owner, TransferOffer offer, string directory)
    {
        _offer = offer; _directory = directory;
        Title = "TYsearch · 收到文件"; Width = 500; Height = 320; MinWidth = 400; MinHeight = 260;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false; if (owner is not null) Owner = owner;
        SetResourceReference(BackgroundProperty, "WindowBackgroundBrush"); SetResourceReference(ForegroundProperty, "ResultTitleBrush"); SetResourceReference(FontFamilyProperty, "UiFontFamily");
        var root = new DockPanel { Margin = new Thickness(22) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        SaveButton = LanDialogs.Button("保存", () => { Decision = new(_directory); Close(); });
        SaveAsButton = LanDialogs.Button("另存为…", SaveAs);
        RejectButton = LanDialogs.Button("拒绝", Close);
        actions.Children.Add(RejectButton); actions.Children.Add(SaveAsButton); actions.Children.Add(SaveButton);
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        var details = new StackPanel();
        details.Children.Add(new TextBlock { Text = "收到文件", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        details.Children.Add(new TextBlock { Text = $"{offer.Sender.Name} ({offer.Sender.Address})\n{offer.Manifest.Entries.Count(e => !e.IsDirectory)} 个文件 · {LanRecord.Size(offer.Manifest.TotalBytes)}", TextWrapping = TextWrapping.Wrap });
        details.Children.Add(new TextBlock { Text = string.Join("、", offer.Manifest.Entries.Where(e => !e.RelativePath.Contains('/')).Select(e => e.RelativePath)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 10) });
        details.Children.Add(new TextBlock { Text = "默认保存位置：" + directory, TextWrapping = TextWrapping.Wrap, FontSize = 11 });
        details.Children.Add(new TextBlock { Text = "保存使用默认目录；另存为可修改名称与位置。重名保留已有文件。", TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 8, 0, 0) });
        root.Children.Add(new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); Content = root;
    }

    private void SaveAs()
    {
        var files = _offer.Manifest.Entries;
        if (files.Count == 1 && !files[0].IsDirectory)
        {
            var dialog = new SaveFileDialog { Title = "另存为并接收", FileName = files[0].RelativePath, OverwritePrompt = false, CheckPathExists = true };
            if (Directory.Exists(_directory)) dialog.InitialDirectory = _directory;
            if (dialog.ShowDialog(this) != true) return;
            Decision = new(Path.GetDirectoryName(dialog.FileName)!, Path.GetFileName(dialog.FileName));
        }
        else
        {
            var dialog = new OpenFolderDialog { Title = "选择接收目录", Multiselect = false };
            if (Directory.Exists(_directory)) dialog.InitialDirectory = _directory;
            if (dialog.ShowDialog(this) != true) return;
            Decision = new(dialog.FolderName);
        }
        Close();
    }

    public ReceiveDecision? ShowOffer(CancellationToken token)
    {
        using var registration = token.Register(() => Dispatcher.BeginInvoke(() => { if (IsVisible) Close(); }));
        if (token.IsCancellationRequested) return null;
        ShowDialog(); return token.IsCancellationRequested ? null : Decision;
    }
}
