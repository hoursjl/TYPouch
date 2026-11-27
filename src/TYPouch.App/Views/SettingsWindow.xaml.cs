using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using Microsoft.Win32;
using TYPouch.App.Config;
using TYPouch.App.Settings;
using TYPouch.App.Screenshot;
using TYPouch.App.Services;
using TYPouch.Commands;

namespace TYPouch.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsDraft _draft;
    private readonly ObservableCollection<SettingsModelItem> _models = new()
    {
        new("opus-mt-en-zh", "英语 → 简体中文"),
        new("opus-mt-zh-en", "简体中文 → 英语")
    };
    private string? _customSkinSource;
    private string _skinRoot;
    private bool _initialized;
    private bool _closed;
    private bool _saving;

    // The host persists and applies this independent snapshot synchronously.
    public event Action<AppConfig>? ConfigSaved;
    public event Action<string>? ModelDownloadRequested;
    public event Action<string>? ModelDeleteRequested;
    public event Action<string, string>? ModelImportRequested;
    public event Action? ModelRefreshRequested;
    public event Action? IndexInitializationRequested;
    public event Action? HelpRequested;
    internal string? SearchShortcutNotice { get; set; }
    internal string? ScreenshotShortcutNotice { get; set; }

    public SettingsWindow() : this(AppConfig.CreateDefault()) { }

    public SettingsWindow(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _draft = new SettingsDraft(config);
        _skinRoot = Path.GetFullPath(_draft.Config.Appearance.UserSkinDir ?? AppPaths.Current.SkinsDirectory);
        InitializeComponent();
        OcrPackStatus.Text = OfflineOcrService.ResolveRuntime() is null ? "未安装离线 OCR" : "已安装 · 可脱机使用";
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F1) return;
            HelpRequested?.Invoke();
            e.Handled = true;
        };
        SearchShortcutKey.Items.Add(new ComboBoxItem { Content = "空格", Tag = 0x20 });
        ScreenshotKey.Items.Add(new ComboBoxItem { Content = "空格", Tag = 0x20 });
        foreach (var letter in Enumerable.Range('A', 26))
        {
            var label = ((char)letter).ToString();
            SelectionKey.Items.Add(new ComboBoxItem { Content = label, Tag = letter });
            SearchShortcutKey.Items.Add(new ComboBoxItem { Content = label, Tag = letter });
            ScreenshotKey.Items.Add(new ComboBoxItem { Content = label, Tag = letter });
        }
        DataContext = _draft.Config;
        EngineList.ItemsSource = _draft.Engines;
        CommandList.ItemsSource = _draft.Commands;
        ModelsList.ItemsSource = _models;
        var modifiers = _draft.Config.Translation.SelectionModifiers ?? new();
        ModifierCtrl.IsChecked = modifiers.Contains("Ctrl");
        ModifierAlt.IsChecked = modifiers.Contains("Alt");
        ModifierShift.IsChecked = modifiers.Contains("Shift");
        ModifierWin.IsChecked = modifiers.Contains("Win");
        VersionText.Text = $"版本 {typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3)} · Windows x64";
        SetConfigLocation(Path.Combine(AppPaths.Current.ConfigDirectory, "config.json"));
        BuiltInCommandsText.Text = string.Join(Environment.NewLine, BuiltInCommands.Create().Select(c =>
            $"{c.Keyword}{(c.Aliases.Count > 0 ? " / " + string.Join(" / ", c.Aliases) : "")}  ·  {c.DisplayName}"));
        _draft.Commands.CollectionChanged += (_, _) => RefreshCommands();
        _draft.Engines.CollectionChanged += (_, _) => RefreshEngines();
        RefreshCommands();
        RefreshEngines();
        _initialized = true;
        var skin = _draft.Config.Appearance.CurrentSkin;
        if (SettingsSkin.BuiltInIds.Contains(skin)) SkinGallery.SelectedValue = skin;
        else
        {
            var path = Path.Combine(_skinRoot, skin, "skin.json");
            if (!TryPreviewSkin(path, out var error, skin))
            {
                SkinGallery.SelectedValue = "fresh";
                SetStatus("原皮肤不可用，已回退简洁清新。" + error, true);
            }
        }
        Loaded += async (_, _) =>
        {
            RequestModelRefresh(false);
            var coverage = await Task.Run(IndexCoverageService.Describe);
            if (!_closed) IndexCoverageText.Text = coverage;
        };
        Closed += (_, _) => _closed = true;
    }

    // The host supplies the actual path for installed and portable configurations.
    public void SetConfigLocation(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetConfigLocation(fullPath)); return; }
        if (_closed) return;
        ConfigLocationText.Text = "配置文件：" + fullPath;
        if (string.IsNullOrWhiteSpace(_draft.Config.Appearance.UserSkinDir))
            _skinRoot = Path.Combine(Path.GetDirectoryName(fullPath)!, "skins");
    }

    // Update only the startup choice, retaining other unsaved edits and its binding.
    public void SetAutoStartState(bool enabled)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetAutoStartState(enabled)); return; }
        _draft.Config.AutoStart = enabled;
        AutoStartCheck.GetBindingExpression(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }

    // Open only the default mail client; sending remains a separate user action.
    private void Feedback_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.Security.SecurityException)
        { SetStatus("无法打开默认邮件程序，请手动发送邮件至 13417122@qq.com。", true); }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Directory.CreateDirectory(AppPaths.Current.LogsDirectory);
            Process.Start(new ProcessStartInfo(directory.FullName) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        { SetStatus("无法打开日志文件夹。", true); }
    }

    private void IndexGuide_Click(object sender, RoutedEventArgs e)
    {
        IndexInitializationRequested?.Invoke();
    }

    // Keep live setup state separate from the asynchronous drive coverage description.
    public void SetIndexStatus(string message) => IndexStatusText.Text = message;

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "SettingsErrorBrush" : "ResultPathBrush");
    }

    private void RefreshEngines()
    {
        EngineList.Items.Refresh();
        var engine = _draft.Engines.FirstOrDefault(e => e.Enabled);
        DefaultEngineText.Text = engine is null ? "请至少启用一个引擎。" : $"当前默认：{engine.Name}  ·  已启用 {_draft.Engines.Count(e => e.Enabled)} 个引擎";
    }
    private void RefreshCommands()
    {
        CommandList.Items.Refresh();
        NoCommandsText.Visibility = _draft.Commands.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void AddEngine_Click(object sender, RoutedEventArgs e) => EditEngine(null);
    private void EditEngine_Click(object sender, RoutedEventArgs e)
    {
        if (EngineList.SelectedItem is EngineEntry entry) EditEngine(entry); else SetStatus("请先选择搜索引擎。", true);
    }
    private void EngineList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (EngineList.SelectedItem is EngineEntry entry && IsListItemHit(e.OriginalSource, EngineList)) EditEngine(entry);
    }
    private void EditEngine(EngineEntry? original)
    {
        var editor = new EngineEditor(this, _draft, original);
        if (editor.ShowDialog() != true) return;
        if (original is null) _draft.Engines.Add(editor.Entry);
        else _draft.Engines[_draft.Engines.IndexOf(original)] = editor.Entry;
        EngineList.SelectedItem = editor.Entry;
        SetStatus("引擎已更新，保存设置后生效。");
    }
    private void DeleteEngine_Click(object sender, RoutedEventArgs e)
    {
        if (EngineList.SelectedItem is not EngineEntry entry) { SetStatus("请先选择搜索引擎。", true); return; }
        if (_draft.Engines.Count == 1 || (entry.Enabled && _draft.Engines.Count(x => x.Enabled) == 1))
        { SetStatus("至少需要保留一个启用的引擎。", true); return; }
        _draft.Engines.Remove(entry);
        SetStatus("引擎已移除，保存设置后生效。");
    }
    private void MoveEngineUp_Click(object sender, RoutedEventArgs e) => Move(_draft.Engines, EngineList, -1);
    private void MoveEngineDown_Click(object sender, RoutedEventArgs e) => Move(_draft.Engines, EngineList, 1);
    private void DefaultEngine_Click(object sender, RoutedEventArgs e)
    {
        if (EngineList.SelectedItem is not EngineEntry entry) { SetStatus("请先选择搜索引擎。", true); return; }
        entry.Enabled = true;
        _draft.Engines.Move(_draft.Engines.IndexOf(entry), 0);
        RefreshEngines();
        EngineList.SelectedItem = entry;
        SetStatus("默认引擎已更新，保存设置后生效。");
    }
    private void ToggleEngine_Click(object sender, RoutedEventArgs e)
    {
        if (EngineList.SelectedItem is not EngineEntry entry) { SetStatus("请先选择搜索引擎。", true); return; }
        if (entry.Enabled && _draft.Engines.Count(x => x.Enabled) == 1) { SetStatus("至少需要保留一个启用的引擎。", true); return; }
        entry.Enabled = !entry.Enabled;
        RefreshEngines();
        EngineList.SelectedItem = entry;
        SetStatus("引擎状态已更新，保存设置后生效。");
    }
    private void AddCommand_Click(object sender, RoutedEventArgs e) => EditCommand(null);
    private void EditCommand_Click(object sender, RoutedEventArgs e)
    {
        if (CommandList.SelectedItem is CommandEntry entry) EditCommand(entry); else SetStatus("请先选择自定义指令。", true);
    }
    private void CommandList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CommandList.SelectedItem is CommandEntry entry && IsListItemHit(e.OriginalSource, CommandList)) EditCommand(entry);
    }
    private static bool IsListItemHit(object source, ListBox list) => source is DependencyObject dependency
        && ItemsControl.ContainerFromElement(list, dependency) is ListBoxItem;
    private void EditCommand(CommandEntry? original)
    {
        var editor = new CommandEditor(this, _draft, original);
        if (editor.ShowDialog() != true) return;
        if (original is null) _draft.Commands.Add(editor.Entry);
        else _draft.Commands[_draft.Commands.IndexOf(original)] = editor.Entry;
        CommandList.SelectedItem = editor.Entry;
        var target = Environment.ExpandEnvironmentVariables(editor.Entry.Target ?? "");
        var missing = editor.Entry.Kind == "Executable" && Path.IsPathFullyQualified(target) && !File.Exists(target);
        SetStatus(missing ? "指令已添加；目标程序当前不存在，执行时将再次检查。保存设置后生效。" : "指令已更新，保存设置后生效。");
    }
    private void DeleteCommand_Click(object sender, RoutedEventArgs e)
    {
        if (CommandList.SelectedItem is not CommandEntry entry) { SetStatus("请先选择自定义指令。", true); return; }
        _draft.Commands.Remove(entry);
        SetStatus("指令已移除，保存设置后生效。");
    }
    private void ToggleCommand_Click(object sender, RoutedEventArgs e)
    {
        if (CommandList.SelectedItem is not CommandEntry entry) { SetStatus("请先选择自定义指令。", true); return; }
        entry.Enabled = !entry.Enabled;
        RefreshCommands();
        CommandList.SelectedItem = entry;
        SetStatus("指令状态已更新，保存设置后生效。");
    }
    private void MoveCommandUp_Click(object sender, RoutedEventArgs e) => Move(_draft.Commands, CommandList, -1);
    private void MoveCommandDown_Click(object sender, RoutedEventArgs e) => Move(_draft.Commands, CommandList, 1);
    private void Move<T>(ObservableCollection<T> items, ListBox list, int delta)
    {
        var index = list.SelectedIndex;
        if (index < 0) { SetStatus("请先选择要移动的条目。", true); return; }
        var next = index + delta;
        if (next < 0 || next >= items.Count) return;
        items.Move(index, next);
        list.SelectedIndex = next;
        list.ScrollIntoView(list.SelectedItem);
        SetStatus("顺序已更新，保存设置后生效。");
    }

    private void SkinGallery_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || SkinGallery.SelectedValue is not string id) return;
        Resources.MergedDictionaries[0] = SettingsSkin.BuiltIn(id);
        _draft.Config.Appearance.CurrentSkin = id;
        _customSkinSource = null;
        CustomSkinPath.Text = "";
        CurrentSkinText.Text = "当前预览：" + ((TextBlock)((StackPanel)((ListBoxItem)SkinGallery.SelectedItem).Content).Children[1]).Text;
        SetStatus("皮肤已在此窗口预览，保存后应用。");
    }
    internal bool TryPreviewSkin(string path, out string? error, string? expectedId = null)
    {
        try
        {
            var skin = SettingsSkin.Load(path, expectedId);
            SkinGallery.SelectedIndex = -1;
            Resources.MergedDictionaries[0] = skin.Resources;
            _draft.Config.Appearance.CurrentSkin = skin.Id;
            _customSkinSource = Path.GetFullPath(path);
            CustomSkinPath.Text = _customSkinSource;
            CurrentSkinText.Text = "当前预览：" + skin.Name;
            SetStatus("自定义皮肤校验通过，保存后应用。");
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            error = ex.Message;
            return false;
        }
    }
    private void ImportSkin_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "导入 JSON 皮肤", Filter = "JSON 皮肤|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true && !TryPreviewSkin(dialog.FileName, out var error)) SetStatus("皮肤未导入：" + error, true);
    }

    // Safe to call from download callbacks on a worker thread. Progress uses 0-100.
    public void SetModelStatus(string modelId, string status, bool busy = false, double? progress = null)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetModelStatus(modelId, status, busy, progress)); return; }
        _models.FirstOrDefault(m => m.Id == modelId)?.Update(status, progress, busy);
    }
    public void SetModelAvailability(string modelId, bool installed, bool repair, string? status = null)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetModelAvailability(modelId, installed, repair, status)); return; }
        var item = _models.FirstOrDefault(m => m.Id == modelId);
        // A refresh must not overwrite an operation that has already started.
        if (item is null || item.IsBusy) return;
        item.SetAvailability(installed, repair);
        if (status is not null) item.Update(status, null, false);
    }
    private void DownloadModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _models.FirstOrDefault(m => m.Id == id) is not { CanAct: true } item) return;
        if (item.IsInstalled)
        {
            if (ModelDeleteRequested is null) { SetStatus("翻译包删除尚未接入。", true); return; }
            try { SetModelStatus(id, "正在删除翻译包…", true); ModelDeleteRequested.Invoke(id); }
            catch { SetModelStatus(id, "删除未能启动，请重试。"); }
            return;
        }
        if (ModelDownloadRequested is null) { SetStatus("模型下载尚未接入，请联系主程序集成。", true); return; }
        try { SetModelStatus(id, "等待下载…", true, 0); ModelDownloadRequested.Invoke(id); }
        catch { SetModelStatus(id, "下载未能启动，请重试。"); SetStatus("模型下载未能启动。", true); }
    }
    private void ImportModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _models.FirstOrDefault(m => m.Id == id)?.IsBusy == true) return;
        if (ModelImportRequested is null) { SetStatus("模型导入尚未接入，请联系主程序集成。", true); return; }
        var dialog = new OpenFileDialog { Title = id == "opus-mt-en-zh" ? "导入英译中离线包" : "导入中译英离线包", Filter = "离线翻译包（ZIP）|*.zip", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try { SetModelStatus(id, "正在导入并校验…", true, 0); ModelImportRequested.Invoke(id, dialog.FileName); }
        catch { SetModelStatus(id, "导入未能启动，请重试。"); SetStatus("模型导入未能启动。", true); }
    }
    private async void ImportOcr_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "导入离线 OCR 组件", Filter = "离线 OCR 组件（ZIP）|*.zip", CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        ImportOcrButton.IsEnabled = false;
        OcrPackStatus.Text = "正在导入并校验离线 OCR…";
        try
        {
            await OfflineOcrPack.ImportAsync(picker.FileName, OfflineOcrService.ImportedRuntime, CancellationToken.None);
            OcrPackStatus.Text = "已导入 · 可脱机使用";
        }
        catch (InvalidDataException error)
        {
            OcrPackStatus.Text = error.Message;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OcrPackStatus.Text = "导入失败，请检查 ZIP、目录权限和剩余空间后重试。";
        }
        finally { ImportOcrButton.IsEnabled = true; }
    }

    private void RefreshModels_Click(object sender, RoutedEventArgs e) => RequestModelRefresh(true);
    private void RequestModelRefresh(bool showMissing)
    {
        if (ModelRefreshRequested is null) { if (showMissing) SetStatus("模型状态检测尚未接入。", true); return; }
        try { ModelRefreshRequested.Invoke(); }
        catch { SetStatus("模型状态刷新失败，请重试。", true); }
    }
    private static bool HasBindingError(DependencyObject node)
    {
        if (Validation.GetHasError(node)) return true;
        return LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>().Any(HasBindingError);
    }
    public bool TrySave()
    {
        if (_saving || _closed) return false;
        Keyboard.ClearFocus();
        if (HasBindingError(this)) { SetStatus("请修正输入格式；窗口尺寸必须是有效数字。", true); return false; }
        _draft.Config.Translation.SelectionModifiers = new[] { (ModifierCtrl, "Ctrl"), (ModifierAlt, "Alt"), (ModifierShift, "Shift"), (ModifierWin, "Win") }
            .Where(item => item.Item1.IsChecked == true).Select(item => item.Item2).ToList();
        if (_draft.Validate() is { } error) { SetStatus(error, true); return false; }
        if (ConfigSaved is null) { SetStatus("保存尚未接入主程序，当前修改仍保留在此窗口。", true); return false; }
        _saving = true;
        SaveButton.IsEnabled = false;
        try
        {
            if (_customSkinSource is not null) _draft.Config.Appearance.UserSkinDir = SettingsSkin.Install(_customSkinSource, _skinRoot, _draft.Config.Appearance.CurrentSkin);
            var snapshot = _draft.Snapshot();
            SearchShortcutNotice = null;
            ScreenshotShortcutNotice = null;
            ConfigSaved.Invoke(snapshot);
            if ((ScreenshotShortcutNotice ?? SearchShortcutNotice) is { } notice) SetStatus("设置已保存。" + notice, true);
            else SetStatus("设置已保存。");
            return true;
        }
        catch
        {
            // Keep host failures in the draft without exposing arbitrary exception text.
            SetStatus("保存失败，修改仍保留；请检查配置和自定义皮肤文件后重试。", true);
            return false;
        }
        finally { _saving = false; SaveButton.IsEnabled = true; }
    }
    private void Save_Click(object sender, RoutedEventArgs e) => TrySave();
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}





