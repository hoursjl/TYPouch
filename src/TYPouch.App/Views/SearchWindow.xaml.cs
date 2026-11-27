using System.Threading;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TYPouch.App.Lan;
using TYPouch.Core.Lan;
using TYPouch.App.Commands;
using TYPouch.App.Config;
using TYPouch.App.Search;
using TYPouch.App.Services;
using TYPouch.Commands;
using TYPouch.Core.Routing;
using TYPouch.Core.Searching;
using TYPouch.Translate;
using TYPouch.Web;

namespace TYPouch.App.Views;

public partial class SearchWindow : Window
{
    private enum SearchMode { Local, Web, Lan }
    private LanController? _lan;
    private int _lanDialogDepth;
    private string _searchDraft = string.Empty;
    private string _lanDraft = string.Empty;
    private double _lanWidth, _lanHeight;
    private Point? _lanPosition;
    private HwndSource? _nativeSource;
    private DispatcherOperation? _deferredResize;
    private DispatcherOperation? _deferredQueryFocus;
    private const int SearchFocusSettleMs = 120;
    private readonly IForegroundActivationNative _foreground;
    private PendingActivation? _activationRequest;

    private sealed class PendingActivation(IntPtr previousForeground, uint? inputTimestamp)
    {
        public readonly CancellationTokenSource Lifetime = new(TimeSpan.FromMilliseconds(350));
        public IntPtr PreviousForeground { get; } = previousForeground;
        public uint? InputTimestamp { get; } = inputTimestamp;
        public long? FocusConfirmedAt { get; set; }
        public bool DeactivationDeferred { get; set; }
        public bool RecoveryAttempted { get; set; }

        public bool IsSettling => !Lifetime.IsCancellationRequested
            && (!FocusConfirmedAt.HasValue || Environment.TickCount64 - FocusConfirmedAt.Value < SearchFocusSettleMs);

