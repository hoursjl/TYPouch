using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using TYPouch.App.Screenshot;

namespace TYPouch.App.Services;

internal static class AppUpdateInstaller
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{9A7F9151-687F-4BE8-AC87-5D4F0A3381C6}_is1";

    internal static string? FindInstalledDirectory(string applicationDirectory)
    {
        using var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var registration = currentUser.OpenSubKey(UninstallKey);
        if (registration?.GetValue("InstallLocation") is not string location || !Path.IsPathFullyQualified(location))
            return null;
        string installed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        return installed.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationDirectory)), StringComparison.OrdinalIgnoreCase)
            && OfflineOcrPack.IsLocalNormalPath(installed) && File.Exists(Path.Combine(installed, "TYPouch.exe"))
            ? installed : null;
    }

    internal static Process Start(string installer, string applicationDirectory)
    {
        var directory = FindInstalledDirectory(applicationDirectory)
            ?? throw new InvalidOperationException("找不到此应用对应的安装记录。");
        var start = new ProcessStartInfo(installer)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installer)!
        };
        start.ArgumentList.Add("/TYPouchUpdate=1");
        start.ArgumentList.Add("/DIR=" + directory);
        start.ArgumentList.Add("/NORESTART");
        return Process.Start(start) ?? throw new IOException("无法启动更新安装程序。");
    }
}
