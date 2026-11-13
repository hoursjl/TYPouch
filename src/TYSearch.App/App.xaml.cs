using System.IO;
using System.Threading;
using System.Windows;
using TYSearch.App.Lan;
using TYSearch.App.Appearance;
using TYSearch.App.Config;
using TYSearch.App.Hotkey;
using TYSearch.App.Search;
using TYSearch.App.Screenshot;
using TYSearch.App.Services;
using TYSearch.App.Tray;
using TYSearch.App.Views;
using TYSearch.Translate;

namespace TYSearch.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "TYSearch.App.SingleInstance";
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _modelGate = new(1, 1);
    private Mutex? _singleInstance;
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
    private Window? _translationEnginePrompt;
    private bool _translationEnginePromptPending;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstance = new Mutex(true, SingleInstanceMutexName, out _ownsMutex);
        if (!_ownsMutex) { Shutdown(); return; }
        var paths = AppPaths.Current;
        _log = new AppLog(paths.LogsDirectory);
        _log.TryWrite(AppLogEvent.ApplicationStarted);
        _configStore = new ConfigStore(paths.ConfigDirectory);
        _config = _configStore.Load();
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
        _tray.ExitRequested += Shutdown;
        _tray.HelpRequested += ShowHelp;
        _lan = new LanController(Dispatcher, paths.ConfigDirectory, paths.DataDirectory);
        _lan.Notification += (title, body) => { if (_lan.Enabled) _tray?.ShowNotification(title, body); };
        _lanAttentionEnabled = _lan.Enabled;
        _lan.ChangedState += () =>
        {
            _searchWindow?.RefreshLanStatus(); _tray?.SetUnread(_lan.Unread, _lan.UnseenFiles);
            if (_lanAttentionEnabled && !_lan.Enabled) _tray?.ShowNotification("", "");
            _lanAttentionEnabled = _lan.Enabled;
        };
        _ = InitializeLanAsync();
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
            if (await notice.IsInstalledAsync(_lifetime.Token)) return;
            _translationEnginePromptPending = true;
            ShowTranslationEnginePrompt();
        }
        catch (OperationCanceledException) { }
    }

    private void ShowTranslationEnginePrompt()
    {
        if (!_translationEnginePromptPending || _lifetime.IsCancellationRequested || _capture?.IsActive == true) return;
        _translationEnginePromptPending = false;
        if (_settingsWindow?.IsVisible == true) return;
        var prompt = TranslationEngineNotice.CreatePrompt(ShowTranslationSettings);
        _translationEnginePrompt = prompt;
        prompt.Closed += (_, _) => { if (_translationEnginePrompt == prompt) _translationEnginePrompt = null; };
        prompt.Show();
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
    private TranslationService CreateTranslation()
    {
        var service = new TranslationService(_models);
        service.Finished += result => _log?.TryWrite(
            result.Ok ? AppLogEvent.TranslationCompleted : AppLogEvent.TranslationFailed,
            result.Ok ? AppLogLevel.Information : AppLogLevel.Warning, result.WorkerExitCode, result.ElapsedMs, (int?)result.WorkerError);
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
            _capture = new CaptureCoordinator(selectedOcrEngine: () => _config!.Screenshot.OcrEngine);
            _capture.TranslateTextAsync = async (text, token) =>
            {
                var result = await _translation!.TranslateAsync(text, cancellationToken: token);
                if (!result.Ok) throw new InvalidOperationException(result.Error ?? "本地翻译失败。");
                return result.Text ?? "";
            };
            _capture.OpenTranslationSettings = ShowTranslationSettings;
            _capture.Notice += message => _tray?.ShowNotification("截图", message);
            _capture.SessionEnded += () =>
            {
                if (!_lifetime.IsCancellationRequested) InstallSelectionHotkey(_config!.Translation);
                ShowTranslationEnginePrompt();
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
        _localSearch ??= new LocalSearchController(Dispatcher);
        _searchWindow = new SearchWindow { LanDiagnosticLog = _log };
        if (_lan is not null) _searchWindow.AttachLan(_lan);
        _searchWindow.Attach(_localSearch);
        ConfigureWindow();
        _searchWindow.OpenSettingsRequested += ShowSettings;
        _searchWindow.OpenHelpRequested += ShowHelp;
        _searchWindow.ScreenshotRequested += StartScreenshot;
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

    private void ShowSettings()
    {
        if (_capture?.IsActive == true) return;
        SyncAutoStartState();
        if (_settingsWindow?.IsVisible == true) { _settingsWindow.Activate(); return; }
        _searchWindow?.Hide();
        var window = new SettingsWindow(_config!);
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
        window.ModelImportRequested += (id, directory) => RunModelOperation(window, id, directory, work.Token);
        window.IndexInitializationRequested += async () => await EnsureBundledIndexAsync(true);
        window.HelpRequested += ShowHelp;
        window.Closed += (_, _) => { work.Cancel(); if (_settingsWindow == window) _settingsWindow = null; };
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
        _config = next;
        _statusNotice = null;
        ApplySkin();
        InstallHotkeys();
        if (_settingsWindow is { } settings)
        { settings.SearchShortcutNotice = _searchShortcutNotice; settings.ScreenshotShortcutNotice = _screenshotShortcutNotice; }
        ConfigureWindow();
        _log?.TryWrite(AppLogEvent.ConfigurationSaved);
    }

    private async void RefreshModelStatus(SettingsWindow window, CancellationToken token)
    {
        try
        {
            foreach (var id in new[] { "opus-mt-en-zh", "opus-mt-zh-en" })
            {
                var status = await Task.Run(() => _models!.Validate(id), token);
                token.ThrowIfCancellationRequested();
                var runtime = await Task.Run(() => _models!.Validate("runtime"), token);
                var text = status switch
                {
                    ModelStatus.Valid when runtime == ModelStatus.Valid => "已安装 · 可脱机使用",
                    ModelStatus.Valid => "模型已安装，运行库缺失或损坏，请重新下载或离线导入完整包。",
                    ModelStatus.ChecksumMismatch => "SHA-256 校验失败，请重新安装。",
                    _ => "尚未安装"
                };
                window.SetModelStatus(id, text);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.TryWrite(AppLogEvent.ModelFailed, AppLogLevel.Warning);
        }
    }

    private async void RunModelOperation(SettingsWindow window, string id, string? directory, CancellationToken token)
    {
        bool entered = false;
        bool finished = false;
        try
        {
            window.SetModelStatus(id, "等待安装…", true);
            await _modelGate.WaitAsync(token);
            entered = true;
            // Progress posts can arrive after a failed import; never replace its terminal status.
            var progress = new Progress<string>(stage =>
            {
                if (!finished && !token.IsCancellationRequested) window.SetModelStatus(id, stage, true);
            });
            var installer = new OpusModelInstaller(_models!);
            if (directory is null) await installer.InstallAsync(id, progress, token);
            else await installer.ImportAsync(directory, id, progress, token);
            window.SetModelStatus(id, "已安装 · 可脱机使用");
            _log?.TryWrite(AppLogEvent.ModelInstalled);
            ConfigureWindow();
        }
        catch (OperationCanceledException) { window.SetModelStatus(id, "已取消；再次下载可继续。"); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
            or ArgumentException or System.Net.Http.HttpRequestException or TimeoutException or PlatformNotSupportedException)
        {
            window.SetModelStatus(id, "安装失败：" + ex.Message);
            _log?.TryWrite(AppLogEvent.ModelFailed, AppLogLevel.Warning);
        }
        finally { finished = true; if (entered) _modelGate.Release(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _lifetime.Cancel();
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
        if (_ownsMutex) _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        _log?.TryWrite(AppLogEvent.ApplicationStopped);
        base.OnExit(e);
    }
}
