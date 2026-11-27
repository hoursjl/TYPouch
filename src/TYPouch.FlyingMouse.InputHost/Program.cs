using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;
using TYPouch.App.FlyingMouse;
using TYPouch.FlyingMouse;

namespace TYPouch.FlyingMouse.InputHost;

internal static class Program
{
    private const string RegistryRoot = @"SOFTWARE\TYPouch\FlyingMouseInput";

    [STAThread]
    private static int Main(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || identity.User is not { } user)
            return 1;
        using var process = Process.GetCurrentProcess();
        int session = process.SessionId;
        if (session == 0 || !InputHostEnrollment.ProtectedInstallation()) return 1;
        if (args is ["--serve"])
        {
            var logon = AdministratorInputPipe.GetLogonSid(identity.AccessToken);
            if (logon is null) return 1;
            using var unique = new Mutex(true, $@"Local\TYPouch.FlyingMouse.InputHost.{user.Value}", out bool started);
            if (!started) return 0;
            using var cancellation = new CancellationTokenSource();
            using var ui = new ApplicationContext();
            using var hooks = new PhysicalInputObserver();
            if (!hooks.Ready) return 1;
            _ = Task.Run(() => ServeAsync(user, logon, session, hooks, cancellation.Token));
            Application.Run(ui);
            cancellation.Cancel();
            return 0;
        }
        return InputHostEnrollment.Run(args, user, RegistryRoot);
    }

    private static async Task ServeAsync(SecurityIdentifier user, SecurityIdentifier logon, int session, PhysicalInputObserver hooks, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = AdministratorInputPipe.Create(user, logon, session);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                hooks.Native.RefreshPhysicalState();
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || !ProcessIdToSessionId(pid, out uint clientSession) || clientSession != session) continue;
                using var setting = Registry.LocalMachine.OpenSubKey($@"{RegistryRoot}\{user.Value}");
                if (setting?.GetValue("HostKey") is not byte[] hostKey || setting.GetValue("Host") is not string host ||
                    setting.GetValue("Receiver") is not string receiver || setting.GetValue("Enrollment") is not string enrollment) continue;
                using var lease = new AdministratorInputLease(hostKey, host, receiver, Environment.TickCount64);
                await AdministratorInputTransport.ServeAsync(pipe, lease,
                    () => hooks.Ready && hooks.Native.DefaultDesktopAvailable() && EnrollmentActive(user, enrollment),
                    input => hooks.Native.Inject(input.Kind, input.Code, input.X, input.Y, input.Up, input.Extended, false),
                    hooks.Native.Release, stop).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or Win32Exception or
                JsonException or CryptographicException or InvalidOperationException)
            {
                // No data or input values leave the protected component.
                if (stop.IsCancellationRequested) return;
                await Task.Delay(error is Win32Exception ? 500 : 25, stop).ConfigureAwait(false);
            }
            finally { hooks.Native.Release(); }
            while (!stop.IsCancellationRequested && hooks.Native.HasInjectedState)
            {
                await Task.Delay(120, stop).ConfigureAwait(false);
                hooks.Native.RefreshPhysicalState();
                hooks.Native.Release();
            }
        }
    }

    private static bool EnrollmentActive(SecurityIdentifier user, string enrollment)
    {
        using var setting = Registry.LocalMachine.OpenSubKey($@"{RegistryRoot}\{user.Value}");
        return setting?.GetValue("Enrollment") as string == enrollment;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint pid, out uint session);
}
