using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using Microsoft.Win32;
using TYPouch.App.Screenshot;
using TYPouch.App.Services;

namespace TYPouch.App.Views;

public partial class SettingsWindow
{
    private readonly CancellationTokenSource _updateWork = new();
    private readonly GitHubReleaseFeed _releaseFeed = new();
    private AppRelease? _appUpdate;

    private async void CheckAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        var token = _updateWork.Token;
        CheckAppUpdateButton.IsEnabled = false;
        InstallAppUpdateButton.Visibility = Visibility.Collapsed;
        _appUpdate = null;
        AppUpdateStatus.Text = "正在检查 GitHub 正式版本…";
        try
        {
            var release = await _releaseFeed.GetAppAsync(token);
            if (_closed) return;
            var current = new Version(typeof(SettingsWindow).Assembly.GetName().Version!.ToString(3));
            if (!GitHubReleaseFeed.IsUpdateAvailable(current, release.Version))
            {
                AppUpdateStatus.Text = $"已是最新版本。GitHub 正式版 {release.Version}。";
                return;
            }
            if (AppUpdateInstaller.FindInstalledDirectory(AppContext.BaseDirectory) is null)
            {
                AppUpdateStatus.Text = $"发现 {release.Version}。请打开 GitHub 发布页获取新版安装包。";
                return;
            }
            _appUpdate = release;
            InstallAppUpdateButton.Visibility = Visibility.Visible;
            AppUpdateStatus.Text = $"发现 {release.Version}。请保存当前工作，再启动更新安装程序。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsUpdateError(error))
        {
            AppUpdateStatus.Text = "检查更新失败：" + UpdateErrorMessage(error);
        }
        finally { if (!_closed) CheckAppUpdateButton.IsEnabled = true; }
    }

    private async void InstallAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_appUpdate is not { } release) return;
        var token = _updateWork.Token;
        CheckAppUpdateButton.IsEnabled = InstallAppUpdateButton.IsEnabled = false;
        AppUpdateStatus.Text = "正在下载更新…";
        bool downloading = true;
        try
        {
            var progress = new Progress<string>(stage => { if (downloading && !_closed) AppUpdateStatus.Text = stage; });
            using var download = await _releaseFeed.DownloadAsync(release.Installer, progress, token);
            token.ThrowIfCancellationRequested();
            using var installer = AppUpdateInstaller.Start(download.FilePath, AppContext.BaseDirectory);
            // Inno Setup can hand off to another process. Keep its source available during the upgrade.
            download.KeepFile = true;
            downloading = false;
            AppUpdateStatus.Text = $"已校验 {release.Version} 安装包。请在安装程序中完成更新。";
            await installer.WaitForExitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsUpdateError(error))
        {
            AppUpdateStatus.Text = "更新失败：" + UpdateErrorMessage(error);
        }
        finally
        {
            downloading = false;
            if (!_closed) CheckAppUpdateButton.IsEnabled = InstallAppUpdateButton.IsEnabled = true;
        }
    }

    private void OpenReleases_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(GitHubReleaseFeed.ReleasesUrl) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { AppUpdateStatus.Text = "无法打开浏览器，请检查默认浏览器设置。"; }
    }

    private async void UpdateOcr_Click(object sender, RoutedEventArgs e) => await RunOcrInstallAsync(null);

    private async void ImportOcr_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "导入离线 OCR 组件", Filter = "离线 OCR 组件（ZIP）|*.zip", CheckFileExists = true };
        if (picker.ShowDialog(this) == true) await RunOcrInstallAsync(picker.FileName);
    }

    private async Task RunOcrInstallAsync(string? path)
    {
        var token = _updateWork.Token;
        UpdateOcrButton.IsEnabled = ImportOcrButton.IsEnabled = false;
        OcrPackStatus.Text = path is null ? "正在检查 GitHub OCR 版本…" : "正在导入并校验离线 OCR…";
        bool downloading = false;
        try
        {
            if (path is not null)
            {
                await OfflineOcrPack.ImportAsync(path, OfflineOcrService.ImportedRuntime, token);
                OcrPackStatus.Text = "已导入 · 可脱机使用";
                return;
            }
            var release = await _releaseFeed.GetComponentAsync("ocr", token);
            var installed = OfflineOcrService.ResolveRuntime();
            if (installed is not null && await Task.Run(() => OfflineOcrPack.MatchesRelease(installed, release.ManifestSha256, token), token))
            {
                OcrPackStatus.Text = $"已是最新 OCR 组件 {release.Version}。";
                return;
            }
            OcrPackStatus.Text = $"正在下载 OCR {release.Version}…";
            downloading = true;
            var progress = new Progress<string>(stage => { if (downloading && !_closed) OcrPackStatus.Text = stage; });
            using var download = await _releaseFeed.DownloadAsync(release.Archive, progress, token);
            downloading = false;
            OcrPackStatus.Text = "正在校验并安装 OCR…";
            await OfflineOcrPack.ImportAsync(download.FilePath, OfflineOcrService.ImportedRuntime, token, release.ManifestSha256);
            OcrPackStatus.Text = $"已安装 OCR {release.Version} · 可脱机使用";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsUpdateError(error))
        {
            OcrPackStatus.Text = "OCR 安装失败：" + UpdateErrorMessage(error);
        }
        finally
        {
            downloading = false;
            if (!_closed)
            {
                UpdateOcrButton.IsEnabled = ImportOcrButton.IsEnabled = true;
                UpdateOcrButton.Content = OfflineOcrService.ResolveRuntime() is null ? "在线安装" : "在线更新";
            }
        }
    }

    internal static bool IsUpdateError(Exception error) => error is IOException or InvalidDataException or
        HttpRequestException or TimeoutException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or System.Text.Json.JsonException or Win32Exception;

    internal static string UpdateErrorMessage(Exception error) => error is HttpRequestException
        ? "无法连接 GitHub，请检查网络后重试。" : error.Message;
}