        public bool MayRecover(uint? currentInput) => IsSettling && !RecoveryAttempted
            && PreviousForeground != IntPtr.Zero && InputTimestamp.HasValue && currentInput == InputTimestamp;
    }
    private AppLog? _diagnosticLog;
    private IntPtr _resizeWParam, _resizeLParam;
    private readonly DispatcherTimer _lanSizeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));

    private SearchMode _mode = SearchMode.Local;
    private BehaviorConfig _behavior = new();
    private static readonly string[] EmptyPhrases =
    [
        "慢慢来，也是在向前。", "先做一小步，再看下一步。", "今天也给好奇心留个位置。", "喝口水，灵感也要歇一歇。",
        "把复杂的事，拆成今天能做的小事。", "愿你忙得有方向，闲得有心情。", "给今天留一点小小的期待。", "认真工作，也别忘了看看窗外。",
        "新的发现，可能就在下一次搜索。", "允许自己停一下，再继续。", "今天的进步，可以很小。", "找到答案，也记得照顾自己。",
        "偶尔放空，是为了装下新想法。", "生活很大，眼前的小事也值得。", "把难题交给耐心，把笑容留给自己。", "不必一次想通，先找到一个线索。"
    ];
    private int _phraseIndex = -1;
    private WindowConfig _window = new();
    private LocalSearchController? _controller;
    private EngineRegistry? _engines;
    private IReadOnlyList<EngineListItem>? _engineItems;
    private SearchEngine? _selectedEngine;
    private CommandRegistry? _commands;
    private AppCommand? _matchedCommand;
    private string _commandArgs = string.Empty;
    private bool _awaitingDangerousConfirm;
    private bool _executeOnUniqueMatch;
    private bool _fileActionActive;
    private SearchHit? _contextHit;
    private readonly DispatcherTimer _autoCommandTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    // Translation view state; the CTS debounces fast typing and cancels stale runs.
    private TranslationService? _translation;
    private string? _translateTrigger;
    private TranslationResult? _lastTranslation;
    private string _translateSource = string.Empty;
    private CancellationTokenSource? _translateCts;

    // Requests settings for empty input or offline model setup.
    public event Action? OpenSettingsRequested;
    public event Action? OpenHelpRequested;
    public event Action? ScreenshotRequested;
    public event Action? FlyingMouseRequested;
    private void OnFlyingMouse(object sender, RoutedEventArgs e) => FlyingMouseRequested?.Invoke();

    // Forward the application's existing bounded log without creating a fallback instance.
    internal AppLog? DiagnosticLog { set { _diagnosticLog = value; LanView.DiagnosticLog = value; } }

    public SearchWindow() : this(ForegroundActivation.SystemNative) { }

    internal SearchWindow(IForegroundActivationNative foreground)
    {
        _foreground = foreground;
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            _nativeSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _nativeSource?.AddHook(DeferReentrantResize);
        };
        Closed += (_, _) =>
        {
            CancelActivationRequest();
            _deferredResize?.Abort();
            _nativeSource?.RemoveHook(DeferReentrantResize);
            _nativeSource = null;
        };
        _autoCommandTimer.Tick += (_, _) =>
        {
            _autoCommandTimer.Stop();
            if (IsVisible && _executeOnUniqueMatch && _matchedCommand is { } command
                && _commands?.IsDangerous(command) == false && _commandArgs.Length == 0
                && CurrentRoute().Route == InputRoute.Command)
                RunCommand();
        };
        _lanSizeSaveTimer.Tick += (_, _) => { _lanSizeSaveTimer.Stop(); SaveLanSize(); };
        QueryBox.TextChanged += OnQueryTextChanged;
        LanView.DialogStateChanged += active => _lanDialogDepth = Math.Max(0, _lanDialogDepth + (active ? 1 : -1));
        Activated += (_, _) =>
        {
            LanView.UpdateReadVisibility();
            if (_activationRequest is { } request) QueueQueryFocus(request);
        };
        PreviewMouseDown += (_, _) => CancelActivationRequest();
        IsVisibleChanged += (_, _) => LanView.UpdateReadVisibility();
        // Cancel in-flight queries as soon as the window leaves the screen.
        IsVisibleChanged += (_, e) =>
        {
            if (true.Equals(e.NewValue)) RefreshPlaceholder(true);
            if (false.Equals(e.NewValue))
            {
                CancelActivationRequest();
                _autoCommandTimer.Stop();
                _controller?.CancelRunning();
                CancelTranslation();
                CancelOnlineRequests();
            }
        };
        SystemParameters.StaticPropertyChanged += OnDisplaySettingsChanged;
        DpiChanged += (_, _) => PositionWindow();
        Closed += (_, _) => { SystemParameters.StaticPropertyChanged -= OnDisplaySettingsChanged; _lanSizeSaveTimer.Stop(); SaveLanSize(); CancelOnlineRequests(); (_webTranslator as IDisposable)?.Dispose(); };
        PositionWindow();
    }

    public void AttachLan(LanController controller)
    {
        _lan = controller;
        LanView.Attach(controller);
        RefreshLanStatus();
    }
    public void ShowLanConversation(string? peerId = null)
    {
        EnterLanConversation(peerId);
        PresentWindow();
    }

    private void EnterLanConversation(string? peerId = null)
    {
        LanView.ShowConversation(peerId);
        SetMode(SearchMode.Lan);
        // A stale client filter must not hide the notification's selected sender.
        if (_lan?.Selected is { } selected && !_lan.DevicesView.Contains(selected)) QueryBox.Text = "";
    }

    public void RefreshLanStatus()
    {
        var unread = _lan?.Unread ?? 0;
        LanUnreadBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        LanUnreadCount.Text = unread > 99 ? "99+" : unread.ToString();
        LanTab.ToolTip = unread > 0 ? $"{unread} 条未读消息" : "文件传输";
        var pending = _lan?.PendingFiles ?? 0;
        LanPendingHint.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        LanPendingHint.Text = $"待接收 {pending}";
        if (_mode == SearchMode.Lan && _lan is not null) StatusText.Text = _lan.Notice;
    }
    private void OnLocalMode(object sender, RoutedEventArgs e) => SetMode(SearchMode.Local);
    private void OnWebMode(object sender, RoutedEventArgs e) => SetMode(SearchMode.Web);
    private void OnLanMode(object sender, RoutedEventArgs e)
    {
        EnterLanConversation();
    }
    public void Attach(LocalSearchController controller)
    {
        _controller = controller;
        ResultList.ItemsSource = controller.Hits;
        controller.SetMatchOptions(MatchCaseCheck.IsChecked == true, MatchFullNameCheck.IsChecked == true);
        controller.StateChanged += OnControllerStateChanged;
        StatusText.Text = controller.StatusText;
        UpdateEmptyHint();
    }

    // Loads the engine table from configuration and selects the default engine.
    public void AttachEngines(WebConfig web)
    {
        _engines = WebEngineMapper.BuildRegistry(web);
        _engineItems = _engines.Engines
            .Where(e => e.Enabled)
            .Select(e => new EngineListItem(e))
            .ToList();
        WebEngineList.ItemsSource = _engineItems;
        _selectedEngine = _engines.DefaultEngine;
        SyncEngineSelection();
        UpdateEngineIndicator();
    }

    // Loads built-in and user commands and indexes their trigger keywords.
    public void AttachCommands(CommandsConfig config)
    {
        _executeOnUniqueMatch = config.ExecuteOnUniqueMatch;
        _commands = CommandConfigMapper.BuildRegistry(config);
    }

    // Wires the offline-first translation facade and its configurable trigger word.
    public void AttachTranslation(TranslationService translation, string triggerWord = InputRouter.DefaultTranslateWord)
    {
        _translation = translation;
        _translateTrigger = string.IsNullOrWhiteSpace(triggerWord)
            ? InputRouter.DefaultTranslateWord
            : triggerWord;
    }

    // Selection hotkey entry: the app captures selected text elsewhere and hands it here.
    public void ShowSelectionTranslation(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        SetMode(SearchMode.Local);
        QueryBox.Text = $"{_translateTrigger ?? InputRouter.DefaultTranslateWord} {text.Trim()}";
        QueryBox.CaretIndex = QueryBox.Text.Length;
        QueryBox.Focus();
    }


    public void ApplyConfig(WindowConfig window, BehaviorConfig behavior)
    {
        _window = window;
        _behavior = behavior;
        RefreshPlaceholder();
        Opacity = window.Opacity;
        PositionWindow();
    }

    // Call after all configuration attachments to reroute the preserved query once.
    public void RefreshConfigurationRoute()
    {
        _controller?.CancelRunning();
        EvaluateCommand(QueryBox.Text);
    }

    // App supplies actual startup or configuration outcomes without view-generated prompts.
    public void SetStatusMessage(string message, bool isError = false)
    {
        if (isError)
        {
            ShowErrorStatus(message);
            return;
        }

        StatusText.Text = message;
        ResetStatusBrush();
    }

    public void Present()
    {
        // Ordinary invocation always starts a fresh local search.
        ResetState();
        PresentWindow(protectSearchFocus: true);
    }

    private async void PresentWindow(bool protectSearchFocus = false)
    {
        CancelActivationRequest();
        var previous = _foreground.ForegroundWindow;
        var request = _activationRequest = new PendingActivation(previous,
            protectSearchFocus ? _foreground.LastInputTimestamp : null);
        var cancellation = request.Lifetime.Token;
        PositionWindow();
        Show();
        Activate();
        FocusManager.SetFocusedElement(this, QueryBox);
        var handle = new WindowInteropHelper(this).Handle;
        if (!ForegroundActivation.OwnsKeyboard(handle, _foreground.ForegroundWindow))
            await ForegroundActivation.RequestAsync(_foreground, handle, previous, cancellation);
        while (ReferenceEquals(_activationRequest, request) && request.IsSettling)
        {
            var current = _foreground.ForegroundWindow;
            if (current != IntPtr.Zero && current != previous && current != handle) break;
            if (IsActive && ForegroundActivation.OwnsKeyboard(handle, current))
            {
                if (!request.FocusConfirmedAt.HasValue || request.DeactivationDeferred) QueueQueryFocus(request);
            }
            else if (request.DeactivationDeferred && current == previous && request.MayRecover(_foreground.LastInputTimestamp))
            {
                // Recover once if the original window reclaimed activation without new input.
                request.RecoveryAttempted = true;
                await ForegroundActivation.RequestAsync(_foreground, handle, previous, cancellation, request.InputTimestamp);
            }
            await Task.Delay(16);
        }
        if (!ReferenceEquals(_activationRequest, request)) return;
        var ownsForeground = IsActive && ForegroundActivation.OwnsKeyboard(handle, _foreground.ForegroundWindow);
        if (IsVisible && (!ownsForeground || !QueryBox.IsKeyboardFocused))
        {
            // Detail 1: foreground unavailable. Detail 2: the query box did not receive focus.
            _diagnosticLog?.TryWrite(AppLogEvent.SearchActivationFailed, AppLogLevel.Warning, detailCode: ownsForeground ? 2 : 1);
        }
        CancelActivationRequest();
        if (request.DeactivationDeferred && !ownsForeground) HideOnFocusLoss();
    }

    private void QueueQueryFocus(PendingActivation request)
    {
        _deferredQueryFocus?.Abort();
        _deferredQueryFocus = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ReferenceEquals(_activationRequest, request)) return;
            if (!request.IsSettling) return;
            if (IsVisible && IsActive && ForegroundActivation.OwnsKeyboard(new WindowInteropHelper(this).Handle, _foreground.ForegroundWindow))
            {
                // Loaded/layout work must finish before the explicit invocation's final focus.
                FocusManager.SetFocusedElement(this, QueryBox);
                Keyboard.Focus(QueryBox);
                if (!QueryBox.IsKeyboardFocused) return;
                request.FocusConfirmedAt ??= Environment.TickCount64;
                request.DeactivationDeferred = false;
                if (!request.InputTimestamp.HasValue) CancelActivationRequest();
            }
        });
    }

    private void CancelActivationRequest()
    {
        _deferredQueryFocus?.Abort();
        _deferredQueryFocus = null;
        _activationRequest?.Lifetime.Cancel();
        _activationRequest?.Lifetime.Dispose();
        _activationRequest = null;
    }

    private void ResetState()
    {
        // Leave LAN before clearing input so its client filter remains available.
        SetMode(SearchMode.Local);
        QueryBox.Text = string.Empty;
        _selectedEngine = _engines?.DefaultEngine;
        SyncEngineSelection();
        ClearCommandMatch();
        ClearTranslation();
        _controller?.Reset();
        ResultList.SelectedIndex = -1;
        UpdateEmptyHint();
    }

    private void PositionWindow()
    {
        var compact = _mode != SearchMode.Lan && string.IsNullOrWhiteSpace(QueryBox.Text);
        ResultsHost.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        var bounds = SearchWindowLayout.Calculate(SystemParameters.WorkArea, _window, compact, _mode == SearchMode.Lan);
        bool lan = _mode == SearchMode.Lan;
        // Communication behaves like a normal window, independently of search pinning.
        Topmost = !lan && _window.AlwaysOnTop;
        ResizeMode = lan ? ResizeMode.CanResize : ResizeMode.NoResize;
        LanResizeEdges.Visibility = lan ? Visibility.Visible : Visibility.Collapsed;
        LanMoveHandle.Visibility = lan ? Visibility.Visible : Visibility.Collapsed;
        if (lan)
        {
            var width = _lanWidth > 0 ? _lanWidth : _lan?.Preferences.WindowWidth ?? 0;
            var height = _lanHeight > 0 ? _lanHeight : _lan?.Preferences.WindowHeight ?? 0;
            var area = SystemParameters.WorkArea;
            bounds.Width = Math.Min(area.Width - 32, width > 0 ? width : bounds.Width);
            bounds.Height = Math.Min(area.Height - 32, height > 0 ? height : bounds.Height);
            bounds.X = area.Left + (area.Width - bounds.Width) / 2;
            bounds.Y = Math.Min(bounds.Y, area.Bottom - bounds.Height - 16);
            if (_lanPosition is { } position)
            {
                bounds.X = Math.Clamp(position.X, area.Left + 16, area.Right - bounds.Width - 16);
                bounds.Y = Math.Clamp(position.Y, area.Top + 16, area.Bottom - bounds.Height - 16);
            }
        }
        Width = bounds.Width; Height = bounds.Height;
        Left = bounds.Left; Top = bounds.Top;
    }

    // Native size notifications can reenter WPF while a virtualized row is being created.
    private IntPtr DeferReentrantResize(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0005) return IntPtr.Zero; // WM_SIZE
        bool generating = ResultList.ItemContainerGenerator.Status == GeneratorStatus.GeneratingContainers
            || WebEngineList.ItemContainerGenerator.Status == GeneratorStatus.GeneratingContainers
            || LanView.IsGeneratingContainers;
        if (!generating)
        {
            _deferredResize?.Abort();
            _deferredResize = null;
            return IntPtr.Zero;
        }
        handled = true;
        _resizeWParam = wParam; _resizeLParam = lParam;
        _deferredResize ??= Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _deferredResize = null;
            if (_nativeSource is not null) SendMessage(hwnd, 0x0005, _resizeWParam, _resizeLParam);
        });
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    private void OnLanResizeDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeLanWindow(e.HorizontalChange, e.VerticalChange, (sender as Thumb)?.Tag as string ?? "Right Bottom");
        e.Handled = true;
    }

    private void OnLanMoveDelta(object sender, DragDeltaEventArgs e)
    {
        if (_mode != SearchMode.Lan) return;
        var area = SystemParameters.WorkArea;
        Left = Math.Clamp(Left + e.HorizontalChange, area.Left + 16, area.Right - Width - 16);
        Top = Math.Clamp(Top + e.VerticalChange, area.Top + 16, area.Bottom - Height - 16);
        _lanPosition = new Point(Left, Top);
        e.Handled = true;
    }

    // Transparent windows use explicit edge grips so every side remains draggable.
    private void ResizeLanWindow(double dx, double dy, string edges)
    {
        if (_mode != SearchMode.Lan) return;
        var area = SystemParameters.WorkArea;
        var right = Left + Width; var bottom = Top + Height;
        var width = Width + (edges.Contains("Left") ? -dx : edges.Contains("Right") ? dx : 0);
        var height = Height + (edges.Contains("Top") ? -dy : edges.Contains("Bottom") ? dy : 0);
        Width = Math.Clamp(width, Math.Min(820, area.Width - 32), area.Width - 32);
        Height = Math.Clamp(height, Math.Min(540, area.Height - 32), area.Height - 32);
        Left = Math.Clamp(edges.Contains("Left") ? right - Width : Left, area.Left + 16, area.Right - Width - 16);
        Top = Math.Clamp(edges.Contains("Top") ? bottom - Height : Top, area.Top + 16, area.Bottom - Height - 16);
        _lanWidth = Width; _lanHeight = Height;
        _lanPosition = new Point(Left, Top);
        _lanSizeSaveTimer.Stop(); _lanSizeSaveTimer.Start();
    }
    private void SaveLanSize()
    {
        if (_lanWidth <= 0 || _lanHeight <= 0) return;
        try { _lan?.RememberWindowSize(_lanWidth, _lanHeight); }
        catch (Exception ex) when (LanController.Expected(ex)) { SetStatusMessage("通信窗口尺寸保存失败：" + ex.Message, true); }
    }

    private void OnDisplaySettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess()) PositionWindow();
        else Dispatcher.BeginInvoke(PositionWindow);
    }

    private void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_mode != SearchMode.Lan) PositionWindow();
        PlaceholderText.Visibility = string.IsNullOrEmpty(QueryBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _awaitingDangerousConfirm = false;
        EvaluateCommand(QueryBox.Text);
    }

    private void OnControllerStateChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (_mode == SearchMode.Lan || _controller is null || CurrentRoute().Route != InputRoute.Local)
            {
                return;
            }
            StatusText.Text = _controller.StatusText;
            ResetStatusBrush();
            if (!_controller.HasResults) ResultList.SelectedIndex = -1;
            else if (ResultList.SelectedIndex < 0) ResultList.SelectedIndex = 0;
            UpdateEmptyHint();
        });
    }

    private RouteResult CurrentRoute() => InputRouter.Route(
        QueryBox.Text, _mode == SearchMode.Web,
        _commands?.Keywords ?? Array.Empty<string>(),
        _translateTrigger ?? InputRouter.DefaultTranslateWord);

    // Use the same precedence for rendering, keyboard actions and local queries.
    private void EvaluateCommand(string text)
    {
        _autoCommandTimer.Stop();
        RetryLocalSearch.Visibility = Visibility.Collapsed;
        if (_mode == SearchMode.Lan)
        {
            _controller?.CancelRunning(); ClearCommandMatch(); ClearTranslation();
            LocalMatchOptions.Visibility = Visibility.Collapsed; ResultList.Visibility = Visibility.Collapsed;
            WebEngineList.Visibility = Visibility.Collapsed; EngineIndicator.Visibility = Visibility.Collapsed; EmptyHint.Visibility = Visibility.Collapsed;
            LanView.Visibility = Visibility.Visible; LanView.SetFilter(text); RefreshLanStatus(); return;
        }
        LanView.Visibility = Visibility.Collapsed;
        var decision = CurrentRoute();
        LocalMatchOptions.Visibility = decision.Route == InputRoute.Local ? Visibility.Visible : Visibility.Collapsed;
        if (decision.Route != InputRoute.Local)
            _controller?.CancelRunning();
        ClearCommandMatch();
        WebEngineList.Visibility = Visibility.Collapsed;
        EngineIndicator.Visibility = Visibility.Collapsed;

        if (decision.Route == InputRoute.Translate)
        {
            ShowTranslation(decision.Remainder);
            return;
        }

        ClearTranslation();

        if (decision.Route == InputRoute.Command
            && _commands is not null
            && _commands.Match(decision.Keyword) is { } command)
        {
            _matchedCommand = command;
            _commandArgs = decision.Remainder;
            ShowCommandCard(command);
            // Explicit opt-in only; leave a short window for the user to finish typing.
            if (_executeOnUniqueMatch && _commandArgs.Length == 0 && !_commands.IsDangerous(command))
                _autoCommandTimer.Start();
            return;
        }

        bool web = decision.Route == InputRoute.Web;
        WebEngineList.Visibility = web ? Visibility.Visible : Visibility.Collapsed;
        EngineIndicator.Visibility = web ? Visibility.Visible : Visibility.Collapsed;
        ResultList.Visibility = web ? Visibility.Collapsed : Visibility.Visible;
        if (!web)
            _controller?.OnQueryTextChanged(text);
        UpdateEmptyHint();
    }

    private void ShowCommandCard(AppCommand command)
    {
        bool dangerous = _commands!.IsDangerous(command);
        CommandNameText.Text = command.DisplayName;
        CommandKeywordText.Text = command.Keyword;
        var plan = CommandResolver.Resolve(command, _commandArgs);
        CommandTargetText.Text = plan.Kind == CommandKind.Special
            ? plan.Action switch
            {
                SpecialAction.Lock => "锁定当前 Windows 会话",
                SpecialAction.Sleep => "让电脑进入睡眠",
                SpecialAction.Mute => "切换系统静音状态",
                _ => "系统动作不可用"
            }
            : (plan.FileName + " " + plan.Arguments).Trim();
        CommandHintText.Text = dangerous
            ? "危险指令：按 Enter 开始确认，按其他键取消"
            : "Enter 执行指令 · Esc 取消";
        CommandCard.Visibility = Visibility.Visible;
        ResultList.Visibility = Visibility.Collapsed;
        EmptyHint.Visibility = Visibility.Collapsed;
    }

    private void ClearCommandMatch()
    {
        _matchedCommand = null;
        _commandArgs = string.Empty;
        _awaitingDangerousConfirm = false;
        CommandCard.Visibility = Visibility.Collapsed;
        if (_mode == SearchMode.Local)
        {
            ResultList.Visibility = Visibility.Visible;
        }
    }

    // Debounced translation entry; only the latest keystroke survives cancellation.
    private async void ShowTranslation(string source)
    {
        ResetOnlineTranslations();
        var cts = BeginTranslation();
        _translateSource = source;
        var token = cts.Token;

        PresentTranslationPanel();
        TranslateSourceText.Text = source;
        SetPronunciation(null);
        TranslateResultText.Text = "翻译中…";
        TranslateDirectionText.Text = string.Empty;
        TranslateMetaText.Text = string.Empty;
        ModelSetupButton.Visibility = Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(source))
        {
            TranslateResultText.Text = "请输入需要翻译的内容";
            TranslateMetaText.Text = "本地翻译 · 输入后自动翻译";
            FinishTranslation(cts);
            return;
        }

        try
        {
            await Task.Delay(100, token);
            var result = _translation is null
                ? new TranslationResult { Ok = false, Channel = TranslationChannel.None }
                : await _translation.TranslateAsync(source, null, token);
            if (!IsTranslationQueryCurrent(cts))
            {
                return;
            }

            ApplyTranslationResult(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by a newer keystroke or by a window reset.
        }
        catch (Exception)
        {
            if (IsTranslationQueryCurrent(cts))
                ApplyTranslationResult(new TranslationResult { Ok = false, Channel = TranslationChannel.None });
        }
        finally
        {
            FinishTranslation(cts);
        }
    }

    // A canceled provider may still return; request identity also protects reverse runs.
    private bool IsTranslationQueryCurrent(CancellationTokenSource cts) =>
        ReferenceEquals(_translateCts, cts) && !cts.IsCancellationRequested
        && CurrentRoute().Route == InputRoute.Translate;

    private CancellationTokenSource BeginTranslation()
    {
        CancelTranslation();
        _lastTranslation = null;
        CopyTranslateButton.IsEnabled = false;
        ReverseTranslateButton.IsEnabled = false;
        return _translateCts = new CancellationTokenSource();
    }

    private void CancelTranslation()
    {
        var cts = _translateCts;
        _translateCts = null;
        cts?.Cancel();
        // Each asynchronous owner disposes its source in finally.
    }

    private void FinishTranslation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_translateCts, cts))
            _translateCts = null;
        cts.Dispose();
    }

    private void ApplyTranslationResult(TranslationResult result)
    {
        _lastTranslation = result;
        bool ok = result.Ok && !string.IsNullOrWhiteSpace(result.Text);
        TranslateDirectionText.Text = $"{LanguageName(result.DetectedSource)} → {LanguageName(result.Target)}";
        // Preserve the service's localized model diagnostics; use a fallback if absent.
        TranslateResultText.Text = ok ? result.Text
            : string.IsNullOrWhiteSpace(result.Error) ? "离线翻译失败，请检查模型设置" : result.Error;
        TranslateMetaText.Text = ok
            ? $"离线模型 · {result.ElapsedMs} ms"
            : "离线翻译不可用";
        string? english = result.DetectedSource == TYPouch.Translate.Language.English ? TranslateSourceText.Text
            : ok && result.Target == TYPouch.Translate.Language.English ? result.Text : null;
        SetPronunciation(EnglishPronunciation.Find(english));
        CopyTranslateButton.IsEnabled = ok;
        ReverseTranslateButton.IsEnabled = ok;
        ModelSetupButton.Visibility = !ok
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetPronunciation(string? pronunciation)
    {
        TranslatePronunciationText.Text = pronunciation ?? string.Empty;
        TranslatePronunciationRow.Visibility = pronunciation is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PresentTranslationPanel()
    {
        TranslatePanel.Visibility = Visibility.Visible;
        ResultList.Visibility = Visibility.Collapsed;
        WebEngineList.Visibility = Visibility.Collapsed;
        CommandCard.Visibility = Visibility.Collapsed;
        EmptyHint.Visibility = Visibility.Collapsed;
    }

    private void ClearTranslation()
    {
        ResetOnlineTranslations();
        CancelTranslation();
        _lastTranslation = null;
        _translateSource = string.Empty;
        TranslatePanel.Visibility = Visibility.Collapsed;
        ModelSetupButton.Visibility = Visibility.Collapsed;
        CopyTranslateButton.IsEnabled = false;
        ReverseTranslateButton.IsEnabled = false;
        TranslateSourceText.Text = string.Empty;
        SetPronunciation(null);
        TranslateResultText.Text = string.Empty;
        TranslateDirectionText.Text = string.Empty;
        TranslateMetaText.Text = string.Empty;
        if (_mode == SearchMode.Local)
        {
            ResultList.Visibility = Visibility.Visible;
        }
    }

    private static string LanguageName(TYPouch.Translate.Language language) => language switch
    {
        TYPouch.Translate.Language.English => "英语",
        TYPouch.Translate.Language.Chinese => "简体中文",
        _ => "自动检测"
    };

    private void OnCopyTranslation(object sender, RoutedEventArgs e)
    {
        if (_lastTranslation is { Ok: true } result && !string.IsNullOrWhiteSpace(result.Text))
        {
            try
            {
                Clipboard.SetText(result.Text);
                StatusText.Text = "译文已复制到剪贴板";
                ResetStatusBrush();
            }
            catch (ExternalException)
            {
                ShowErrorStatus("剪贴板暂时不可用，请稍后重试");
            }
        }
    }

    private async void OnReverseTranslation(object sender, RoutedEventArgs e)
    {
        if (_translation is null
            || _lastTranslation is not { Ok: true } previous
            || string.IsNullOrWhiteSpace(previous.Text))
        {
            return;
        }

        var source = _translateSource;
        ResetOnlineTranslations();
        BingTranslateButton.IsEnabled = BaiduTranslateButton.IsEnabled = GoogleTranslateButton.IsEnabled = false;
        var cts = BeginTranslation();
        ModelSetupButton.Visibility = Visibility.Collapsed;
        TranslateResultText.Text = "翻译中…";
        SetPronunciation(null);
        try
        {
            var reversed = await _translation.ReverseAsync(previous, source, cts.Token);
            if (!IsTranslationQueryCurrent(cts))
                return;
            _translateSource = previous.Text;
            ResetOnlineTranslations();
            TranslateSourceText.Text = previous.Text;
            ApplyTranslationResult(reversed);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsTranslationQueryCurrent(cts))
                ApplyTranslationResult(new TranslationResult { Ok = false, Channel = TranslationChannel.None });
        }
        finally
        {
            if (IsTranslationQueryCurrent(cts)) BingTranslateButton.IsEnabled = BaiduTranslateButton.IsEnabled = GoogleTranslateButton.IsEnabled = true;
            FinishTranslation(cts);
        }
    }

    private void OnOpenModelSettings(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke();
    private void OnOpenHelp(object sender, RoutedEventArgs e) => OpenHelpRequested?.Invoke();
    private void OnScreenshot(object sender, RoutedEventArgs e)
    {
        Hide();
        Dispatcher.BeginInvoke(() => ScreenshotRequested?.Invoke());
    }

    private void UpdateEmptyHint()
    {
        if (_mode == SearchMode.Web
            || CommandCard.Visibility == Visibility.Visible
            || TranslatePanel.Visibility == Visibility.Visible)
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            return;
        }

        bool canRetry = _controller?.CanRetry == true;
        RetryLocalSearch.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        bool noHits = _controller is null || !_controller.HasResults;
        EmptyHint.Visibility = noHits ? Visibility.Visible : Visibility.Collapsed;
        if (noHits)
        {
            EmptyHint.Text = string.IsNullOrWhiteSpace(QueryBox.Text)
                ? "输入关键字开始本地搜索"
                : canRetry ? "本地查询暂未完成"
                : _controller?.IsSearching == true ? "正在搜索…" : "无匹配结果";
        }
    }

    private async void OnRetryLocalSearch(object sender, RoutedEventArgs e)
    {
        if (_controller is { CanRetry: true } controller && _mode == SearchMode.Local && CurrentRoute().Route == InputRoute.Local)
            await controller.LoadMoreAsync();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.LeftCtrl or Key.RightCtrl)) CancelActivationRequest();
        // One held key must never count as both steps of a dangerous confirmation.
        if (e.Key == Key.Enter && e.IsRepeat)
        {
            e.Handled = true;
            return;
        }
        if (_mode == SearchMode.Lan)
        {
            if (e.Key == Key.Escape && _behavior.HideOnEscape) { Hide(); e.Handled = true; }
            else if (e.Key == Key.F1) { OpenHelpRequested?.Invoke(); e.Handled = true; }
            return;
        }
        // Keep selection, caret movement and copy commands inside the read-only translation fields.
        if (TranslatePronunciationText.IsKeyboardFocusWithin || TranslateResultText.IsKeyboardFocusWithin || BingTranslationText.IsKeyboardFocusWithin || BaiduTranslationText.IsKeyboardFocusWithin || GoogleTranslationText.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Escape && _behavior.HideOnEscape) { Hide(); e.Handled = true; }
            if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
            { if (!e.IsRepeat) SetMode(_mode == SearchMode.Local ? SearchMode.Web : SearchMode.Local); e.Handled = true; }
            return;
        }
        // Tab toggles the two search modes only while input originates in the search box.
        if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None
            && (QueryBox.IsKeyboardFocusWithin || ReferenceEquals(e.OriginalSource, QueryBox)))
        {
            if (!e.IsRepeat) SetMode(_mode == SearchMode.Local ? SearchMode.Web : SearchMode.Local);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter)
            ResetDangerousConfirmation();

        // Ctrl+1..9 jumps straight to the Nth engine, optionally searching at once.
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && e.Key is >= Key.D1 and <= Key.D9)
        {
            HandleEngineShortcut(e.Key - Key.D0);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.F1:
                OpenHelpRequested?.Invoke();
                e.Handled = true;
                break;
            case Key.Escape when _behavior.HideOnEscape:
                Hide();
                e.Handled = true;
                break;

            case Key.Down:
                MoveSelection(1);
                e.Handled = true;
                break;

            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;

            case Key.Enter:
                if (string.IsNullOrWhiteSpace(QueryBox.Text))
                {
                    OpenSettingsRequested?.Invoke();
                }
                else if (CurrentRoute().Route == InputRoute.Translate)
                {
                    // Translation never falls through to a hidden file or web action.
                }
                else if (CurrentRoute().Route == InputRoute.Command)
                {
                    RunCommand();
                }
                else if (CurrentRoute().Route == InputRoute.Web)
                {
                    RunWebSearch();
                }
                else
                {
                    OpenSelectedResult();
                }
                e.Handled = true;
                break;
        }
    }

    private void ResetDangerousConfirmation()
    {
        if (!_awaitingDangerousConfirm)
            return;
        _awaitingDangerousConfirm = false;
        if (_matchedCommand is { } command)
            ShowCommandCard(command);
    }

    // Dangerous commands require consecutive Enter keys.
    private void RunCommand()
    {
        _autoCommandTimer.Stop();
        if (_matchedCommand is null || _commands is null)
        {
            return;
        }

        if (_commands.IsDangerous(_matchedCommand) && !_awaitingDangerousConfirm)
        {
            _awaitingDangerousConfirm = true;
            CommandHintText.Text = $"请再次按 Enter 确认执行「{_matchedCommand.DisplayName}」";
            return;
        }

        ResetDangerousConfirmation();
        var plan = CommandResolver.Resolve(_matchedCommand, _commandArgs);
        var (ok, error) = ShellCommandLauncher.Launch(plan);
        _diagnosticLog?.QueueWrite(ok ? AppLogEvent.CommandLaunched : AppLogEvent.CommandLaunchFailed,
            ok ? AppLogLevel.Debug : AppLogLevel.Warning);
        if (!ok)
        {
            ShowErrorStatus($"指令执行失败：{error}");
            return;
        }
        Hide();
    }

    private void OnCommandCardClick(object sender, MouseButtonEventArgs e)
    {
        if (_matchedCommand is { } command && _commands?.IsDangerous(command) == true)
        {
            ResetDangerousConfirmation();
            CommandHintText.Text = "危险指令：请按 Enter 开始确认";
            QueryBox.Focus();
            return;
        }
        RunCommand();
    }

    private void HandleEngineShortcut(int oneBasedIndex)
    {
        if (_engines?.ByShortcut(oneBasedIndex) is not { } engine)
        {
            ShowErrorStatus($"没有第 {oneBasedIndex} 个可用引擎");
            return;
        }

        SetMode(SearchMode.Web);
        SelectEngine(engine);
        if (CurrentRoute().Route == InputRoute.Web && !string.IsNullOrWhiteSpace(QueryBox.Text))
        {
            RunWebSearch();
        }
    }

    private void MoveSelection(int delta)
    {
        var route = CurrentRoute().Route;
        if (route is InputRoute.Translate or InputRoute.Command)
            return;
        if (route == InputRoute.Web)
        {
            MoveEngineSelection(delta);
            return;
        }

        int count = ResultList.Items.Count;
        if (count == 0)
        {
            return;
        }
        int next = Math.Clamp(ResultList.SelectedIndex + delta, 0, count - 1);
        ResultList.SelectedIndex = next;
        ResultList.ScrollIntoView(ResultList.Items[next]);
    }

    private void MoveEngineSelection(int delta)
    {
        if (_engineItems is not { Count: > 0 })
        {
            return;
        }
        int current = WebEngineList.SelectedIndex;
        int next = Math.Clamp(current + delta, 0, _engineItems.Count - 1);
        WebEngineList.SelectedIndex = next;
        _selectedEngine = _engineItems[next].Engine;
        UpdateEngineIndicator();
    }

    private void SelectEngine(SearchEngine engine)
    {
        _selectedEngine = engine;
        SyncEngineSelection();
        UpdateEngineIndicator();
    }

    private void SyncEngineSelection()
    {
        if (_engineItems is null || _selectedEngine is null)
        {
            return;
        }
        int index = _engineItems.TakeWhile(item => item.Engine.Id != _selectedEngine.Id).Count();
        WebEngineList.SelectedIndex = index < _engineItems.Count ? index : 0;
    }

    private void UpdateEngineIndicator()
    {
        EngineIndicatorText.Text = _selectedEngine?.Name ?? string.Empty;
        EngineIndicatorIcon.Source = _selectedEngine is null ? null : SearchEngineIconProvider.Get(_selectedEngine);
    }

    private void RunWebSearch()
    {
        if (_selectedEngine is null)
        {
            ShowErrorStatus("未选择搜索引擎");
            return;
        }

        string query = QueryBox.Text.Trim();
        if (query.Length == 0)
        {
            ShowErrorStatus("搜索词为空");
            return;
        }

        try
        {
            string url = UrlTemplate.Build(_selectedEngine.UrlTemplate, query);
            var (ok, error) = SystemBrowserLauncher.OpenUrl(url);
            _diagnosticLog?.QueueWrite(ok ? AppLogEvent.WebSearchLaunched : AppLogEvent.WebSearchFailed,
                ok ? AppLogLevel.Debug : AppLogLevel.Warning);
            if (!ok)
            {
                ShowErrorStatus($"浏览器启动失败：{error}");
                return;
            }
            Hide();
        }
        catch (ArgumentException ex)
        {
            _diagnosticLog?.QueueWrite(AppLogEvent.WebSearchFailed, AppLogLevel.Warning, ex.HResult);
            ShowErrorStatus(ex.Message);
        }
    }

    private void OpenSelectedResult()
    {
        if (CurrentRoute().Route != InputRoute.Local || ResultList.SelectedItem is not SearchHit hit) return;
        if (OpenService.Open(hit.FullPath)) Hide();
        else ShowErrorStatus("无法打开此项目，请检查路径、权限和默认关联程序。");
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || ResultAt(e.OriginalSource) is not { } hit) return;
        ResultList.SelectedItem = hit;
        OpenSelectedResult();
        e.Handled = true;
    }

    private SearchHit? ResultAt(object source) => source is DependencyObject element
        && ItemsControl.ContainerFromElement(ResultList, element) is ListBoxItem { Content: SearchHit hit } ? hit : null;

    private void OnMatchOptionsChanged(object sender, RoutedEventArgs e) =>
        _controller?.SetMatchOptions(MatchCaseCheck.IsChecked == true, MatchFullNameCheck.IsChecked == true);

    private async void OnResultScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange <= 0 || _controller is not { HasMore: true, IsLoading: false }
            || CurrentRoute().Route != InputRoute.Local || e.ExtentHeight <= e.ViewportHeight
            || e.VerticalOffset + e.ViewportHeight * 2 < e.ExtentHeight) return;
        try { await _controller.LoadMoreAsync(); }
        catch (Exception) { ShowErrorStatus("后续结果加载失败，请稍后重试。"); }
    }

    // Only a deliberate mouse click copies a path; keyboard selection stays side-effect free.
    private void OnResultSingleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1 || ResultAt(e.OriginalSource) is not { } hit) return;
        ShowFileActionResult(FileActionService.CopyPath(hit.FullPath), "完整路径已复制");
    }

    private void OnResultRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _contextHit = ResultAt(e.OriginalSource);
        if (_contextHit is not null) ResultList.SelectedItem = _contextHit;
    }

    private void OnResultContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_contextHit is null || CurrentRoute().Route != InputRoute.Local) e.Handled = true;
    }

    private void OnFileMenuAction(object sender, RoutedEventArgs e)
    {
        if (_contextHit is not { } hit || sender is not MenuItem { Tag: string action }) return;
        _fileActionActive = true;
        try
        {
            switch (action)
            {
                case "open":
                    OpenSelectedResult();
                    break;
                case "reveal":
                    ShowFileActionResult(FileActionService.OpenContainingFolder(hit.FullPath), "已打开所在文件夹");
                    break;
                case "path":
                    ShowFileActionResult(FileActionService.CopyPath(hit.FullPath), "完整路径已复制");
                    break;
                case "copy":
                    ShowFileActionResult(FileActionService.CopyFile(hit.FullPath), "项目已复制，可在资源管理器中粘贴");
                    break;
                case "move":
                    var dialog = new OpenFolderDialog { Title = "选择移动目标文件夹", Multiselect = false };
                    if (dialog.ShowDialog(this) == true)
                    {
                        var result = FileActionService.Move(hit.FullPath, dialog.FolderName);
                        ShowFileActionResult(result, "项目已移动");
                        if (result.Success) _controller?.OnQueryTextChanged(QueryBox.Text);
                    }
                    break;
                case "delete":
                    if (MessageBox.Show(this, $"将「{hit.Name}」移到回收站？", "删除项目",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    {
                        var result = FileActionService.DeleteToRecycleBin(hit.FullPath);
                        ShowFileActionResult(result, "项目已移到回收站");
                        if (result.Success) _controller?.OnQueryTextChanged(QueryBox.Text);
                    }
                    break;
            }
        }
        finally { _fileActionActive = false; }
    }

    private void ShowFileActionResult(FileActionResult result, string message)
    {
        if (!result.Success) { ShowErrorStatus(result.Error ?? "文件操作未完成。"); return; }
        StatusText.Text = message;
        ResetStatusBrush();
    }

    private void OnEngineDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CurrentRoute().Route == InputRoute.Web && WebEngineList.SelectedItem is EngineListItem item)
        {
            _selectedEngine = item.Engine;
            UpdateEngineIndicator();
            if (!string.IsNullOrWhiteSpace(QueryBox.Text))
            {
                RunWebSearch();
            }
        }
    }

    private void SetMode(SearchMode mode)
    {
        bool enteringLan = mode == SearchMode.Lan && _mode != SearchMode.Lan;
        bool leavingLan = mode != SearchMode.Lan && _mode == SearchMode.Lan;
        if (enteringLan) _searchDraft = QueryBox.Text;
        if (leavingLan) _lanDraft = QueryBox.Text;
        _mode = mode;
        if (enteringLan) QueryBox.Text = _lanDraft;
        if (leavingLan) QueryBox.Text = _searchDraft;
        PositionWindow();
        RefreshPlaceholder();
        UpdateModeTabs();
        ResetStatusBrush();
        EvaluateCommand(QueryBox.Text);
        QueryBox.Focus();
    }

    private void UpdateModeTabs()
    {
        LanTab.Foreground = ResolveBrush(_mode == SearchMode.Lan ? "ModeTabActiveTextBrush" : "ModeTabInactiveTextBrush");
        LanTab.FontWeight = _mode == SearchMode.Lan ? FontWeights.SemiBold : FontWeights.Normal;
        bool localActive = _mode == SearchMode.Local;
        LocalTab.Foreground = ResolveBrush(
            localActive ? "ModeTabActiveTextBrush" : "ModeTabInactiveTextBrush");
        WebTab.Foreground = ResolveBrush(
            _mode == SearchMode.Web ? "ModeTabActiveTextBrush" : "ModeTabInactiveTextBrush");
        LocalTab.FontWeight = localActive ? FontWeights.SemiBold : FontWeights.Normal;
        WebTab.FontWeight = _mode == SearchMode.Web ? FontWeights.SemiBold : FontWeights.Normal;
    }
    private void RefreshPlaceholder(bool newPhrase = false)
    {
        if (_phraseIndex < 0) _phraseIndex = Random.Shared.Next(EmptyPhrases.Length);
        else if (newPhrase) _phraseIndex = (_phraseIndex + 1 + Random.Shared.Next(EmptyPhrases.Length - 1)) % EmptyPhrases.Length;
        // Placeholder text never enters the query or starts a search.
        PlaceholderText.Text = _mode == SearchMode.Lan ? "搜索客户端名称或 IP" : _mode == SearchMode.Web ? "输入网络搜索内容" :
            _behavior.RandomPhrases ? EmptyPhrases[_phraseIndex] : "搜索本机文件或文件夹";
    }

    private void ShowErrorStatus(string message)
    {
        StatusText.Text = message;
        StatusText.Foreground = ErrorBrush;
    }

    private void ResetStatusBrush()
    {
        StatusText.Foreground = ResolveBrush("StatusBarTextBrush");
    }

    // Fallback brushes keep the window alive if a skin omits a token.
    private Brush ResolveBrush(string key) =>
        TryFindResource(key) as Brush ?? Brushes.Gray;

    private void OnDeactivated(object sender, EventArgs e)
    {
        LanView.UpdateReadVisibility();
        if (_activationRequest is { IsSettling: true } request)
        {
            var current = _foreground.ForegroundWindow;
            var handle = _nativeSource?.Handle ?? IntPtr.Zero;
            // A Win32 deactivation can precede the new foreground handle becoming visible.
            if (current == IntPtr.Zero || ((current == request.PreviousForeground || current == handle)
                && request.MayRecover(_foreground.LastInputTimestamp)))
            {
                request.DeactivationDeferred = true;
                return;
            }
        }
        CancelActivationRequest();
        HideOnFocusLoss();
    }

    private void HideOnFocusLoss()
    {
        // LAN stays visible while the user switches to Explorer to prepare a drop.
        if (_mode != SearchMode.Lan && _behavior.CloseOnFocusLoss && !_fileActionActive && _lanDialogDepth == 0 && !ResultContextMenu.IsOpen)
        {
            Hide();
        }
    }
}
