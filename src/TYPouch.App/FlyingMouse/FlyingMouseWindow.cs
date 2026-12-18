using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Data;
using System.Windows.Documents;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed record FlyingMouseRow(string Id, string Label)
{ public override string ToString() => Label; }
internal sealed record FlyingMouseCard(string Id, string Label, string Name, string State, bool Host, bool Online, bool Active, string OriginalName = "")
{
    public string Accent => !Online ? "#64748B" : Host ? "#2563EB" : "#0D9488";
    public string Surface => Host ? "#EFF6FF" : "#F0FDFA";
    public string Outline => Active ? Accent : Host ? "#BFDBFE" : "#B2E4DC";
    public string StatusColor => Online ? "#15803D" : "#64748B";
    public string Description => Label + " · " + Name + "\n电脑原名：" + OriginalName;
}

// Practice and recording are local canvas operations, without hooks or input injection.
public sealed partial class FlyingMouseWindow : Window
{
    private readonly FlyingMouseController _controller;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _clipboardStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    private readonly TextBlock _target = new() { FontSize = 23, Margin = new(0, 15, 0, 20) };
    private readonly ComboBox _role = new() { MinWidth = 150, ItemsSource = new[] { "作为主机", "作为从机" } };
    private readonly ComboBox _adapter = new() { MinWidth = 360 };
    private readonly Button _enable = new() { MinWidth = 110 };
    private Button _pair = null!, _reconnect = null!, _repairAdministratorInput = null!;
    private readonly TextBlock _pairHint = Hint("选择发现的电脑后请求配对。");
    private readonly ListBox _candidates = new() { Height = 130 };
    private readonly ListBox _trusted = new() { Height = 130 };
    private ListBox _layout = new();
    private readonly List<string> _draft = [];
    private readonly TextBlock _layoutStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 12, 0, 12) };
#if FLYING_MOUSE_GESTURES
    private readonly TextBlock _practiceStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 12) };
    private readonly Canvas _canvas = new() { Height = 230, Background = new SolidColorBrush(Color.FromRgb(243, 248, 247)), ClipToBounds = true };
    private readonly Polyline _stroke = new() { Stroke = Brushes.Teal, StrokeThickness = 2.5 };
    private readonly List<GesturePoint> _points = [];
    private readonly ComboBox _practiceMode = new() { Width = 210, ItemsSource = new[] { "试画（不切换电脑）", "录制向左手势", "录制向右手势", "按键缓冲可用性试验" }, SelectedIndex = 0 };
    private readonly TextBlock _practiceHeading = Heading("按住鼠标中键画一笔，松开后识别");
    private readonly ComboBox _gestureButton = new() { Width = 180, ItemsSource = new[] { "鼠标中键", "鼠标右键", "鼠标左键", "鼠标侧键1", "鼠标侧键2" } };
    private static readonly int[] GestureButtons = [3, 2, 1, 4, 5];
    private readonly TextBlock _templates = new() { Margin = new(0, 10, 0, 8) };
    private readonly Canvas _leftPreview = new() { Width = 190, Height = 100 }, _rightPreview = new() { Width = 190, Height = 100 };
    private bool _drawing;
#endif
    private readonly CheckBox _keyboard = new() { Content = "键盘跟随当前控制目标", Margin = new(0, 10, 0, 10) };
    private readonly CheckBox _clipboardContent = new() { Content = "双向共享剪贴板文字、富文本和图片", Margin = new(0, 10, 0, 10) };
    private readonly CheckBox _clipboardFiles = new() { Content = "双向共享复制的文件和文件夹", Margin = new(0, 10, 0, 10) };
    private readonly CheckBox _confirm = new() { Content = "从机每次连接都需本次确认", Margin = new(0, 10, 0, 10) };
#if FLYING_MOUSE_GESTURES
    private readonly CheckBox _gestures = new() { Content = "启用鼠标手势切换", Margin = new(0, 10, 0, 10) };
