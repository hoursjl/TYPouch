using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace TYPouch.App.Services;

// The official initializer installs its service executable under protected Program Files.
public static class BundledIndexPrerequisite
{
    public const string SetupSha256 = "C42EFAD041D4C0BB4D4AC97AE7CBE89F153EC1FE078772392E749C7F5D5282D3";
    public const string InstallOptions = "-app-data -install-service -disable-run-as-admin -disable-update-notification -uninstall-run-on-system-startup -uninstall-start-menu-shortcuts -uninstall-desktop-shortcut -uninstall-folder-context-menu -uninstall-url-protocol -uninstall-efu-association";

    public static bool ServiceExists()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Everything", false);
        return key is not null;
    }

    public static ProcessStartInfo CreateStartInfo()
    {
        var engineDirectory = Path.Combine(AppContext.BaseDirectory, "engine");
        var file = Path.Combine(engineDirectory, "Everything-Setup.exe");
        var protectedDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything");
        return new ProcessStartInfo(file)
        {
            WorkingDirectory = engineDirectory,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            // NSIS requires /D last and unquoted, including paths containing spaces.
            Arguments = "/S -install-options \"" + InstallOptions + "\" /D=" + protectedDirectory
        };
    }

    public static ProcessStartInfo CreateServiceStartInfo() => new(Path.Combine(Environment.SystemDirectory, "sc.exe"))
    {
        Arguments = "start Everything",
        UseShellExecute = true,
        Verb = "runas",
        WindowStyle = ProcessWindowStyle.Hidden
    };

    public static async Task<int> StartExistingServiceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            int nativeResult = await Task.Run(TryStartExistingService, cancellationToken);
            if (nativeResult != 5) return nativeResult; // ERROR_ACCESS_DENIED
            cancellationToken.ThrowIfCancellationRequested();
            // Shell elevation can wait for UAC; keep it off the UI thread.
            using var process = await Task.Run(() => Process.Start(CreateServiceStartInfo()), cancellationToken);
            if (process is null) return 1;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return 1460; }
            return process.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 1223; }
    }

    private static int TryStartExistingService()
    {
        nint manager = OpenSCManager(null, null, 0x0001);
        if (manager == 0) return Marshal.GetLastWin32Error();
        try
        {
            // Check first so a service already starting never causes an elevation prompt.
            nint query = OpenService(manager, "Everything", 0x0004);
            if (query == 0) return Marshal.GetLastWin32Error();
            try
            {
                if (!QueryServiceStatus(query, out var status)) return Marshal.GetLastWin32Error();
                if (status.CurrentState is 2 or 4) return 1056; // SERVICE_START_PENDING or SERVICE_RUNNING
            }
            finally { CloseServiceHandle(query); }

            nint start = OpenService(manager, "Everything", 0x0010);
            if (start == 0) return Marshal.GetLastWin32Error();
            try { return StartService(start, 0, 0) ? 0 : Marshal.GetLastWin32Error(); }
            finally { CloseServiceHandle(start); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManager(string? machineName, string? databaseName, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenService(nint manager, string serviceName, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(nint service, out ServiceStatus status);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(nint service, uint argumentCount, nint arguments);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint handle);

    public static async Task<bool> InitializeAsync(CancellationToken cancellationToken = default)
    {
        // Existing service recovery starts it separately; never reinstall it here.
        if (ServiceExists()) return false;
        var start = CreateStartInfo();
        using (var stream = File.OpenRead(start.FileName))
        {
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(SetupSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The bundled initialization component failed integrity verification.");
        }
        try
        {
            using var process = Process.Start(start);
            if (process is null) return false;
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0 && ServiceExists();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return false; }
    }
}
