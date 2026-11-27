using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TYPouch.App.FlyingMouse;
using TYPouch.App.Lan;
using TYPouch.App.Search;
using TYPouch.App.Services;
using TYPouch.Core.Lan;

namespace TYPouch.App.Views;

public partial class LanPanel : UserControl
{
    private LanController? _controller;
    private bool _atBottom = true;
    private bool _sendActive;
    private DispatcherOperation? _recordNavigation;
    private LanDevice? _navigationPeer;
    private LanRecord[]? _attentionRecords;
    private readonly HashSet<LanRecord> _highlightedFiles = new();
    private long _navigationVersion;
    private long? _lastDragEnterLog;
    private long? _lastDragOverErrorLog;
    internal AppLog? DiagnosticLog { get; set; }
    private readonly Dictionary<string, string> _drafts = new();
    // Keep clipboard access local to the view and replaceable for isolated UI validation.
    internal Func<IDataObject?> ClipboardReader { get; set; } = Clipboard.GetDataObject;
    internal Action<IDataObject> ClipboardWriter { get; set; } = data => Clipboard.SetDataObject(data, true);
    public event Action<bool>? DialogStateChanged;
    public LanPanel()
    {
        InitializeComponent();
        if (FlyingMouseForegroundIntegrity.IsCurrentProcessHigh) ElevatedDragNotice.Visibility = Visibility.Visible;
        CommandManager.AddPreviewCanExecuteHandler(this, OnClipboardCanExecute);
        CommandManager.AddPreviewExecutedHandler(this, OnClipboardExecuted);
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) ClearFileHighlights();
            UpdateReadVisibility();
        };
    }

    public void Attach(LanController controller)
    {
        _controller = controller; DataContext = controller;
        controller.Records.CollectionChanged += OnRecordsChanged;
    }

    public void SetFilter(string text) => _controller?.Filter(text);
    internal void ShowConversation(string? peerId = null, bool filesOnly = false)
    {
        if (_controller is null) return;
        // Capture attention before showing the window can acknowledge visible records.
        var attention = _controller.Records.Where(r => !r.Outgoing &&
            (r.IsFile ? !r.FileNoticeSeen : !filesOnly && r.State != "Read")).ToArray();
        bool openRemovedHistory = peerId is not null && attention.Any(r => r.PeerId == peerId);
        var wanted = peerId is not null && (openRemovedHistory || !_controller.IsRemovedDevice(peerId))
            ? peerId : attention.LastOrDefault(r => !_controller.IsRemovedDevice(r.PeerId))?.PeerId;
        if (wanted is null) return;
        _controller.SetViewState(false, false, Array.Empty<LanRecord>(), Array.Empty<LanRecord>());
        _controller.SelectConversationPeer(wanted, openRemovedHistory);
        if (_controller.Selected is { } selected)
        {
            var records = attention.Where(r => _controller.RecordsView.Contains(r) || _controller.TasksView.Contains(r)).ToArray();
            if (records.Length > 0) QueueRecordNavigation(selected, records);
        }
    }

    private void QueueRecordNavigation(LanDevice peer, LanRecord[]? attention = null)
    {
        _recordNavigation?.Abort();
        long version = ++_navigationVersion;
        _navigationPeer = peer; _attentionRecords = attention;
        _controller?.SetViewState(false, false, Array.Empty<LanRecord>(), Array.Empty<LanRecord>());
        _recordNavigation = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (version != _navigationVersion) return;
            try
            {
                if (!IsVisible || !ReferenceEquals(_controller?.Selected, peer)) return;
                UpdateLayout();
                if (version != _navigationVersion || !ReferenceEquals(_controller?.Selected, peer)) return;
                // A completed file may move from tasks to history before layout finishes.
                var conversation = attention is null ? ConversationList.Items.OfType<LanRecord>().LastOrDefault()
                    : attention.FirstOrDefault(r => ConversationList.Items.Contains(r));
                var transfer = attention is null ? TransferList.Items.OfType<LanRecord>().LastOrDefault()
                    : attention.FirstOrDefault(r => TransferList.Items.Contains(r));
                if (conversation is not null) ConversationList.ScrollIntoView(conversation);
                if (transfer is not null) TransferList.ScrollIntoView(transfer);
                UpdateLayout();
            }
            finally
            {
                if (version == _navigationVersion)
                {
                    _recordNavigation = null; _navigationPeer = null; _attentionRecords = null;
                    UpdateReadVisibility();
                }
            }
        });
    }
    internal bool IsGeneratingContainers => new[] { DeviceList, ConversationList, TransferList }
        .Any(list => list.ItemContainerGenerator.Status == GeneratorStatus.GeneratingContainers);
    private void HighlightNewFiles(IEnumerable<LanRecord> records)
    {
        foreach (var record in records.Where(r => r.IsFile && !r.Outgoing && !r.FileNoticeSeen))
        {
            _highlightedFiles.Add(record);
            record.IsFileArrivalHighlighted = true;
        }
    }
    private void ClearFileHighlights()
    {
        foreach (var record in _highlightedFiles) record.IsFileArrivalHighlighted = false;
        _highlightedFiles.Clear();
    }
    public void UpdateReadVisibility()
    {
        if (_recordNavigation is not null)
        {
            _controller?.SetViewState(false, false, Array.Empty<LanRecord>(), Array.Empty<LanRecord>());
            return;
        }
        var visible = new List<LanRecord>();
        var visibleFiles = new List<LanRecord>();
        if (IsVisible && ConversationList.ActualHeight > 0)
            foreach (var item in ConversationList.Items.OfType<LanRecord>())
                if (!item.Outgoing && ConversationList.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container && container.ActualHeight > 0)
                {
                    var bounds = container.TransformToAncestor(ConversationList).TransformBounds(new Rect(container.RenderSize));
                    if (bounds.Bottom > 0 && bounds.Top < ConversationList.ActualHeight)
                    { if (item.IsFile) visibleFiles.Add(item); else visible.Add(item); }
                }
        if (IsVisible && TransferList.ActualHeight > 0)
            foreach (var item in TransferList.Items.OfType<LanRecord>())
                if (!item.Outgoing && TransferList.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container && container.ActualHeight > 0)
                {
                    var bounds = container.TransformToAncestor(TransferList).TransformBounds(new Rect(container.RenderSize));
                    if (bounds.Bottom > 0 && bounds.Top < TransferList.ActualHeight) visibleFiles.Add(item);
                }
        // Latch before SetViewState marks visible files as seen; progress refreshes keep the cue.
        HighlightNewFiles(visibleFiles);
        _controller?.SetViewState(IsVisible, Window.GetWindow(this)?.IsActive == true, visible, visibleFiles);
    }

    private void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        var previous = e.RemovedItems.OfType<LanDevice>().FirstOrDefault();
        ClearFileHighlights();
        if (previous is not null) _drafts[DraftKey(previous)] = MessageInput.Text;
        var next = e.AddedItems.OfType<LanDevice>().FirstOrDefault();
        MessageInput.Text = next is not null && _drafts.TryGetValue(DraftKey(next), out var draft) ? draft : "";
        if (next is not null && (!ReferenceEquals(next, _navigationPeer) || _attentionRecords is null))
            QueueRecordNavigation(next);
    }

    // A protocol route change must keep the same client's unsent text.
    private static string DraftKey(LanDevice device) => string.IsNullOrWhiteSpace(device.Peer.Address) ? device.Id : device.Peer.Address.ToUpperInvariant();
    private void OnRecordsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _atBottom && _recordNavigation is null)
        {
            long version = _navigationVersion;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (version != _navigationVersion || _recordNavigation is not null) return;
                if (ConversationList.Items.Count > 0) ConversationList.ScrollIntoView(ConversationList.Items[^1]);
                UpdateReadVisibility();
            });
        }
    }

    private void OnConversationScroll(object sender, ScrollChangedEventArgs e)
    {
        _atBottom = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 3;
        UpdateReadVisibility();
    }

    private void OnTransferScroll(object sender, ScrollChangedEventArgs e) => UpdateReadVisibility();

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RunAsync(() => _controller!.RefreshAsync());
    private async void OnToggleService(object sender, RoutedEventArgs e)
    {
        if (_controller is null || sender is not Button button) return;
        button.IsEnabled = false;
        try { await RunAsync(() => _controller.SetEnabledAsync(!_controller.Preferences.Enabled)); }
        finally { button.IsEnabled = true; }
    }
    private void OnChatTab(object sender, RoutedEventArgs e) { if (_controller is not null) _controller.ShowTasks = false; UpdateReadVisibility(); }
    private void OnTasksTab(object sender, RoutedEventArgs e) { if (_controller is not null) _controller.ShowTasks = true; UpdateReadVisibility(); }

    private void Modal(Action action)
    {
        DialogStateChanged?.Invoke(true);
        try { action(); }
        catch (Exception ex) when (LanController.Expected(ex)) { ShowError(ex.Message); }
        finally { DialogStateChanged?.Invoke(false); }
    }

    private void OnRename(object sender, RoutedEventArgs e) => Modal(() =>
    {
        var value = LanDialogs.Prompt(Window.GetWindow(this), "修改客户端名称", "其他客户端将看到此名称（1至40字符）", _controller!.MyName);
        if (value is not null) _controller.ChangeName(value);
    });

    private void OnReceiveSettings(object sender, RoutedEventArgs e) => Modal(() =>
    {
        var owner = Window.GetWindow(this);
        var window = LanDialogs.Create(owner, "文件接收设置", 560, 455);
        var root = new DockPanel { Margin = new Thickness(20) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var directoryText = new TextBlock { Text = _controller!.Preferences.ReceiveDirectory, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var thirdParty = new CheckBox
        {
            Content = "启用第三方协议兼容（内网通、飞秋、飞鸽）",
            IsChecked = _controller.Preferences.ThirdPartyEnabled,
            Margin = new Thickness(0, 16, 0, 4)
        };
        var activeReceive = new CheckBox
        {
            Content = "允许内网通主动发送文件",
            IsChecked = _controller.Preferences.AllowNwtActiveReceive,
            IsEnabled = thirdParty.IsChecked == true,
            Margin = new Thickness(0, 4, 0, 4)
        };
        thirdParty.Checked += (_, _) => activeReceive.IsEnabled = true;
        thirdParty.Unchecked += (_, _) => activeReceive.IsEnabled = false;
        var hint = new TextBlock
        {
            Text = "开启主动发送后，内网通发来的主动发送文件无需确认，存入默认接收目录下以对方客户端名称命名的子目录。修改端口在下次启动 TYPouch 后生效。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11
        };
        var choose = LanDialogs.Button("选择目录…", () =>
        {
            var dialog = new OpenFolderDialog { Title = "默认接收目录（主动发送按发送端电脑名归档）", Multiselect = false };
            if (Directory.Exists(_controller.Preferences.ReceiveDirectory)) dialog.InitialDirectory = _controller.Preferences.ReceiveDirectory;
            if (dialog.ShowDialog(owner) == true) directoryText.Text = dialog.FolderName;
        });
        var ports = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        ports.ColumnDefinitions.Add(new ColumnDefinition());
        ports.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        ports.ColumnDefinitions.Add(new ColumnDefinition());
        ports.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        ports.ColumnDefinitions.Add(new ColumnDefinition());
        var nativePort = new TextBox { Text = _controller.Preferences.NativePort.ToString(), ToolTip = "TYPouch 自有协议" };
        var neiwangtongPort = new TextBox { Text = _controller.Preferences.NeiwangtongPort.ToString(), ToolTip = "内网通起始端口（1024–65533），还使用后续两个端口" };
        var ipmsgPort = new TextBox { Text = _controller.Preferences.IpmsgPort.ToString(), ToolTip = "飞秋 / 飞鸽" };
        AddPortEditor(ports, 0, "TYPouch 端口", nativePort);
        AddPortEditor(ports, 2, "内网通端口", neiwangtongPort);
        AddPortEditor(ports, 4, "飞秋 / 飞鸽端口", ipmsgPort);
        actions.Children.Add(LanDialogs.Button("取消", window.Close));
        var saving = false;
        actions.Children.Add(LanDialogs.Button("保存", async () =>
        {
            if (saving) return;
            saving = true;
            try
            {
                if (!int.TryParse(nativePort.Text, out var native) || !int.TryParse(neiwangtongPort.Text, out var neiwangtong) || !int.TryParse(ipmsgPort.Text, out var ipmsg))
                    throw new ArgumentException("端口必须是数字。");
                await _controller.ConfigureReceivingAsync(directoryText.Text, thirdParty.IsChecked == true, activeReceive.IsChecked == true, native, neiwangtong, ipmsg);
                window.Close();
            }
            catch (Exception ex) when (LanController.Expected(ex)) { ShowError(ex.Message, window); }
            finally { saving = false; }
        }));
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = "默认接收目录", FontWeight = FontWeights.SemiBold });
        content.Children.Add(directoryText);
        content.Children.Add(choose);
        content.Children.Add(ports);
        content.Children.Add(thirdParty);
        content.Children.Add(activeReceive);
        content.Children.Add(hint);
        root.Children.Add(content);
        window.Content = root;
        window.ShowDialog();

        static void AddPortEditor(Grid grid, int column, string label, TextBox input)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = label, FontSize = 11 });
            panel.Children.Add(input);
            Grid.SetColumn(panel, column);
            grid.Children.Add(panel);
        }
    });

    private void OnNetworks(object sender, RoutedEventArgs e) => Modal(() =>
    {
        var window = LanDialogs.Create(Window.GetWindow(this), "发现网段", 520, 370);
        var root = new DockPanel { Margin = new Thickness(20) };
        var bottom = new StackPanel();
        bottom.Children.Add(new TextBlock { Text = "添加额外 IPv4 网段（/20至/32，总计最多4096地址）", TextWrapping = TextWrapping.Wrap });
        var input = LanDialogs.Input("192.168.20.0/24"); bottom.Children.Add(input);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var list = new ListBox { MinHeight = 70, ItemsSource = _controller!.Preferences.ExtraSubnets.ToArray() };
        void RefreshList() => list.ItemsSource = _controller.Preferences.ExtraSubnets.ToArray();
        actions.Children.Add(LanDialogs.Button("添加", () =>
        {
            try
            {
                var value = input.Text.Trim(); LanSubnet.Parse(value);
                if (_controller.Preferences.ExtraSubnets.Contains(value)) return;
                var all = _controller.Preferences.ExtraSubnets.Append(value).SelectMany(s => LanSubnet.Parse(s).Hosts()).Distinct().Take(4097).Count();
                if (all > 4096 || _controller.Preferences.ExtraSubnets.Count >= 16) throw new ArgumentException("最多16个网段且总计不超过4096地址。");
                _controller.Preferences.ExtraSubnets.Add(value); _controller.SavePreferences(); RefreshList();
            }
            catch (Exception ex) when (LanController.Expected(ex)) { ShowError(ex.Message, window); }
        }));
        actions.Children.Add(LanDialogs.Button("移除", () => { if (list.SelectedItem is string subnet) { _controller.Preferences.ExtraSubnets.Remove(subnet); _controller.SavePreferences(); RefreshList(); } }));
        actions.Children.Add(LanDialogs.Button("完成并刷新", window.Close)); bottom.Children.Add(actions);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        var head = new TextBlock { Text = "本机活动网卡所在网段自动发现；这里添加额外可达网段。\n仅能发现已开启局域网接收的 TYPouch，不自动修改防火墙。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(head, Dock.Top); root.Children.Add(head); root.Children.Add(list); window.Content = root; window.ShowDialog();
        _ = RunAsync(() => _controller.RefreshAsync());
    });

    private void OnGroups(object sender, RoutedEventArgs e) => Modal(() =>
    {
        var window = LanDialogs.Create(Window.GetWindow(this), "管理分组", 470, 350);
        var root = new DockPanel { Margin = new Thickness(20) };
        var list = new ListBox { ItemsSource = _controller!.Preferences.Groups.ToArray() };
        var bottom = new StackPanel(); var input = LanDialogs.Input(); bottom.Children.Add(input);
        var actions = new WrapPanel();
        void Edit(Action action) { try { action(); list.ItemsSource = _controller.Preferences.Groups.ToArray(); input.Clear(); } catch (Exception ex) when (LanController.Expected(ex)) { ShowError(ex.Message, window); } }
        actions.Children.Add(LanDialogs.Button("新建", () => Edit(() => _controller.AddGroup(input.Text))));
        actions.Children.Add(LanDialogs.Button("改名", () => { if (list.SelectedItem is string group) Edit(() => _controller.RenameGroup(group, input.Text)); }));
        actions.Children.Add(LanDialogs.Button("删除", () => { if (list.SelectedItem is string group) Edit(() => _controller.DeleteGroup(group)); }));
        actions.Children.Add(LanDialogs.Button("完成", window.Close)); bottom.Children.Add(actions);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom); root.Children.Add(list); window.Content = root; window.ShowDialog();
    });

    private void OnMoveGroup(object sender, RoutedEventArgs e) => Modal(() =>
    {
        if (_controller?.Selected is null) return;
        var window = LanDialogs.Create(Window.GetWindow(this), "移动设备到分组", 380, 280);
        var root = new DockPanel { Margin = new Thickness(20) };
        var list = new ListBox { ItemsSource = _controller.Preferences.Groups.ToArray(), SelectedItem = _controller.Selected.Group };
        var button = LanDialogs.Button("保存", () => { if (list.SelectedItem is string group) _controller.MoveSelectedTo(group); window.Close(); });
        DockPanel.SetDock(button, Dock.Bottom); root.Children.Add(button); root.Children.Add(list); window.Content = root; window.ShowDialog();
    });

    private void OnPickFiles(object sender, RoutedEventArgs e) => Modal(() =>
    {
        var target = _controller?.Selected?.Peer;
        var dialog = CreateSendFileDialog();
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            RememberSendDirectory(dialog.FileNames[0], false);
            StartFiles(dialog.FileNames, target);
        }
    });
    private void OnPickFolder(object sender, RoutedEventArgs e) => Modal(() =>
    {
        var target = _controller?.Selected?.Peer;
        var dialog = CreateSendFolderDialog();
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            RememberSendDirectory(dialog.FolderNames[0], true);
            StartFiles(dialog.FolderNames, target);
        }
    });
    private OpenFileDialog CreateSendFileDialog() => new()
    {
        Title = "选择并发送文件", Multiselect = true,
        InitialDirectory = ExistingSendDirectory(_controller?.Preferences.LastSendFileDirectory)
    };
    private OpenFolderDialog CreateSendFolderDialog() => new()
    {
        Title = "选择并发送文件夹", Multiselect = true,
        InitialDirectory = ExistingSendDirectory(_controller?.Preferences.LastSendFolderDirectory)
    };
    private static string ExistingSendDirectory(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory) && Directory.Exists(directory) ? directory : "";
    private void RememberSendDirectory(string path, bool folder)
    {
        if (_controller is null) return;
        // Store the browsing location only after the user confirms a selection.
        string directory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path;
        if (folder) _controller.Preferences.LastSendFolderDirectory = directory;
        else _controller.Preferences.LastSendFileDirectory = directory;
        _controller.SavePreferences();
    }
    private void StartFiles(IEnumerable<string> paths, LanPeer? target)
    {
        if (target is null) { ShowError("请先选择一个客户端，离线文件将留在本机排队。"); return; }
        _ = RunAsync(() => _controller!.SendFilesAsync(paths, false, target));
    }
    private void OnDragOver(object sender, DragEventArgs e)
    {
        var entering = e.RoutedEvent == DragDrop.PreviewDragEnterEvent;
        var recordArrival = entering && DiagnosticLog is not null && DragLogDue(ref _lastDragEnterLog);
        bool? nativeFiles = null;
        try
        {
            nativeFiles = HasClipboardFiles(e.Data);
            if (recordArrival) RecordDragArrival(AppLogEvent.LanDragEnter, e, nativeFiles, 1);
            if (!nativeFiles.Value) return;
            e.Handled = true;
            e.Effects = _controller?.CanSendFiles == true && e.AllowedEffects.HasFlag(DragDropEffects.Copy)
                ? DragDropEffects.Copy : DragDropEffects.None;
            if (_controller?.CanSendFiles != true) SetClipboardNotice("拖入前请先选择一个客户端；对方离线时文件在本机排队。");
        }
        catch (Exception error) when (ClipboardFailure(error))
        {
            if (recordArrival && nativeFiles is null) RecordDragArrival(AppLogEvent.LanDragEnter, e, null, 1);
            if (entering ? recordArrival : DragLogDue(ref _lastDragOverErrorLog)) RecordDragError(error, entering ? 1 : 2);
            e.Effects = DragDropEffects.None; e.Handled = true; ClipboardError(error);
        }
    }
    private void OnDrop(object sender, DragEventArgs e)
    {
        bool? nativeFiles = null;
        try
        {
            nativeFiles = HasClipboardFiles(e.Data);
            RecordDragArrival(AppLogEvent.LanDragDrop, e, nativeFiles, 3);
            if (!nativeFiles.Value) return;
            // Handle the tunnel event before an editor consumes the shell file drop.
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            if (!e.AllowedEffects.HasFlag(DragDropEffects.Copy)) return;
            PasteFiles(e.Data);
            e.Effects = DragDropEffects.Copy;
        }
        catch (Exception error) when (ClipboardFailure(error))
        {
            if (nativeFiles is null) RecordDragArrival(AppLogEvent.LanDragDrop, e, null, 3);
            RecordDragError(error, 3);
            e.Effects = DragDropEffects.None; e.Handled = true; ClipboardError(error);
        }
    }

    private static bool DragLogDue(ref long? last)
    {
        var now = Stopwatch.GetTimestamp();
        if (last is { } before && Stopwatch.GetElapsedTime(before, now).TotalSeconds < 1) return false;
        last = now;
        return true;
    }

    private void RecordDragArrival(AppLogEvent eventId, DragEventArgs e, bool? nativeFiles, int stage)
    {
        if (DiagnosticLog is not { DetailedLogging: true } log) return;
        bool? autoFiles = null;
        // The converted probe is diagnostic only; it never changes the native FileDrop decision.
        if (nativeFiles.HasValue)
            try { autoFiles = e.Data.GetDataPresent(DataFormats.FileDrop, true); }
            catch (Exception error) when (ClipboardFailure(error)) { RecordDragError(error, stage); }
        // Preserve AllowedEffects, including Scroll; bits 8..12 are fixed state/probe flags.
        var detail = (int)e.AllowedEffects | (_controller?.CanSendFiles == true ? 0x100 : 0)
            | (nativeFiles == true ? 0x200 : 0) | (autoFiles == true ? 0x400 : 0)
            | (nativeFiles.HasValue ? 0x800 : 0) | (autoFiles.HasValue ? 0x1000 : 0);
        log.QueueWrite(eventId, AppLogLevel.Debug, detail: detail);
    }

    private void RecordDragError(Exception error, int stage) =>
        DiagnosticLog?.TryWrite(AppLogEvent.LanDragError, AppLogLevel.Warning, errorCode: error.HResult, detailCode: stage);
    private async void OnSend(object sender, RoutedEventArgs e) => await SendAsync();
    private async void OnMessageKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && !e.IsRepeat) { e.Handled = true; await SendAsync(); }
    }
    private static bool HasClipboardFiles(IDataObject? data) => data?.GetDataPresent(DataFormats.FileDrop, false) == true;
    private void OnClipboardCanExecute(object sender, CanExecuteRoutedEventArgs e)
    { if (e.Command == ApplicationCommands.Paste) OnCanPasteFiles(sender, e); }
    private void OnClipboardExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command == ApplicationCommands.Paste) OnPasteFiles(sender, e);
        else if (e.Command == ApplicationCommands.Copy) OnCopyMessage(sender, e);
    }
    private static bool ClipboardFailure(Exception error) => error is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or SecurityException;
    // Files may enter the local outbox while text messages still require a live peer.
    private void OnCanPasteFiles(object sender, CanExecuteRoutedEventArgs e)
    {
        try
        {
            if (!HasClipboardFiles(ClipboardReader())) return;
            e.CanExecute = _controller?.CanSendFiles == true;
            e.Handled = true;
        }
        catch (Exception error) when (ClipboardFailure(error)) { e.CanExecute = false; e.Handled = true; }
    }
    private void OnPasteFiles(object sender, ExecutedRoutedEventArgs e)
    {
        try
        {
            var data = ClipboardReader();
            if (!HasClipboardFiles(data)) return;
            e.Handled = true;
            PasteFiles(data!);
        }
        catch (Exception error) when (ClipboardFailure(error)) { e.Handled = true; ClipboardError(error); }
    }
    private void PasteFiles(IDataObject data)
    {
        if (_controller?.CanSendFiles != true || _controller.Selected is not { } selected)
            throw new InvalidOperationException("请先选择一个客户端，离线文件将留在本机排队。");
        if (data.GetData(DataFormats.FileDrop, false) is not string[] paths || paths.Length == 0)
            throw new InvalidOperationException("剪贴板文件列表为空，请重新复制。");
        var roots = paths.Select(FileActionService.ExistingPath).Distinct(StringComparer.OrdinalIgnoreCase).Take(65).ToArray();
        if (roots.Length > 64) throw new InvalidOperationException("一次最多发送64个根文件或文件夹。");
        if (selected.Peer.Protocol != LanProtocol.Native && roots.Any(Directory.Exists))
            throw new InvalidOperationException("文件夹传输需对方使用 TYPouch；第三方客户端仅支持普通文件。");
        // Clipboard cut data is deliberately sent as a copy; source items are never removed.
        StartFiles(roots, selected.Peer);
        SetClipboardNotice($"正在处理 {roots.Length} 项文件/文件夹，请查看传输列表状态。");
    }
    private void OnCopyMessage(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.OriginalSource is not TextBox { IsReadOnly: true, SelectionLength: > 0, DataContext: LanRecord } text) return;
        e.Handled = true;
        try { var data = new DataObject(); data.SetText(text.SelectedText); ClipboardWriter(data); }
        catch (Exception error) when (ClipboardFailure(error)) { ClipboardError(error); }
    }
    private void OnCopyReceivedFile(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not LanRecord { CanOpen: true, SavedPath: { } path }) return;
        try
        {
            var data = new DataObject(); data.SetFileDropList(new StringCollection { FileActionService.ExistingPath(path) });
            using var effect = new MemoryStream(new byte[] { 1, 0, 0, 0 }, false);
            data.SetData("Preferred DropEffect", effect);
            ClipboardWriter(data);
            SetClipboardNotice("已复制文件/文件夹，可在资源管理器中粘贴。");
        }
        catch (Exception error) when (ClipboardFailure(error)) { ClipboardError(error); }
    }
    private void ClipboardError(Exception error) => SetClipboardNotice(error switch
    {
        // Only CLIPBRD_E_CANT_OPEN identifies a busy clipboard; other OLE failures have different causes.
        ExternalException { HResult: unchecked((int)0x800401D0) } => "剪贴板正被占用，请稍后重试。",
        ExternalException => "文件拖放或剪贴板操作失败，请重试。",
        UnauthorizedAccessException => "没有权限读取文件或剪贴板，请检查后重试。",
        _ => error.Message
    });
    private void SetClipboardNotice(string text) { ClipboardNotice.Text = text; ClipboardNotice.Visibility = Visibility.Visible; }
    private void OnShowNewFiles(object sender, RoutedEventArgs e)
    {
        ShowConversation(filesOnly: true);
    }
    private async Task SendAsync()
    {
        if (_controller is null || _sendActive || string.IsNullOrWhiteSpace(MessageInput.Text)) return;
        _sendActive = true;
        try
        {
            if (!_controller.CanSend) throw new InvalidOperationException("请选择在线客户端并开启接收。");
            var draftKey = DraftKey(_controller.Selected!);
            var target = _controller.Selected!.Peer; var text = MessageInput.Text;
            await _controller.SendMessageAsync(text, target);
            if (_controller.Selected is { } current && DraftKey(current) == draftKey && MessageInput.Text == text) MessageInput.Clear();
            if (_drafts.TryGetValue(draftKey, out var sent) && sent == text) _drafts[draftKey] = "";
        }
        catch (Exception ex) when (LanController.Expected(ex)) { ShowError(ex.Message); }
        finally { _sendActive = false; }
    }
    private void OnSaveFile(object sender, RoutedEventArgs e) => Modal(() => { if ((sender as Button)?.Tag is LanRecord r) ReceiveFile(r, _controller!.Preferences.ReceiveDirectory); });
    private void OnRejectFile(object sender, RoutedEventArgs e) { if ((sender as Button)?.Tag is LanRecord r) _controller?.RespondToOffer(r, null); }
    private void OnSaveAsFile(object sender, RoutedEventArgs e) => Modal(() =>
    {
        if ((sender as Button)?.Tag is not LanRecord r || !r.CanReceive) return;
        if (r.Offer?.Manifest.Entries is { Count: 1 } entries && !entries[0].IsDirectory)
        {
            var dialog = new SaveFileDialog { Title = "另存为并接收", FileName = entries[0].RelativePath, OverwritePrompt = false };
            if (dialog.ShowDialog(Window.GetWindow(this)) == true) ReceiveFile(r, Path.GetDirectoryName(dialog.FileName)!, Path.GetFileName(dialog.FileName));
        }
        else
        {
            var dialog = new OpenFolderDialog { Title = "选择接收目录" };
            if (dialog.ShowDialog(Window.GetWindow(this)) == true) ReceiveFile(r, dialog.FolderName);
        }
    });
    private void OnSaveAll(object sender, RoutedEventArgs e) => Modal(() =>
    {
        if (_controller is null) return;
        var batch = new ReceiveBatch();
        foreach (var r in _controller.PendingForSelected().ToArray()) ReceiveFile(r, _controller.Preferences.ReceiveDirectory, batch: batch);
    });
    private void OnRejectAll(object sender, RoutedEventArgs e) { if (_controller is null) return; foreach (var r in _controller.PendingForSelected()) _controller.RespondToOffer(r, null); }
    private void OnSaveAsAll(object sender, RoutedEventArgs e) => Modal(() =>
    {
        if (_controller is null) return;
        var pending = _controller.PendingForSelected().ToArray(); if (pending.Length == 0) return;
        var dialog = new OpenFolderDialog { Title = "为这些待接收文件选择保存目录" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        { var batch = new ReceiveBatch(); foreach (var r in pending) ReceiveFile(r, dialog.FolderName, batch: batch); }
    });
    private sealed class ReceiveBatch { public FileConflictPolicy? Policy; public bool Skip; }
    private void ReceiveFile(LanRecord record, string directory, string? name = null, ReceiveBatch? batch = null)
    {
        if (_controller is null || !record.CanReceive || record.Offer is not { } offer) return;
        var root = offer.Manifest.Entries.First(e => !e.RelativePath.Contains('/'));
        directory = Path.GetFullPath(directory); Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, name ?? root.RelativePath);
        ReceiveDecision? decision = new(directory, name);
        if (Path.Exists(target))
        {
            bool replaceable = offer.Manifest.Entries.Count == 1 && !root.IsDirectory && File.Exists(target);
            if (batch?.Skip == true) decision = decision with { Skip = true };
            else if (batch?.Policy == FileConflictPolicy.KeepBoth) { }
            else if (batch?.Policy == FileConflictPolicy.Replace && replaceable)
                decision = decision with { ConflictPolicy = FileConflictPolicy.Replace, ExistingFile = ExistingFileIdentity.Capture(target) };
            else
            {
                var conflict = new LanFileConflictWindow(Window.GetWindow(this), offer, directory, name);
                conflict.ShowDialog(); decision = conflict.Decision;
                if (decision is not null && conflict.ApplyToBatch && batch is not null)
                { batch.Policy = decision.ConflictPolicy; batch.Skip = decision.Skip; }
            }
        }
        if (decision is not null) _controller.RespondToOffer(record, decision);
    }

    private async void OnForceTransfer(object sender, RoutedEventArgs e) { if ((sender as Button)?.Tag is LanRecord r) await RunAsync(() => _controller!.ForceFileAsync(r)); }
    private async void OnRetryFile(object sender, RoutedEventArgs e) { if ((sender as Button)?.Tag is LanRecord r) await RunAsync(() => _controller!.RetryFileAsync(r)); }
    private void OnOpenFile(object sender, RoutedEventArgs e) => Modal(() =>
    {
        if ((sender as Button)?.Tag is not LanRecord { SavedPath: { Length: > 0 } path }) return;
        if (!File.Exists(path) && !Directory.Exists(path)) throw new IOException("文件已被移动或删除。");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    });
    private void OnCancelTransfer(object sender, RoutedEventArgs e) { if ((sender as Button)?.Tag is LanRecord record) _controller?.Cancel(record.Id); }
    private void OnOpenLocation(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not LanRecord { SavedPath: { Length: > 0 } path }) return;
        try { if (!Path.Exists(path)) throw new InvalidOperationException("文件已被移动或删除。"); Process.Start(new ProcessStartInfo("explorer.exe", Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { ShowError(ex.Message); }
    }
    private void OnRemoveDevice(object sender, RoutedEventArgs e)
    {
        if (_controller is null || sender is not MenuItem { DataContext: LanDevice device }) return;
        try { _controller.RemoveOfflineDevice(device); }
        catch (InvalidOperationException ex) { ShowError(ex.Message); }
    }

    private async void OnClearConversation(object sender, RoutedEventArgs e) => await RunAsync(() => _controller!.ClearConversationAsync());
    private async Task RunAsync(Func<Task> work)
    {
        if (_controller is null) return;
        try { await work(); }
        catch (Exception ex) when (LanController.Expected(ex)) { ShowError(ex.Message); }
    }
    private void ShowError(string text, Window? owner = null) => ModalError(text, owner ?? Window.GetWindow(this));
    private void ModalError(string text, Window? owner)
    {
        DialogStateChanged?.Invoke(true);
        try { MessageBox.Show(owner, text, "TYPouch · 局域网", MessageBoxButton.OK, MessageBoxImage.Information); }
        finally { DialogStateChanged?.Invoke(false); }
    }
}