#endif
    private readonly CheckBox _indicator = new() { Content = "在当前受控电脑显示绿色鼠标提示", Margin = new(0, 10, 0, 10) };
    private readonly CheckBox _groupIndicator = new() { Content = "多分组时在桌面显示当前分组", Margin = new(0, 10, 0, 10) };
    private readonly CheckBox _automaticEdge = new() { Content = "屏幕边沿自动切换（主机统一控制）", Margin = new(0, 10, 0, 10) };
    private readonly Slider _edgeThreshold = new() { Minimum = 10, Maximum = 300, TickFrequency = 10, IsSnapToTickEnabled = true, Width = 220, Value = 40 };
    private readonly TextBlock _edgeValue = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _recovery = new() { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _switchLeft = new() { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _switchRight = new() { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
    private bool _refreshing, _busy, _dragging;
    private bool _editingSwitchShortcuts, _editingRecovery;
    private string? _draftDigest;
    private Point _dragStart;
    private string? _dragId;
    public FlyingMouseWindow(FlyingMouseController controller)
    {
        _controller = controller;
        _switchLeft.TextChanged += (_, _) => { if (!_refreshing) _editingSwitchShortcuts = true; };
        _switchRight.TextChanged += (_, _) => { if (!_refreshing) _editingSwitchShortcuts = true; };
        _recovery.TextChanged += (_, _) => { if (!_refreshing) _editingRecovery = true; };
        Title = "TYPouch 飞鼠 · 局域网多电脑操控"; Width = 860; Height = 740; MinWidth = 740; MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "WindowBackgroundBrush");
        SetResourceReference(ForegroundProperty, "SearchBoxTextBrush");
        FontFamily = new("Microsoft YaHei UI"); FontSize = 13;
        var root = new DockPanel { Margin = new(24) }; Content = root;
        var header = new StackPanel { Margin = new(0, 0, 0, 14) }; DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        header.Children.Add(new TextBlock { Text = "飞鼠", FontSize = 25, FontWeight = FontWeights.SemiBold });
        header.Children.Add(Hint("同一局域网，一套物理键鼠，向左／向右切换相邻电脑。")); header.Children.Add(_status); header.Children.Add(_clipboardStatus);
        var tabs = new TabControl(); root.Children.Add(tabs);
        tabs.Items.Add(Tab("电脑与配对", BuildDevices())); tabs.Items.Add(Tab("左右布局", BuildLayout()));
        tabs.Items.Add(Tab("切换电脑", BuildControl()));
#if FLYING_MOUSE_GESTURES
        tabs.Items.Add(Tab("手势练习", BuildPractice()));
#endif
        tabs.Items.Add(Tab("设置与说明", BuildSettings()));
        _controller.Changed += Refresh;
        _controller.ClipboardStatusChanged += Refresh;
        _candidates.SelectionChanged += (_, _) => { if (!_refreshing) RefreshConnectionActions(); };
        _trusted.SelectionChanged += (_, _) => { if (!_refreshing) RefreshRemark(_trustedRemark, (_trusted.SelectedItem as FlyingMouseRow)?.Id); };
        Closed += (_, _) => { _controller.Changed -= Refresh; _controller.ClipboardStatusChanged -= Refresh; };
        _role.SelectionChanged += (_, _) => { if (!_refreshing) { controller.Preferences.Host = _role.SelectedIndex == 0; Save(); } };
        _adapter.SelectionChanged += async (_, _) =>
        {
            if (_refreshing || _adapter.SelectedItem is not FlyingMouseAdapter adapter) return;
            await RunAsync(() => controller.SelectNetworkAdapterAsync(adapter));
        };
        _enable.Click += async (_, _) => await RunAsync(async () =>
        { if (controller.Enabled) controller.Disable(); else await controller.StartAsync(); });
        Loaded += async (_, _) => await controller.RefreshNetworkAdaptersAsync();
        _adapter.DropDownOpened += async (_, _) => await controller.RefreshNetworkAdaptersAsync();
        Refresh();
    }
    private UIElement BuildDevices()
    {
        var panel = Page(); panel.Children.Add(Row(_role, _adapter, _enable));
        panel.Children.Add(Hint("键鼠连接的电脑选择“作为主机”，其余电脑选择“作为从机”。两端启用飞鼠并配对后自动共享。"));
        panel.Children.Add(Hint("首次启用优先选择可联网的物理网口；断网保留开关和配对，后台自动重连。需要更换网络时可直接选择其他网口。"));
        panel.Children.Add(Heading("发现的电脑")); panel.Children.Add(_candidates);
        _pair = ActionButton("请求配对", async () =>
        {
            if (_candidates.SelectedItem is FlyingMouseCandidate candidate) await _controller.PairAsync(candidate);
        }); panel.Children.Add(_pair); panel.Children.Add(_pairHint);
        panel.Children.Add(Heading("已配对电脑")); panel.Children.Add(_trusted);
        panel.Children.Add(BuildRemarkEditor(_trustedRemark));
        _reconnect = ActionButton("重新连接", ReconnectAsync);
        panel.Children.Add(Row(ActionButton("断开连接", () => { _controller.Disconnect(); return Task.CompletedTask; }),
            _reconnect,
            ActionButton("删除所选配对", async () =>
        {
            if (_trusted.SelectedItem is FlyingMouseRow row && MessageBox.Show(this, "撤销“" + _controller.DeviceName(row.Id) + "”的飞鼠配对？此后需要双端重新授权。",
                "撤销配对", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes) await _controller.RevokeAsync(row.Id);
        })));
        _repairAdministratorInput = ActionButton("恢复管理员窗口输入", async () =>
        {
            string message = await _controller.RepairAdministratorInputAsync();
            if (message.Length != 0) MessageBox.Show(this, message, "飞鼠", MessageBoxButton.OK, MessageBoxImage.Information);
        });
        panel.Children.Add(_repairAdministratorInput);
        panel.Children.Add(Hint("首次配对须在两端核对相同的 8 位验证码并明确允许。发现信息只是候选，不能直接授予控制权限。")); return panel;
    }
    private async Task ReconnectAsync()
    {
        if (!_controller.Enabled) { await _controller.StartAsync(); return; }
        if (_controller.Preferences.Host)
        {
            var offline = _controller.Trusted.Where(peer => !_controller.IsOnline(peer.Fingerprint)).ToArray();
            foreach (var peer in offline)
                if (_controller.Candidates.FirstOrDefault(candidate => candidate.Fingerprint == peer.Fingerprint) is { } candidate)
                    await _controller.PairAsync(candidate);
            if (offline.Length > 0) { _controller.DragNotice("正在等待对端上线 · 请确认对端已启用飞鼠"); return; }
        }
        await _controller.ResumeSharingAsync();
    }
    private void RefreshConnectionActions()
    {
        bool host = _controller.Preferences.Host;
        _pair.Visibility = host ? Visibility.Visible : Visibility.Collapsed;
        _pair.IsEnabled = host && _controller.Enabled && !_busy && _candidates.SelectedItem is FlyingMouseCandidate;
        _candidates.Visibility = host ? Visibility.Visible : Visibility.Collapsed;
        _pairHint.Text = host ? "选择发现的电脑后请求配对；已配对电脑会自动重连。" : "等待主机发起配对；配对后启用飞鼠即可自动重连。";
        bool offline = _controller.Trusted.Any(peer => !_controller.IsOnline(peer.Fingerprint));
        bool connected = _controller.Enabled && !offline && (_controller.Sharing || _controller.GroupSharing);
        _reconnect.Content = connected ? "已连接" : !_controller.Enabled || offline ? "重新连接" : "恢复控制";
        _reconnect.IsEnabled = !_busy && _controller.Trusted.Count > 0 && !connected &&
            (!_controller.Enabled || offline && host || !offline && _controller.LayoutReady && _controller.InputReady?.Invoke() == true);
        _repairAdministratorInput.Visibility = !host && _controller.Trusted.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _repairAdministratorInput.IsEnabled = !_busy && _controller.CanRepairAdministratorInput;
    }
    private UIElement BuildLayout()
    {
        var panel = Page(); panel.Children.Add(Heading("分组与左右排列"));
        panel.Children.Add(Hint("Ctrl+Alt+↑／↓ 切换相邻组；Ctrl+Alt+1～4 直达指定组。每组都包含主机，同一从机可加入多个组。"));
        _addGroup = ActionButton("新增分组", () => _controller.AddGroup()); panel.Children.Add(_addGroup);
        panel.Children.Add(_groupPanel);
        panel.Children.Add(BuildRemarkEditor(_layoutRemark));
        panel.Children.Add(_layoutStatus);
        panel.Children.Add(Hint("在主机上拖动同一行的电脑图标调整左右位置。编辑其他分组时保持当前控制；切组后从主机开始。备注仅在本机显示，留空保存可清除。")); return panel;
    }
    private UIElement BuildControl()
    {
        var panel = Page(); panel.Children.Add(Heading("当前控制目标")); panel.Children.Add(_target);
        panel.Children.Add(Row(ActionButton("← 切到左邻", async () => await _controller.SwitchAsync(GestureDirection.Left)),
            ActionButton("切到右邻 →", async () => await _controller.SwitchAsync(GestureDirection.Right))));
        panel.Children.Add(Hint("物理鼠标和键盘接在主机，切换后输入跟随当前目标；从机也可接自己的键鼠，不会因此停止共享。返回本机的快捷键始终可用。"));
        panel.Children.Add(Hint("启用飞鼠并配对后自动共享。默认 Ctrl+Alt+←／→ 切换相邻电脑，松开组合键后切换；可在“设置与说明”修改。关闭飞鼠即可停止共享。"));
#if FLYING_MOUSE_GESTURES
        panel.Children.Add(Hint("默认按住鼠标中键绘制手势，松开后切换电脑；可在设置中改为右键、左键或侧键。也可先到“手势练习”试画。"));
#endif
        return panel;
    }
#if FLYING_MOUSE_GESTURES
    private UIElement BuildPractice()
    {
        var panel = Page(); panel.Children.Add(_practiceHeading); panel.Children.Add(_practiceMode);
        panel.Children.Add(_templates);
        var left = new StackPanel(); left.Children.Add(new TextBlock { Text = "← 向左" }); left.Children.Add(_leftPreview);
        var right = new StackPanel(); right.Children.Add(new TextBlock { Text = "向右 →" }); right.Children.Add(_rightPreview);
        panel.Children.Add(Row(left, right));
        panel.Children.Add(Hint("默认手势：从内向外画螺旋，出口在起点左侧／右侧即可；允许顺逆时针和不同圈数。自定义手势保留形状比例，可分别记录最多三个样本。"));
        _canvas.Children.Add(_stroke); panel.Children.Add(_canvas); panel.Children.Add(_practiceStatus);
        _canvas.MouseDown += (_, e) =>
        {
            if (ButtonCode(e.ChangedButton) != _controller.Preferences.GestureButton) return;
            _drawing = true; _points.Clear(); _stroke.Points.Clear(); _canvas.CaptureMouse(); AddPoint(e.GetPosition(_canvas)); e.Handled = true;
        };
        _canvas.MouseMove += (_, e) => { if (_drawing) AddPoint(e.GetPosition(_canvas)); };
        _canvas.MouseUp += (_, e) =>
        {
            if (!_drawing || ButtonCode(e.ChangedButton) != _controller.Preferences.GestureButton) return;
            AddPoint(e.GetPosition(_canvas)); _drawing = false; _canvas.ReleaseMouseCapture(); FinishStroke(); e.Handled = true;
        };
        _canvas.LostMouseCapture += (_, _) => _drawing = false;
        panel.Children.Add(Row(ActionButton("恢复左默认", () => Restore(GestureDirection.Left)), ActionButton("恢复右默认", () => Restore(GestureDirection.Right)),
            ActionButton("恢复两种默认", () => { Restore(GestureDirection.Left); Restore(GestureDirection.Right); })));
        return panel;
    }
#endif
    private UIElement BuildSettings()
    {
        var panel = Page(); panel.Children.Add(_keyboard); panel.Children.Add(_clipboardContent); panel.Children.Add(_clipboardFiles); panel.Children.Add(_confirm);
#if FLYING_MOUSE_GESTURES
        panel.Children.Add(_gestures);
#endif
        panel.Children.Add(_automaticEdge);
        _automaticEdge.Checked += SaveChecks; _automaticEdge.Unchecked += SaveChecks;
        panel.Children.Add(Row(new TextBlock { Text = "边沿切换灵敏度" }, new TextBlock { Text = "灵敏" }, _edgeThreshold, new TextBlock { Text = "稳重" }, _edgeValue));
        _edgeThreshold.ValueChanged += async (_, _) =>
        {
            _edgeValue.Text = ((int)_edgeThreshold.Value).ToString();
            if (_refreshing || !_controller.Preferences.Host) return;
            _controller.Preferences.EdgeSwitchThreshold = (int)_edgeThreshold.Value;
            await SaveSettingsAsync();
        };
        panel.Children.Add(Hint("默认 40，范围 10–300。数值越小，推过边沿越容易切换；按鼠标原始位移累计，实际手感随鼠标 DPI 而变化。主机设置会同步到从机。"));
        panel.Children.Add(Hint("打开后，在当前电脑整片多屏桌面的最左／最右边缘继续向外推鼠标，切到布局中的相邻电脑。主机和多台从机均可连续切换；内部屏幕接缝不触发。按住鼠标键或键盘时不自动切换，边界无邻机时保持当前电脑。所有电脑须使用新版。"));
#if FLYING_MOUSE_GESTURES
        panel.Children.Add(Row(new TextBlock { Text = "绘制手势时按住" }, _gestureButton));
        _gestureButton.SelectionChanged += async (_, _) =>
        {
            if (_refreshing || _gestureButton.SelectedIndex < 0) return;
            _controller.Preferences.GestureButton = GestureButtons[_gestureButton.SelectedIndex];
            await SaveSettingsAsync();
        };
#endif
        _clipboardContent.Checked += SaveChecks; _clipboardContent.Unchecked += SaveChecks;
        _clipboardFiles.Checked += SaveChecks; _clipboardFiles.Unchecked += SaveChecks;
        panel.Children.Add(Hint("连接就绪后，组内电脑自动同步新复制内容。内容最多 64 MiB，单次最多 4096 个文件和目录；文件传完后再粘贴。剪切按复制处理，不删除原文件；不传快捷方式、链接或网络路径。各台电脑请使用相同版本。"));
        panel.Children.Add(Hint("开启边沿自动切换后，可按住左键跨机拖文件。松开后开始复制，Esc 可取消尚未交付的拖放。"));
        panel.Children.Add(BuildCacheSettings());
        _keyboard.Checked += SaveChecks; _keyboard.Unchecked += SaveChecks; _confirm.Checked += SaveChecks; _confirm.Unchecked += SaveChecks;
#if FLYING_MOUSE_GESTURES
        _gestures.Checked += SaveChecks; _gestures.Unchecked += SaveChecks;
#endif
        panel.Children.Add(_indicator); _indicator.Checked += SaveChecks; _indicator.Unchecked += SaveChecks;
        panel.Children.Add(_groupIndicator); _groupIndicator.Checked += SaveChecks; _groupIndicator.Unchecked += SaveChecks;
        panel.Children.Add(Hint("绿色小鼠标内部透明，平时穿透；在图标上按住左键 2 秒可拖动，松开后记住位置，支持扩展显示器。"));
        panel.Children.Add(Hint("分组用四种颜色的方框数字 1–4 提示，放在绿色鼠标左边，按住任一提示 2 秒一起拖动并记住位置。固定 Ctrl+Alt+↑／↓ 切换分组，Ctrl+Alt+1～4 直达分组。"));
        panel.Children.Add(Heading("左右切换快捷键"));
        panel.Children.Add(Row(new TextBlock { Text = "向左" }, _switchLeft, new TextBlock { Text = "向右" }, _switchRight));
        panel.Children.Add(ActionButton("保存切换快捷键", () =>
        {
            FlyingMouseInput.ValidateSwitchShortcuts(_switchLeft.Text, _switchRight.Text, _controller.Preferences.RecoveryShortcut);
            _controller.Preferences.SwitchLeftShortcut = _switchLeft.Text.Trim();
            _controller.Preferences.SwitchRightShortcut = _switchRight.Text.Trim();
            _editingSwitchShortcuts = false;
            return _controller.ApplySettingsAsync();
        }));
        panel.Children.Add(Hint("默认 Ctrl+Alt+Left／Right。支持 Ctrl+Alt，可加 Shift，配合方向键、字母、数字、F1–F12 或导航键；留空禁用对应方向。松开全部组合键后切换，先释放旧电脑上的修饰键。"));
        panel.Children.Add(Heading("本机恢复快捷键")); panel.Children.Add(_recovery);
        panel.Children.Add(ActionButton("保存恢复快捷键", () =>
        {
            FlyingMouseInput.ParseRecovery(_recovery.Text);
            FlyingMouseInput.ValidateSwitchShortcuts(_controller.Preferences.SwitchLeftShortcut, _controller.Preferences.SwitchRightShortcut, _recovery.Text);
            _controller.Preferences.RecoveryShortcut = _recovery.Text.Trim(); _editingRecovery = false;
            return _controller.ApplySettingsAsync();
        }));
        panel.Children.Add(Hint("默认 Ctrl+Alt+Home。须包含 Ctrl+Alt，并使用 Home、End、F8–F12 中的一个键；飞鼠始终额外保留 Ctrl+Alt+Home 作为紧急恢复键。"));
        panel.Children.Add(Hint("诊断日志统一在 TYPouch 的“设置 → 常规”中管理。"));
        panel.Children.Add(Heading("连接与安全边界"));
        panel.Children.Add(Hint("键鼠与剪贴板经已配对身份加密传输，不传画面，不依赖聊天。剪贴板开关须双方允许；关闭飞鼠、断线和撤权会取消传输。已收到的文件暂存保留供粘贴，程序下次启动清理超过 7 天的暂存。配对长期保存，启用飞鼠后自动共享；打开或保存设置不结束当前控制。身份密钥由当前 Windows 用户保护。"));
        panel.Children.Add(Hint("断线、睡眠、锁屏或输入不可用时释放远端输入；条件恢复后自动连接，当前目标回到主机。从机自己的键鼠与远端输入共存，打开设置和截图不结束共享。如果操作任务管理器等管理员窗口时回到主机，在从机的“电脑与配对”中选“恢复管理员窗口输入”。UAC／锁屏仍按系统桌面状态恢复。防火墙阻断请按系统策略处理；程序不自动改防火墙。"));
        return panel;
    }
    private async void SaveChecks(object sender, RoutedEventArgs e)
    {
        if (_refreshing) return;
        _controller.Preferences.Keyboard = _keyboard.IsChecked == true;
        _controller.Preferences.ClipboardContent = _clipboardContent.IsChecked == true;
        _controller.Preferences.ClipboardFiles = _clipboardFiles.IsChecked == true;
        _controller.Preferences.ConfirmEachConnection = _confirm.IsChecked == true;
#if FLYING_MOUSE_GESTURES
        _controller.Preferences.ExperimentalGestures = _gestures.IsChecked == true;
#endif
        _controller.Preferences.ShowControlIndicator = _indicator.IsChecked == true;
        _controller.Preferences.ShowGroupIndicator = _groupIndicator.IsChecked == true;
        if (_controller.Preferences.Host) _controller.Preferences.AutomaticEdgeSwitch = _automaticEdge.IsChecked == true;
        await SaveSettingsAsync();
    }
#if FLYING_MOUSE_GESTURES
    private void AddPoint(Point p)
    {
        if (_points.Count >= 4096) return;
        _points.Add(new(p.X, p.Y, Environment.TickCount64)); _stroke.Points.Add(p);
    }
    private void FinishStroke()
    {
        try
        {
            var pref = _controller.Preferences;
            if (_practiceMode.SelectedIndex is 1 or 2)
            {
                var template = GestureTemplate.Record(_points);
                bool left = _practiceMode.SelectedIndex == 1;
                var samples = (left ? pref.Left : pref.Right).Append(template).TakeLast(3).ToArray();
                var probe = new GestureRecognizer(left ? samples : pref.Left, left ? pref.Right : samples).Recognize(_points);
                if (probe.Direction != (left ? GestureDirection.Left : GestureDirection.Right)) throw new ArgumentException("左右方向容易混淆，请画出更有区别的形状。");
                if (left) pref.Left = samples; else pref.Right = samples;
                _controller.SavePreferences(); _practiceStatus.Text = "已保存本机自定义手势；可继续录制或切到试画。";
            }
            else if (_practiceMode.SelectedIndex == 3)
            {
                var buffer = new MouseGestureBuffer(new(pref.Left, pref.Right)); int forwarded = 0; GestureDirection direction = GestureDirection.None;
                for (int i = 0; i < _points.Count; i++)
                {
                    var d = buffer.Push(new(i == 0 ? StrokeEventKind.Down : i == _points.Count - 1 ? StrokeEventKind.Up : StrokeEventKind.Move, _points[i]));
                    forwarded += d.Forward.Count; if (d.Direction != GestureDirection.None) direction = d.Direction;
                }
                _practiceStatus.Text = $"模拟仲裁：{(direction == GestureDirection.None ? "普通操作" : direction == GestureDirection.Left ? "向左手势" : "向右手势")}；回放 {forwarded} 个事件；轨迹缓冲 {buffer.DelayMilliseconds} ms。仅画布试验，不注入系统。";
            }
            else
            {
                var result = new GestureRecognizer(pref.Left, pref.Right).Recognize(_points);
                _practiceStatus.Text = result.Direction == GestureDirection.None ? "未识别：" + result.Reason :
                    (result.Direction == GestureDirection.Left ? "识别为向左" : "识别为向右") + " · 不实际切换电脑";
            }
            RefreshTemplates();
        }
        catch (ArgumentException e) { _practiceStatus.Text = e.Message; }
    }
    private void Restore(GestureDirection direction)
    {
        if (direction == GestureDirection.Left) _controller.Preferences.Left = []; else _controller.Preferences.Right = [];
        Save(); RefreshTemplates(); _practiceStatus.Text = "已恢复默认；试画可检查与另一方向是否容易混淆。";
    }
    private void RefreshTemplates()
    {
        _templates.Text = $"向左：{(_controller.Preferences.Left.Length == 0 ? "默认螺旋" : $"自定义 {_controller.Preferences.Left.Length} 个样本")}    向右：{(_controller.Preferences.Right.Length == 0 ? "默认螺旋" : $"自定义 {_controller.Preferences.Right.Length} 个样本")}";
        Preview(_leftPreview, _controller.Preferences.Left, -1); Preview(_rightPreview, _controller.Preferences.Right, 1);
    }
    private static void Preview(Canvas canvas, GestureTemplate[] templates, int direction)
    {
        canvas.Children.Clear();
        // Default previews illustrate outward growth without prescribing an exact trace.
        var points = templates.LastOrDefault()?.Points ?? Enumerable.Range(0, 100).Select(i =>
        { double t = i / 99.0, a = (t - 1) * Math.PI * 3; return new GesturePoint(direction * (5 + 45 * t) * Math.Cos(a), (5 + 45 * t) * Math.Sin(a)); }).ToArray();
        double left = points.Min(p => p.X), top = points.Min(p => p.Y), width = Math.Max(1, points.Max(p => p.X) - left), height = Math.Max(1, points.Max(p => p.Y) - top);
        double scale = Math.Min(160 / width, 75 / height);
        var line = new Polyline { Stroke = Brushes.Teal, StrokeThickness = 2 };
        foreach (var p in points) line.Points.Add(new(12 + (p.X - left) * scale, 10 + (p.Y - top) * scale));
        canvas.Children.Add(line);
        var end = new Ellipse { Width = 6, Height = 6, Fill = Brushes.Teal };
        Canvas.SetLeft(end, line.Points[^1].X - 3); Canvas.SetTop(end, line.Points[^1].Y - 3); canvas.Children.Add(end);
    }
#endif
    private async Task MoveLayout(int delta)
    {
        if (!_controller.Preferences.Host || _layout.SelectedItem is not FlyingMouseCard row) return;
        int old = _draft.IndexOf(row.Id), next = Math.Clamp(old + delta, 0, _draft.Count - 1);
        if (old == next) return;
        _draft.RemoveAt(old); _draft.Insert(next, row.Id); RefreshLayout(); _layout.SelectedIndex = next;
        await _controller.PublishLayoutAsync(_draft.ToArray());
    }
    private void RefreshLayout()
    {
        RefreshGroupRows();
    }
    private static DataTemplate ComputerTemplate()
    {
        var card = new FrameworkElementFactory(typeof(Border));
        card.SetValue(Border.CornerRadiusProperty, new CornerRadius(14)); card.SetValue(Border.BorderThicknessProperty, new Thickness(2));
        card.SetBinding(Border.BorderBrushProperty, new Binding("Outline")); card.SetBinding(Border.BackgroundProperty, new Binding("Surface"));
        card.SetBinding(FrameworkElement.ToolTipProperty, new Binding("Description"));
        card.SetValue(Border.PaddingProperty, new Thickness(14));
        card.SetValue(FrameworkElement.WidthProperty, 175.0); card.SetValue(FrameworkElement.MarginProperty, new Thickness(5));
        var panel = new FrameworkElementFactory(typeof(StackPanel)); panel.SetValue(TextElement.ForegroundProperty, Brushes.DarkSlateGray); card.AppendChild(panel);
        var iconFrame = new FrameworkElementFactory(typeof(Border));
        iconFrame.SetValue(Border.CornerRadiusProperty, new CornerRadius(12)); iconFrame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        iconFrame.SetBinding(Border.BorderBrushProperty, new Binding("Outline")); iconFrame.SetValue(Border.BackgroundProperty, Brushes.White);
        iconFrame.SetValue(FrameworkElement.WidthProperty, 66.0); iconFrame.SetValue(FrameworkElement.HeightProperty, 60.0);
        iconFrame.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center); panel.AppendChild(iconFrame);
        var icon = new FrameworkElementFactory(typeof(TextBlock)); icon.SetValue(TextBlock.TextProperty, "\uE7F4");
        icon.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Segoe MDL2 Assets")); icon.SetValue(TextBlock.FontSizeProperty, 34.0);
        icon.SetBinding(TextBlock.ForegroundProperty, new Binding("Accent")); icon.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        icon.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center); iconFrame.AppendChild(icon);
        foreach (string property in new[] { "Label", "Name", "State" })
        {
            var text = new FrameworkElementFactory(typeof(TextBlock)); text.SetBinding(TextBlock.TextProperty, new Binding(property));
            text.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center); text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 8, 0, 0));
            if (property == "Label") text.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            if (property == "Name") text.SetValue(TextBlock.FontSizeProperty, 11.0);
            if (property == "State") { text.SetBinding(TextBlock.ForegroundProperty, new Binding("StatusColor")); text.SetValue(TextBlock.FontSizeProperty, 11.0); }
            panel.AppendChild(text);
        }
        return new DataTemplate { VisualTree = card };
    }
    private void Refresh()
    {
        if (_dragging) return;
        _refreshing = true;
        try
        {
            _status.Text = _controller.Status; _clipboardStatus.Text = _controller.ClipboardStatus; _target.Text = _controller.DeviceTitle(_controller.CurrentTarget);
            _role.SelectedIndex = _controller.Preferences.Host ? 0 : 1; _role.IsEnabled = !_controller.Enabled && !_busy && _controller.Trusted.Count == 0;
            _adapter.ItemsSource = _controller.NetworkAdapters;
            _adapter.SelectedItem = _adapter.Items.Cast<FlyingMouseAdapter>().FirstOrDefault(a => a.Id == _controller.Preferences.AdapterId && a.Address.ToString() == _controller.Preferences.AdapterAddress);
            _adapter.IsEnabled = !_busy; _enable.Content = _controller.Enabled ? "关闭飞鼠" : "启用飞鼠"; _enable.IsEnabled = !_busy;
            string? candidate = (_candidates.SelectedItem as FlyingMouseCandidate)?.Fingerprint;
            _candidates.ItemsSource = _controller.Candidates.Where(c => c.Role == "Member" && !_controller.Trusted.Any(t => t.Fingerprint == c.Fingerprint)).ToArray();
            _candidates.SelectedItem = _candidates.Items.Cast<FlyingMouseCandidate>().FirstOrDefault(c => c.Fingerprint == candidate);
            string? trusted = (_trusted.SelectedItem as FlyingMouseRow)?.Id;
            _trusted.ItemsSource = _controller.Trusted.Select(t => new FlyingMouseRow(t.Fingerprint, $"{_controller.DeviceTitle(t.Fingerprint)} · {t.Name} · {_controller.ConnectionState(t.Fingerprint)}" )).ToArray();
            _trusted.SelectedItem = _trusted.Items.Cast<FlyingMouseRow>().FirstOrDefault(t => t.Id == trusted);
            RefreshRemark(_trustedRemark, (_trusted.SelectedItem as FlyingMouseRow)?.Id);
            RefreshConnectionActions();
            string digest = _controller.Layout?.Digest ?? "";
            if (_draftDigest != digest) { _draft.Clear(); _draft.AddRange(_controller.Layout?.Devices.Select(d => d.Fingerprint) ?? []); _draftDigest = digest; }
            _draft.Clear(); _draft.AddRange(_controller.DeviceGroups[_controller.ActiveGroup]);
            RefreshLayout(); _layoutStatus.Text = _controller.GroupLabel + (_controller.LayoutReady ? $" · 布局已同步 · 本机位置 {_draft.IndexOf(_controller.LocalId) + 1}/{_draft.Count}" : " · 等待本组电脑上线并同步。");
            _keyboard.IsChecked = _controller.Preferences.Keyboard; _confirm.IsChecked = _controller.Preferences.ConfirmEachConnection;
            _clipboardContent.IsChecked = _controller.Preferences.ClipboardContent; _clipboardFiles.IsChecked = _controller.Preferences.ClipboardFiles;
#if FLYING_MOUSE_GESTURES
            _gestures.IsChecked = _controller.Preferences.ExperimentalGestures;
#endif
            _indicator.IsChecked = _controller.Preferences.ShowControlIndicator;
            _groupIndicator.IsChecked = _controller.Preferences.ShowGroupIndicator;
            _automaticEdge.IsChecked = _controller.Preferences.Host ? _controller.Preferences.AutomaticEdgeSwitch : _controller.HostAutomaticEdgeSwitch;
            _automaticEdge.IsEnabled = _controller.Preferences.Host;
            _edgeThreshold.Value = Math.Clamp(_controller.Preferences.Host ? _controller.Preferences.EdgeSwitchThreshold : _controller.HostEdgeSwitchThreshold, 10, 300);
            _edgeThreshold.IsEnabled = _controller.Preferences.Host;
            _edgeValue.Text = ((int)_edgeThreshold.Value).ToString();
#if FLYING_MOUSE_GESTURES
            int gestureIndex = Array.IndexOf(GestureButtons, _controller.Preferences.GestureButton);
            _gestureButton.SelectedIndex = gestureIndex < 0 ? 0 : gestureIndex;
            _practiceHeading.Text = "按住" + _gestureButton.SelectedItem + "画一笔，松开后识别";
#endif
            if (!_editingRecovery) _recovery.Text = _controller.Preferences.RecoveryShortcut;
            if (!_editingSwitchShortcuts)
            {
                _switchLeft.Text = _controller.Preferences.SwitchLeftShortcut;
                _switchRight.Text = _controller.Preferences.SwitchRightShortcut;
            }
#if FLYING_MOUSE_GESTURES
            RefreshTemplates();
#endif
        }
        finally { _refreshing = false; }
    }
    private void Save() { try { _controller.SavePreferences(); } catch (Exception e) when (FlyingMouseController.Expected(e)) { _status.Text = e.Message; } }
    private async Task SaveSettingsAsync()
    {
        try { await _controller.ApplySettingsAsync(); }
        catch (Exception e) when (FlyingMouseController.Expected(e)) { _status.Text = e.Message; }
    }
