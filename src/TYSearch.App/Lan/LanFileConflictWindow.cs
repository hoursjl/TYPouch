using System.IO;
using System.Windows;
using System.Windows.Controls;
using TYSearch.Core.Lan;

namespace TYSearch.App.Lan;

// Conflict choices belong to the current receive operation, never a permanent overwrite rule.
public sealed class LanFileConflictWindow : Window
{
    public ReceiveDecision? Decision { get; private set; }
    public bool ApplyToBatch => _apply.IsChecked == true;
    public Button RenameButton { get; }
    public Button ReplaceButton { get; }
    public Button SkipButton { get; }
    private readonly CheckBox _apply;
    public LanFileConflictWindow(Window? owner, TransferOffer offer, string directory, string? name)
    {
        Title = "TYsearch · 接收文件冲突"; Width = 550; Height = 410; MinWidth = 440; MinHeight = 340;
        ShowInTaskbar = false; WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        if (owner is not null) Owner = owner;
        SetResourceReference(BackgroundProperty, "WindowBackgroundBrush"); SetResourceReference(ForegroundProperty, "ResultTitleBrush"); SetResourceReference(FontFamilyProperty, "UiFontFamily");
        var entry = offer.Manifest.Entries.First(e => !e.RelativePath.Contains('/'));
        var target = Path.Combine(directory, name ?? entry.RelativePath);
        var folder = Directory.Exists(target); var info = new FileInfo(target);
        var root = new DockPanel { Margin = new Thickness(22) };
        root.SetResourceReference(Panel.BackgroundProperty, "WindowBackgroundBrush");
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = LanDialogs.Button("取消选择", Close); cancel.IsCancel = true;
        SkipButton = LanDialogs.Button("跳过此项", () => { Decision = new(directory, name) { Skip = true }; Close(); });
        RenameButton = LanDialogs.Button("重命名 · 保留两者", () => { Decision = new(directory, name); Close(); }); RenameButton.IsDefault = true;
        ReplaceButton = LanDialogs.Button("替换文件", () =>
        {
            Decision = new(directory, name) { ConflictPolicy = FileConflictPolicy.Replace, ExistingFile = ExistingFileIdentity.Capture(target) }; Close();
        });
        ReplaceButton.IsEnabled = offer.Manifest.Entries.Count == 1 && !entry.IsDirectory && !folder;
        ReplaceButton.ToolTip = ReplaceButton.IsEnabled ? "接收并校验成功后替换，失败时保留原件" : "目录或类型冲突请重命名或选择其他位置";
        actions.Children.Add(cancel); actions.Children.Add(SkipButton); actions.Children.Add(ReplaceButton); actions.Children.Add(RenameButton);
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        _apply = new CheckBox { Content = "应用到本批后续同类冲突", Margin = new Thickness(0, 10, 0, 15) };
        DockPanel.SetDock(_apply, Dock.Bottom); root.Children.Add(_apply);
        var details = new StackPanel();
        details.Children.Add(new TextBlock { Text = "此位置已经包含同名文件或目录", FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        details.Children.Add(new TextBlock { Text = target, TextWrapping = TextWrapping.Wrap });
        details.Children.Add(new TextBlock { Text = folder ? "已有项目：文件夹" : $"已有文件：{LanRecord.Size(info.Length)} · 修改于 {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 6) });
        details.Children.Add(new TextBlock { Text = $"将接收：{LanRecord.Size(offer.Manifest.TotalBytes)}" + (entry.ModifiedUtc is { } time ? $" · 修改于 {time.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : ""), TextWrapping = TextWrapping.Wrap });
        details.Children.Add(new TextBlock { Text = "重命名会保留原件，并在名称后添加编号。取消选择会返回待接收列表。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) });
        root.Children.Add(new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); Content = root;
    }
}
