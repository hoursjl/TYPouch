using System.IO;
using System.Threading;
using System.Windows;
using TYPouch.App.Lan;
using TYPouch.App.Appearance;
using TYPouch.App.Config;
using TYPouch.App.FlyingMouse;
using TYPouch.App.Hotkey;
using TYPouch.App.Search;
using TYPouch.App.Screenshot;
using TYPouch.App.Services;
using TYPouch.App.Tray;
using TYPouch.App.Views;
using TYPouch.Translate;

namespace TYPouch.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "TYPouch.App.SingleInstance";
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _modelGate = new(1, 1);
    private Mutex? _singleInstance;
    private Mutex? _legacyInstance;
    private bool _ownsLegacyInstance;
    private bool _ownsMutex;
    private ConfigStore? _configStore;
    private AppConfig? _config;
    private DoubleCtrlHook? _hook;
    private SearchToggleHotkey? _searchShortcut;
    private string? _searchShortcutNotice;
    private SearchToggleHotkey? _screenshotShortcut;
    private string? _screenshotShortcutNotice;
    private CaptureCoordinator? _capture;
    private SelectionTranslationHotkey? _selectionHook;
    private TrayIcon? _tray;
    private SearchWindow? _searchWindow;
    private SettingsWindow? _settingsWindow;
    private HelpWindow? _helpWindow;
    private CancellationTokenSource? _settingsWork;
    private LocalSearchController? _localSearch;
    private TranslationService? _translation;
    private SkinManager? _skins;
    private AppLog? _log;
    private ModelManager? _models;
    private string? _statusNotice;
    private BundledIndexService? _bundledIndex;
    private BundledIndexStartup? _indexStartup;
    private string? _indexStatusMessage;
    private bool _indexSetupActive;
    private LanController? _lan;
    private bool _lanAttentionEnabled;
    private FlyingMouseController? _flyingMouse;
    private FlyingMouseDiagnostics? _flyingDiagnostics;
    private FlyingMouseClipboard? _flyingClipboard;
    private FlyingMouseClipboardProgressWindow? _flyingClipboardProgress;
    private FlyingMouseDragCopy? _flyingDrag;
    private FlyingMouseInput? _flyingInput;
    private FlyingMouseWindow? _flyingWindow;
    private FlyingMouseIndicator? _flyingStatus;
    private bool _flyingInputReady;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstance = new Mutex(true, SingleInstanceMutexName, out _ownsMutex);
        if (!_ownsMutex) { Shutdown(); return; }
        // Hold the legacy mutex during the transition so an older executable cannot open the same data.
        _legacyInstance = new Mutex(true, "TYSearch.App.SingleInstance", out _ownsLegacyInstance);
        if (!_ownsLegacyInstance) { Shutdown(); return; }
        var paths = AppPaths.Current;
        _log = new AppLog(paths.LogsDirectory);
        _log.TryWrite(AppLogEvent.ApplicationStarted);
        _configStore = new ConfigStore(paths.ConfigDirectory);
        _config = _configStore.Load();
        _log.DetailedLogging = _config.DetailedLogging;
        SyncAutoStartState();
        _models = new ModelManager(paths.ModelsDirectory);
        _translation = CreateTranslation();
        ApplySkin();
        _tray = new TrayIcon();
        SyncTrayAppearance();
        _tray.ToggleRequested += ToggleSearchWindow;
        _tray.OpenRequested += OpenFromTray;
        _tray.LanRequested += () => EnsureWindow().ShowLanConversation();
        _tray.NotificationClicked += () => EnsureWindow().ShowLanConversation(_lan?.LastNotificationPeerId);
        _tray.SettingsRequested += ShowSettings;
        _tray.ScreenshotRequested += () => Dispatcher.BeginInvoke(StartScreenshot);
        _tray.FlyingMouseRequested += ShowFlyingMouse;
        _tray.ExitRequested += Shutdown;
        _tray.AboutRequested += ShowAboutSettings;
        _tray.HelpRequested += ShowHelp;
        _lan = new LanController(Dispatcher, paths.ConfigDirectory, paths.DataDirectory, _log);
        _lan.Notification += (title, body) => { if (_lan.Enabled) _tray?.ShowNotification(title, body); };
        _lanAttentionEnabled = _lan.Enabled;
        _lan.ChangedState += () =>
        {
            _searchWindow?.RefreshLanStatus(); _tray?.SetUnread(_lan.Unread, _lan.UnseenFiles);
            if (_lanAttentionEnabled && !_lan.Enabled) _tray?.ShowNotification("", "");
            _lanAttentionEnabled = _lan.Enabled;
        };
        _ = InitializeLanAsync();
        InitializeFlyingMouse();
        InstallHotkeys();
        if (_configStore.UsedDefaults) _statusNotice = "配置文件无法读取，当前使用默认设置。";
        _log.TryWrite(AppLogEvent.ConfigurationLoaded);
        _bundledIndex = new BundledIndexService(dataDirectory: Path.Combine(paths.DataDirectory, "index"));
        _indexStartup = new BundledIndexStartup(_bundledIndex);
        _ = EnsureBundledIndexAsync(false);
        _ = CheckTranslationEngineAsync();
    }

    private async Task CheckTranslationEngineAsync()
    {
        try
        {
            var notice = new TranslationEngineNotice(_models!, Path.Combine(AppContext.BaseDirectory, "Runtime", "translate_worker.py"));
            if (await notice.IsInstalledAsync(_lifetime.Token))
            {
                // Load both local directions before the first query, without delaying the UI.
                if (_translation is not null) await _translation.WarmUpAsync(_lifetime.Token);
                return;
            }
        }
        catch (OperationCanceledException) { }
    }

    private void ShowTranslationSettings()
    {
        ShowSettings();
        if (_settingsWindow?.FindName("SettingsTabs") is System.Windows.Controls.TabControl tabs)
            tabs.SelectedItem = tabs.Items.OfType<System.Windows.Controls.TabItem>().FirstOrDefault(tab => tab.Header?.ToString() == "翻译");
    }

    private void ShowScreenshotSettings()
    {
        ShowSettings();
        if (_settingsWindow?.FindName("SettingsTabs") is System.Windows.Controls.TabControl tabs)
            tabs.SelectedItem = tabs.Items.OfType<System.Windows.Controls.TabItem>().FirstOrDefault(tab => tab.Header?.ToString() == "截图");
    }

    private async Task InitializeLanAsync()
    {
        try { if (_lan is not null) await _lan.InitializeAsync(); }
        catch (Exception ex) when (LanController.Expected(ex)) { _statusNotice = "局域网未启动：" + ex.Message; }
    }

    private void InitializeFlyingMouse()
    {
        try
        {
            _flyingMouse = new(Dispatcher, AppPaths.Current.ConfigDirectory);
            if (_flyingDiagnostics is null)
            {
                _flyingDiagnostics = new(AppPaths.Current.LogsDirectory, profile: _config!.DetailedLogging
                    ? FlyingMouseLogProfile.Test : FlyingMouseLogProfile.Release);
                _flyingDiagnostics.Write(FlyingMouseEvent.Started);
            }
            _flyingMouse.Diagnostics = _flyingDiagnostics;
            _flyingMouse.OnlineDiagnostics.LogDirectory = AppPaths.Current.LogsDirectory;
            _flyingMouse.OnlineDiagnostics.ConfirmationRequested += peer =>
                _tray?.ShowNotification("TYPouch 联机诊断", $"{_flyingMouse.DeviceName(peer)} 请求采样状态和最近日志。请在设置的常规页确认。");
            _flyingClipboard = new(_flyingMouse, Dispatcher, new FlyingMouseClipboardNative(), Path.Combine(AppPaths.Current.DataDirectory, "flying-mouse-clipboard"));
            _flyingDrag = new(_flyingMouse, Dispatcher, Path.Combine(AppPaths.Current.DataDirectory, "flying-mouse-drag"));
            _flyingDrag.Changed += () => _flyingMouse.UpdateClipboardStatus(_flyingDrag.Status);
            _flyingDrag.DeliveryFailed += text => _tray?.ShowNotification("飞鼠文件拖放", text);
            _flyingClipboardProgress = new(_flyingClipboard.CancelFileProgress);
            _flyingClipboard.FileProgressChanged += _flyingClipboardProgress.ShowProgress;
            _flyingClipboard.Changed += () =>
            {
                _flyingMouse.UpdateClipboardStatus(_flyingClipboard.Status);
                _flyingStatus?.Refresh(_flyingMouse);
            };
            _flyingMouse.ConfirmPairingAsync = FlyingMouseDialogs.ConfirmAsync;
            _flyingMouse.InputReady = () => _flyingInputReady && _flyingInput?.Healthy == true;
            _flyingMouse.Changed += OnFlyingMouseChanged;
            if (_flyingMouse.Preferences.Enabled) _ = StartFlyingMouseAsync();
        }
        catch (Exception ex) when (FlyingMouseController.Expected(ex)) { _flyingDiagnostics?.Write(FlyingMouseEvent.Stopped, error: ex); _statusNotice = "飞鼠配置无法读取，已保持关闭：" + ex.Message; }
    }
    private async Task StartFlyingMouseAsync()
    {
        try { if (_flyingMouse is not null) await _flyingMouse.StartAsync(); }
        catch (Exception ex) when (FlyingMouseController.Expected(ex)) { _flyingMouse?.Log(FlyingMouseEvent.Stopped, error: ex); _statusNotice = "飞鼠未启动：" + ex.Message; }
    }
    private async void OnFlyingMouseChanged()
    {
        if (_flyingMouse is null) return;
        if (_flyingMouse.Enabled && _flyingInput is null)
        {
            var controller = _flyingMouse;
            var session = controller.ConnectionSession;
            FlyingMouseInput? input = null;
            try
            {
                input = new(controller, Dispatcher); _flyingInput = input;
                await input.EnsureStartedAsync();
                if (!ReferenceEquals(_flyingInput, input) || !ReferenceEquals(controller.ConnectionSession, session)) return;
                _flyingInputReady = controller.Enabled;
                controller.InputBecameReady();
            }
            catch (Exception ex) when (FlyingMouseController.Expected(ex))
            {
                if (!ReferenceEquals(_flyingInput, input) || !ReferenceEquals(controller.ConnectionSession, session)) return;
                _flyingInputReady = false; controller.RecoverInput("输入组件未就绪：" + ex.Message, FlyingMouseReason.HookUnavailable);
            }
        }
        if (!_flyingMouse.Enabled)
        { _flyingInputReady = false; var input = _flyingInput; _flyingInput = null; input?.Dispose(); }
        if (_flyingMouse.Enabled)
        {
            _flyingStatus ??= new(_flyingMouse, Dispatcher);
            _flyingStatus.Refresh(_flyingMouse);
        }
        else { _flyingStatus?.Close(); _flyingStatus = null; }
    }
    private void ShowFlyingMouse()
    {
        if (_capture?.IsActive == true) return;
        if (_flyingMouse is null) InitializeFlyingMouse();
        if (_flyingMouse is null)
        { MessageBox.Show("飞鼠配置无法读取。请保留原配置并检查日志后重试。", "TYPouch 飞鼠"); return; }
        if (_flyingWindow is null)
        {
            _flyingWindow = new(_flyingMouse);
            _flyingWindow.Closed += (_, _) => _flyingWindow = null;
        }
        _flyingWindow.Show(); _flyingWindow.Activate();
    }
    private TranslationService CreateTranslation()
    {
        var service = new TranslationService(_models);
        service.Finished += result => _log?.TryWrite(
            result.Ok ? AppLogEvent.TranslationCompleted : AppLogEvent.TranslationFailed,
            result.Ok ? AppLogLevel.Debug : AppLogLevel.Warning, result.WorkerExitCode, result.ElapsedMs, (int?)result.WorkerError);
        return service;
    }

    private void ApplySkin()
    {
        var directory = _config!.Appearance.UserSkinDir ?? AppPaths.Current.SkinsDirectory;
        if (_skins is null || !_skins.UserSkinDirectory.Equals(Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase))
        {
            _skins?.Dispose();
            _skins = new SkinManager(this, directory);
            _skins.SkinChanged += _ => SyncTrayAppearance();
        }
        var loaded = _skins.Apply(_config.Appearance.CurrentSkin, _config.Appearance.FollowSystemDarkMode);
        _log?.TryWrite(loaded.UsedFallback ? AppLogEvent.SkinFallback : AppLogEvent.SkinApplied);
        if (loaded.UsedFallback) _statusNotice = "皮肤文件不可用，已使用简洁清新皮肤。";
    }

    private void SyncTrayAppearance()
    {
        if (TryFindResource("AccentBrush") is System.Windows.Media.SolidColorBrush brush)
        {
            var color = brush.Color;
            _tray?.SetAccent(System.Drawing.Color.FromArgb(color.R, color.G, color.B));
        }
    }

    private void InstallHotkeys()
    {
        _hook?.Dispose();
        _searchShortcut?.Dispose();
        _searchShortcut = null;
        _searchShortcutNotice = null;
        _selectionHook?.Dispose();
        _selectionHook = null;
        // Release previous owners before a shortcut is reassigned to capture.
        UpdateScreenshotHotkey();
        _hook = new DoubleCtrlHook(_config!.Hotkey.Summon.MaxIntervalMs);
        _hook.DoubleCtrlPressed += () => Dispatcher.BeginInvoke(ToggleSearchWindow);
        try { _hook.Start(); }
        catch (InvalidOperationException)
        {
            _statusNotice = "双击 Ctrl 热键注册失败，可通过托盘打开搜索。";
            _log?.TryWrite(AppLogEvent.HotkeyFailed, AppLogLevel.Warning);
        }
        InstallSelectionHotkey(_config.Translation);
        var shortcut = _config.Hotkey.SearchToggle;
        if (!shortcut.Enabled) return;
        _searchShortcutNotice = shortcut.Validate(_config.Translation);
        if (_searchShortcutNotice is null)
        {
            var registration = new SearchToggleHotkey(shortcut.ModifierMask, shortcut.VirtualKey);
            registration.Pressed += () => Dispatcher.BeginInvoke(ToggleSearchWindow);
            if (registration.TryStart()) { _searchShortcut = registration; return; }
            registration.Dispose();
            _searchShortcutNotice = "自定义搜索栏快捷键无法注册，请换一个组合键。双击 Ctrl 仍可使用。";
        }
        _log?.TryWrite(AppLogEvent.HotkeyFailed, AppLogLevel.Warning);
    }

    private void UpdateScreenshotHotkey()
    {
        _capture?.Cancel();
        _screenshotShortcut?.Dispose();
        _screenshotShortcut = null;
        _screenshotShortcutNotice = null;
        InstallScreenshotHotkey(_config!.Screenshot);
    }

    private void InstallScreenshotHotkey(ScreenshotConfig config)
    {
        if (!config.FeatureEnabled || !config.Enabled) return;
        _screenshotShortcutNotice = config.Validate(_config!.Hotkey.SearchToggle, _config.Translation);
        if (_screenshotShortcutNotice is null)
        {
            var registration = new SearchToggleHotkey(config.ModifierMask, config.VirtualKey);
            registration.Pressed += () => Dispatcher.BeginInvoke(StartScreenshot);
            if (registration.TryStart()) { _screenshotShortcut = registration; return; }
            registration.Dispose();
            _screenshotShortcutNotice = "截图快捷键无法注册，可能已被其他程序占用；请在设置的截图页更换组合键。托盘截图仍可使用。";
        }
        _tray?.ShowNotification("截图快捷键未启用", _screenshotShortcutNotice);
        _log?.TryWrite(AppLogEvent.HotkeyFailed, AppLogLevel.Warning);
    }

    private void StartScreenshot()
    {
        if (_capture?.IsActive == true) return;
        // Entry points lead to explicit consent instead of capturing while disabled.
        if (_config?.Screenshot.FeatureEnabled != true) { ShowScreenshotSettings(); return; }
        if (_capture is null)
        {
            _capture = new CaptureCoordinator(selectedOcrEngine: () => _config!.Screenshot.OcrEngine, log: _log);
            _capture.TranslateTextAsync = async (text, token) =>
            {
                var result = await _translation!.TranslateAsync(text, cancellationToken: token);
                if (!result.Ok) throw new InvalidOperationException(result.Error ?? "本地翻译失败。");
                return result.Text ?? "";
            };
            _capture.OpenTranslationSettings = ShowTranslationSettings;
            _capture.OpenOcrSettings = ShowScreenshotSettings;
            _capture.Notice += message => _tray?.ShowNotification("截图", message);
            _capture.SessionEnded += () =>
            {
                if (!_lifetime.IsCancellationRequested) InstallSelectionHotkey(_config!.Translation);
            };
        }
        // Suspend selection capture so it cannot synthesize Ctrl+C over the overlay.
        _selectionHook?.Dispose();
        _selectionHook = null;
        _capture.Start();
    }

    private void InstallSelectionHotkey(TranslationConfig config)
    {
        if (!config.SelectionHotkeyEnabled) return;
        var modifiers = SearchToggleConfig.GetModifierMask(config.SelectionModifiers);
        _selectionHook = new SelectionTranslationHotkey(true, modifiers, config.SelectionVirtualKey);
        _selectionHook.Error += message =>
        {
            _statusNotice = message;
            _log?.TryWrite(AppLogEvent.HotkeyFailed, AppLogLevel.Warning);
            if (_searchWindow?.IsVisible == true) _searchWindow.SetStatusMessage(message, true);
        };
        _selectionHook.TextCaptured += text =>
        {
            if (_capture?.IsActive == true) return;
            var window = EnsureWindow();
            window.Present();
            window.ShowSelectionTranslation(text);
        };
        _selectionHook.TryStart();
    }

    private SearchWindow EnsureWindow()
    {
        if (_searchWindow is not null) return _searchWindow;
        _localSearch ??= new LocalSearchController(Dispatcher, _log);
        _searchWindow = new SearchWindow { DiagnosticLog = _log };
        if (_lan is not null) _searchWindow.AttachLan(_lan);
        _searchWindow.Attach(_localSearch);
        ConfigureWindow();
        _searchWindow.OpenSettingsRequested += ShowSettings;
        _searchWindow.OpenHelpRequested += ShowHelp;
        _searchWindow.ScreenshotRequested += StartScreenshot;
        _searchWindow.FlyingMouseRequested += ShowFlyingMouse;
        _searchWindow.IsVisibleChanged += (_, _) => _tray?.SetWindowVisible(_searchWindow.IsVisible);
        return _searchWindow;
    }

    private void ConfigureWindow()
    {
        if (_searchWindow is null) return;
        _searchWindow.AttachEngines(_config!.Web);
        _searchWindow.AttachCommands(_config.Commands);
        _searchWindow.AttachTranslation(_translation!, _config.Translation.TriggerWord);
        _searchWindow.ApplyConfig(_config.Window, _config.Behavior);
        _searchWindow.RefreshConfigurationRoute();
    }

    private void OpenFromTray()
    {
        if (_capture?.IsActive == true) return;
        // Tray attention opens its conversation; keyboard search keeps its own route.
        if (_lan is { } lan && (lan.Unread > 0 || lan.UnseenFiles > 0))
            EnsureWindow().ShowLanConversation(lan.LastNotificationPeerId);
        else ToggleSearchWindow();
    }

    private void ToggleSearchWindow()
    {
        if (_capture?.IsActive == true) return;
        var window = EnsureWindow();
        if (window.IsVisible) window.Hide();
        else
        {
            window.Present();
            if ((_screenshotShortcutNotice ?? _searchShortcutNotice ?? _statusNotice) is { } notice) window.SetStatusMessage(notice, true);
        }
    }

    private void ShowSettings() => ShowSettings(showAbout: false);

    private void ShowAboutSettings() => ShowSettings(showAbout: true);

    private void ShowSettings(bool showAbout)
    {
        if (_capture?.IsActive == true) return;
        SyncAutoStartState();
        if (_settingsWindow is { IsVisible: true } existingWindow)
        {
            if (showAbout) existingWindow.ShowAboutTab();
            existingWindow.Activate();
            return;
        }
        _searchWindow?.Hide();
        var window = new SettingsWindow(_config!);
        if (_flyingMouse is { } controller) window.AttachOnlineDiagnostics(controller);
        _settingsWindow = window;
        window.SearchShortcutNotice = _searchShortcutNotice;
        window.ScreenshotShortcutNotice = _screenshotShortcutNotice;
        window.SetConfigLocation(_configStore!.ConfigPath);
        if (_indexStatusMessage is { } indexStatus) window.SetIndexStatus(indexStatus);
        _settingsWork = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var work = _settingsWork;
        window.ConfigSaved += SaveSettings;
        window.ModelRefreshRequested += () => RefreshModelStatus(window, work.Token);
        window.ModelDownloadRequested += id => RunModelOperation(window, id, null, work.Token);
        window.ModelDeleteRequested += id => RunModelOperation(window, id, null, work.Token, remove: true);
        window.ModelImportRequested += (id, directory) => RunModelOperation(window, id, directory, work.Token);
        window.IndexInitializationRequested += async () => await EnsureBundledIndexAsync(true);
        window.HelpRequested += ShowHelp;
        window.Closed += (_, _) => { work.Cancel(); if (_settingsWindow == window) _settingsWindow = null; };
        // Select the requested tab before showing a new settings window.
        if (showAbout) window.ShowAboutTab();
        window.Show();
    }

    private void ShowHelp()
    {
        if (_capture?.IsActive == true) return;
        _searchWindow?.Hide();
        if (_helpWindow?.IsVisible == true) { _helpWindow.Activate(); return; }
        var window = new HelpWindow();
        _helpWindow = window;
        window.Closed += (_, _) => { if (_helpWindow == window) _helpWindow = null; };
        window.Show();
    }

    // Indexing runs in our private instance; a shared service is never replaced or stopped.
    private async Task EnsureBundledIndexAsync(bool retryInitialization)
    {
        if (_bundledIndex is null || _indexStartup is null || _indexSetupActive) return;
        _indexSetupActive = true;
        try
        {
            SetIndexStatus("正在准备本地索引…");
            var status = await _indexStartup.PrepareAsync(retryInitialization, _lifetime.Token);
            // A newly created database may appear after its message window is ready.
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (status.State is BundledIndexState.Starting or BundledIndexState.IpcAvailable
                && DateTime.UtcNow < deadline)
            {
                await Task.Delay(300, _lifetime.Token);
                status = await Task.Run(_bundledIndex.Inspect, _lifetime.Token);
            }
            var ready = status.State == BundledIndexState.DatabaseLoaded;
            var message = ready ? "本地索引已就绪。" : status.State switch
            {
                BundledIndexState.NeedsNtfsPermission => status.Message,
                BundledIndexState.Starting or BundledIndexState.IpcAvailable => "正在建立本地索引，首次准备可能需要一些时间。",
                BundledIndexState.MissingFiles or BundledIndexState.IntegrityFailure => "内置索引组件缺失或损坏，请重新安装 TYPouch。",
                _ => "本地索引暂未就绪，可在设置的常规页重试索引准备。"
            };
            SetIndexStatus(message);
            _statusNotice = ready ? null : message;
            if (ready) _searchWindow?.RefreshConfigurationRoute();
            else if (_searchWindow?.IsVisible == true) _searchWindow.SetStatusMessage(message, true);
            _log?.TryWrite(ready ? AppLogEvent.IndexReady : AppLogEvent.IndexFailed,
                ready ? AppLogLevel.Information : AppLogLevel.Warning, (int)status.State);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            _statusNotice = ex is InvalidDataException
                ? "内置索引初始化组件损坏，请重新安装 TYPouch。"
                : "本地索引准备未完成，可在设置的常规页重试。";
            SetIndexStatus(_statusNotice);
            if (_searchWindow?.IsVisible == true) _searchWindow.SetStatusMessage(_statusNotice, true);
            _log?.TryWrite(AppLogEvent.IndexFailed, AppLogLevel.Warning, ex.HResult);
        }
        finally { _indexSetupActive = false; }
    }

    // Keep startup results available when settings are opened later.
    private void SetIndexStatus(string message)
    {
        _indexStatusMessage = message;
        _settingsWindow?.SetIndexStatus(message);
    }

    // Reflect the installer or Windows state without changing the Run value or saving config.
    private void SyncAutoStartState()
    {
        try
        {
            _config!.AutoStart = new AutoStartService().IsEnabled();
            _settingsWindow?.SetAutoStartState(_config.AutoStart);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or ArgumentException)
        {
            _log?.TryWrite(AppLogEvent.AutoStartFailed, AppLogLevel.Warning);
            _statusNotice = "无法读取开机启动状态，请检查 Windows 启动设置。";
        }
    }

    private void SaveSettings(AppConfig next)
    {
        // Apply OS startup changes only when the user explicitly saves settings.
        var autoStart = new AutoStartService();
        var previous = autoStart.CaptureCommand();
        bool startupChanged = next.AutoStart ? !autoStart.IsEnabled() : previous is not null;
        try
        {
            if (startupChanged) autoStart.SetEnabled(next.AutoStart);
            _configStore!.Save(next);
        }
        catch
        {
            if (startupChanged)
            {
                // Preserve the exact command, including a previous installation path.
                try { autoStart.RestoreCommand(previous); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                { _log?.TryWrite(AppLogEvent.AutoStartFailed, AppLogLevel.Error); }
            }
            _log?.TryWrite(AppLogEvent.ConfigurationFailed, AppLogLevel.Error);
            throw;
        }
        var loggingChanged = _config!.DetailedLogging != next.DetailedLogging;
        _config = next;
        if (loggingChanged)
        {
            if (_log is not null) _log.DetailedLogging = next.DetailedLogging;
            if (_flyingDiagnostics is { } diagnostics) _ = ApplyFlyingLogLevelAsync(diagnostics, next.DetailedLogging);
        }
        _statusNotice = null;
        ApplySkin();
        InstallHotkeys();
        if (_settingsWindow is { } settings)
        { settings.SearchShortcutNotice = _searchShortcutNotice; settings.ScreenshotShortcutNotice = _screenshotShortcutNotice; }
        ConfigureWindow();
        _log?.TryWrite(AppLogEvent.ConfigurationSaved);
    }

    private async Task ApplyFlyingLogLevelAsync(FlyingMouseDiagnostics diagnostics, bool detailed)
    {
        try { await diagnostics.SetDetailedAsync(detailed); }
        catch (System.Threading.Channels.ChannelClosedException) when (_lifetime.IsCancellationRequested) { }
    }

    private async void RefreshModelStatus(SettingsWindow window, CancellationToken token, string? preserveStatusId = null)
    {
        bool entered = false;
        try
        {
            await _modelGate.WaitAsync(token);
            entered = true;
            var runtime = await Task.Run(() => _models!.Validate("runtime"), token);
            foreach (var id in new[] { "opus-mt-en-zh", "opus-mt-zh-en" })
            {
                var status = await Task.Run(() => _models!.Validate(id), token);
                token.ThrowIfCancellationRequested();
                var text = status switch
                {
                    ModelStatus.Valid when runtime == ModelStatus.Valid => "已安装 · 可脱机使用",
                    ModelStatus.Valid => "模型已安装，运行库缺失或损坏，请重新下载或离线导入完整包。",
                    ModelStatus.ChecksumMismatch => "SHA-256 校验失败，请重新安装。",
                    _ => "尚未安装"
                };
                bool installed = status == ModelStatus.Valid && runtime == ModelStatus.Valid;
                bool repair = !installed && Directory.Exists(_models!.ModelDirectory(id));
                window.SetModelAvailability(id, installed, repair, id == preserveStatusId ? null : text);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.TryWrite(AppLogEvent.ModelFailed, AppLogLevel.Warning);
        }
        finally { if (entered) _modelGate.Release(); }
    }

    private async void RunModelOperation(SettingsWindow window, string id, string? directory, CancellationToken token, bool remove = false)
    {
        bool entered = false;
        bool finished = false;
        try
        {
            window.SetModelStatus(id, remove ? "等待删除…" : "等待安装…", true);
            await _modelGate.WaitAsync(token);
            entered = true;
            // Progress posts can arrive after a failed import; never replace its terminal status.
            IProgress<string> progress = new Progress<string>(stage =>
            {
                if (!finished && !token.IsCancellationRequested) window.SetModelStatus(id, stage, true);
            });
            string? version = null;
            if (remove) await Task.Run(() => _models!.RemoveAsync(id, token), token);
            else
            {
                var installer = new OpusModelInstaller(_models!);
                if (directory is not null) await installer.ImportAsync(directory, id, progress, token);
                else
                {
                    var feed = new GitHubReleaseFeed();
                    progress.Report("正在检查 GitHub 组件版本…");
                    var release = await feed.GetComponentAsync(id, token);
                    version = release.Version.ToString();
                    if (await Task.Run(() =>
                        GitHubReleaseFeed.HasManifest(_models!.ModelDirectory(id), "model.json", release.ManifestSha256) &&
                        GitHubReleaseFeed.HasManifest(_models.ModelDirectory("runtime"), "model.json", release.RuntimeSha256!) &&
                        _models.Validate(id) == ModelStatus.Valid && _models.Validate("runtime") == ModelStatus.Valid, token))
                    {
                        window.SetModelStatus(id, $"已是最新组件 {version}。");
                        return;
                    }
                    progress.Report($"正在下载组件 {version}…");
                    using var download = await feed.DownloadAsync(release.Archive, progress, token);
                    await installer.ImportReleaseAsync(download.FilePath, id, release.ManifestSha256, release.RuntimeSha256!, progress, token);
                }
            }
            window.SetModelStatus(id, remove ? "已删除 · 可重新在线安装或导入 ZIP" :
                version is null ? "已安装 · 可脱机使用" : $"已安装 {version} · 可脱机使用");
            window.SetModelAvailability(id, !remove, false);
            _log?.TryWrite(remove ? AppLogEvent.ModelRemoved : AppLogEvent.ModelInstalled);
            ConfigureWindow();
        }
        catch (OperationCanceledException) { window.SetModelStatus(id, remove ? "删除已取消。" : "安装已取消。"); }
        catch (Exception ex) when (SettingsWindow.IsUpdateError(ex) || ex is PlatformNotSupportedException)
        {
            window.SetModelStatus(id, (remove ? "删除失败：" : "安装失败：") + SettingsWindow.UpdateErrorMessage(ex));
            _log?.TryWrite(AppLogEvent.ModelFailed, AppLogLevel.Warning);
        }
        finally
        {
            finished = true;
            if (entered) _modelGate.Release();
            RefreshModelStatus(window, token, preserveStatusId: id);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _lifetime.Cancel();
        _flyingClipboard?.Dispose();
        _flyingClipboardProgress?.Dispose();
        _flyingDrag?.Dispose();
        _flyingMouse?.Dispose();
        _flyingInput?.Dispose();
        _flyingDiagnostics?.Dispose();
        _flyingWindow?.Close();
        _flyingStatus?.Close();
        _capture?.Dispose();
        _screenshotShortcut?.Dispose();
        _lan?.Dispose();
        _settingsWork?.Cancel();
        _localSearch?.Dispose();
        _translation?.Dispose();
        _selectionHook?.Dispose();
        _searchShortcut?.Dispose();
        _hook?.Dispose();
        _bundledIndex?.StopOwnedAsync().GetAwaiter().GetResult();
        _skins?.Dispose();
        _tray?.Dispose();
        if (_ownsLegacyInstance) _legacyInstance?.ReleaseMutex();
        _legacyInstance?.Dispose();
        if (_ownsMutex) _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        _log?.TryWrite(AppLogEvent.ApplicationStopped);
        base.OnExit(e);
    }
}