#if FLYING_MOUSE_GESTURES
    private static int ButtonCode(MouseButton button) => button switch
    { MouseButton.Left => 1, MouseButton.Right => 2, MouseButton.Middle => 3, MouseButton.XButton1 => 4, MouseButton.XButton2 => 5, _ => 0 };
#endif
    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return; _busy = true; Refresh();
        try { await action(); }
        catch (Exception e) when (FlyingMouseController.Expected(e)) { MessageBox.Show(this, e.Message, "飞鼠", MessageBoxButton.OK, MessageBoxImage.Information); }
        finally { _busy = false; Refresh(); }
    }
    private Button ActionButton(string text, Func<Task> action)
    { var b = Button(text); b.Click += async (_, _) => await RunAsync(action); return b; }
    private Button ActionButton(string text, Action action) => ActionButton(text, () => { action(); return Task.CompletedTask; });
    private static Button Button(string text) => new() { Content = text, Padding = new(12, 7, 12, 7), Margin = new(0, 8, 8, 8), MinHeight = 34 };
    private static StackPanel Page() => new() { Margin = new(16) };
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new(0, 14, 0, 10) };
    private static TextBlock Hint(string text) => new() { Text = text, Foreground = Brushes.SlateGray, TextWrapping = TextWrapping.Wrap, LineHeight = 21, Margin = new(0, 10, 0, 12) };
    private static WrapPanel Row(params UIElement[] elements)
    { var row = new WrapPanel { VerticalAlignment = VerticalAlignment.Center }; foreach (var element in elements) { if (element is Control c && c.Margin == default) c.Margin = new(0, 5, 10, 5); row.Children.Add(element); } return row; }
    private static TabItem Tab(string name, UIElement content) => new() { Header = name, Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
}
