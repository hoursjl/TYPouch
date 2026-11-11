using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TYSearch.App.Config;
using TYSearch.Commands;

namespace TYSearch.App.Settings;

// Shared modal form keeps incomplete item edits out of the settings draft.
internal abstract class SettingsItemEditor : Window
{
    private readonly StackPanel _fields = new();
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };

    protected SettingsItemEditor(Window owner, string title)
    {
        NameScope.SetNameScope(this, new NameScope());
        Owner = owner;
        Title = title;
        Width = 570;
        Height = 660;
        MinWidth = 480;
        MinHeight = 430;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Resources.MergedDictionaries.Add(owner.Resources);
        SetResourceReference(BackgroundProperty, "WindowBackgroundBrush");
        SetResourceReference(ForegroundProperty, "SearchBoxTextBrush");
        SetResourceReference(FontFamilyProperty, "UiFontFamily");
        FontSize = 13;
        _error.SetResourceReference(TextBlock.ForegroundProperty, "SettingsErrorBrush");
        var grid = new Grid { Margin = new Thickness(24) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 18) });
        var scroll = new ScrollViewer { Content = _fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0) };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        var footer = new StackPanel();
        footer.Children.Add(_error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 85 };
        var save = new Button { Content = "保存到列表", IsDefault = true, MinWidth = 120, Margin = new Thickness(10, 0, 0, 0) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += (_, _) => { if (Apply() is { } error) _error.Text = error; else DialogResult = true; };
        RegisterName("ItemSaveButton", save);
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Content = grid;
    }

    protected abstract string? Apply();
    protected void Hint(string text)
    {
        var hint = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "ResultPathBrush");
        _fields.Children.Add(hint);
    }
    protected void Field(string title, FrameworkElement control, string? name = null)
    {
        if (!string.IsNullOrEmpty(title)) _fields.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 8, 0, 6) });
        control.Margin = new Thickness(0, 0, 0, 4);
        _fields.Children.Add(control);
        if (name is not null) RegisterName(name, control);
    }
    protected TextBox TextField(string title, string? value, string name)
    {
        var box = new TextBox { Text = value ?? "", MinHeight = 34 };
        Field(title, box, name);
        return box;
    }
    protected CheckBox Check(string title, bool value, string name)
    {
        var box = new CheckBox { Content = title, IsChecked = value, Margin = new Thickness(0, 12, 0, 6) };
        Field("", box, name);
        return box;
    }
    protected ComboBox Choice(string title, IEnumerable<(string Value, string Label)> values, string? selected, string name)
    {
        var box = new ComboBox { MinHeight = 34, SelectedValuePath = "Tag" };
        foreach (var (value, label) in values) box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        box.SelectedValue = selected;
        Field(title, box, name);
        return box;
    }
    protected void Browse(TextBox target, bool directory = false)
    {
        var button = new Button { Content = directory ? "选择文件夹…" : "选择文件…", HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += (_, _) =>
        {
            if (directory)
            {
                var dialog = new OpenFolderDialog();
                if (dialog.ShowDialog(this) == true) target.Text = dialog.FolderName;
            }
            else
            {
                var dialog = new OpenFileDialog { Filter = "所有文件|*.*", CheckFileExists = true };
                if (dialog.ShowDialog(this) == true) target.Text = dialog.FileName;
            }
        };
        _fields.Children.Add(button);
    }
}

internal sealed class EngineEditor : SettingsItemEditor
{
    private readonly SettingsDraft _draft;
    private readonly EngineEntry? _original;
    private readonly TextBox _name;
    private readonly TextBox _url;
    private readonly TextBox _icon;
    private readonly CheckBox _enabled;
    public EngineEntry Entry { get; }

    public EngineEditor(Window owner, SettingsDraft draft, EngineEntry? original) : base(owner, original is null ? "添加搜索引擎" : "编辑搜索引擎")
    {
        _draft = draft;
        _original = original;
        Height = 550;
        Entry = original is null ? new EngineEntry { Id = Guid.NewGuid().ToString("N") } : SettingsDraft.Clone(original);
        _name = TextField("名称", Entry.Name, "EngineNameInput");
        _url = TextField("搜索 URL 模板", Entry.UrlTemplate, "EngineUrlInput");
        Hint("使用 {q} 代表搜索词，也兼容 %s。例如：https://example.com/search?q={q}");
        _icon = TextField("图标路径（可选）", Entry.IconPath, "EngineIconInput");
        Browse(_icon);
        _enabled = Check("启用此引擎", Entry.Enabled, "EngineEnabledInput");
    }
    protected override string? Apply()
    {
        Entry.Name = _name.Text.Trim();
        Entry.UrlTemplate = _url.Text.Trim();
        Entry.IconPath = string.IsNullOrWhiteSpace(_icon.Text) ? null : _icon.Text.Trim();
        Entry.Enabled = _enabled.IsChecked == true;
        return _draft.ValidateEngine(Entry, _original);
    }
}

internal sealed class CommandEditor : SettingsItemEditor
{
    private readonly SettingsDraft _draft;
    private readonly CommandEntry? _original;
    private readonly TextBox _keyword, _name, _aliases, _target, _arguments, _directory, _icon;
    private readonly ComboBox _kind, _action, _style;
    private readonly CheckBox _enabled, _elevation;
    public CommandEntry Entry { get; }

    public CommandEditor(Window owner, SettingsDraft draft, CommandEntry? original) : base(owner, original is null ? "添加触发指令" : "编辑触发指令")
    {
        _draft = draft;
        _original = original;
        Entry = original is null ? new CommandEntry() : SettingsDraft.Clone(original);
        Hint("只添加可信程序。未找到的程序路径允许保存，启动时由系统解析；危险动作仍需执行确认。");
        _keyword = TextField("关键字 · 1–32 位字母、数字或下划线", Entry.Keyword, "CommandKeywordInput");
        _name = TextField("显示名称", Entry.DisplayName, "CommandNameInput");
        _aliases = TextField("别名 · 用英文逗号分隔（可选）", string.Join(", ", Entry.Aliases ?? new()), "CommandAliasesInput");
        _kind = Choice("类型", new[] { ("Executable", "程序"), ("ShellCommand", "命令行"), ("Uri", "网址 / 协议"), ("Special", "系统动作") }, Entry.Kind, "CommandKindInput");
        _target = TextField("目标 · 程序路径 / 命令 / 网址", Entry.Target, "CommandTargetInput");
        Browse(_target);
        _action = Choice("系统动作", new[] { ("Lock", "锁屏"), ("Sleep", "睡眠"), ("Shutdown", "关机"), ("Restart", "重启"), ("Mute", "静音"), ("OpenHosts", "打开 hosts"), ("OpenControlPanel", "控制面板"), ("OpenTaskManager", "任务管理器") }, Entry.Action ?? "Lock", "CommandActionInput");
        _arguments = TextField("参数 · 支持 {arg} 传入后续文本（可选）", Entry.Arguments, "CommandArgumentsInput");
        _directory = TextField("工作目录（可选，支持环境变量）", Entry.WorkingDirectory, "CommandDirectoryInput");
        Browse(_directory, true);
        _style = Choice("窗口样式", new[] { ("Normal", "正常"), ("Hidden", "隐藏"), ("Minimized", "最小化"), ("Maximized", "最大化") }, Entry.WindowStyle, "CommandStyleInput");
        _icon = TextField("图标路径（可选）", Entry.IconPath, "CommandIconInput");
        Browse(_icon);
        _enabled = Check("启用此指令", Entry.Enabled, "CommandEnabledInput");
        _elevation = Check("请求管理员权限（由 Windows 确认）", Entry.RequireElevation, "CommandElevationInput");
        _kind.SelectionChanged += (_, _) => UpdateKind();
        UpdateKind();
    }
    private void UpdateKind()
    {
        var special = (string?)_kind.SelectedValue == "Special";
        _action.IsEnabled = special;
        _target.IsEnabled = !special;
        _arguments.IsEnabled = !special;
    }
    protected override string? Apply()
    {
        Entry.Keyword = _keyword.Text.Trim();
        Entry.DisplayName = _name.Text.Trim();
        Entry.Aliases = _aliases.Text.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        Entry.Kind = (string?)_kind.SelectedValue ?? "";
        Entry.Target = _target.Text.Trim();
        Entry.Arguments = _arguments.Text;
        Entry.WorkingDirectory = _directory.Text.Trim();
        Entry.IconPath = _icon.Text.Trim();
        Entry.Action = Entry.Kind == "Special" ? (string?)_action.SelectedValue : null;
        Entry.WindowStyle = (string?)_style.SelectedValue ?? "";
        Entry.Enabled = _enabled.IsChecked == true;
        Entry.RequireElevation = _elevation.IsChecked == true;
        return _draft.ValidateCommand(Entry, _original);
    }
}



