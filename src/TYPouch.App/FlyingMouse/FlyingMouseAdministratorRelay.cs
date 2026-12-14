using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed class FlyingMouseAdministratorRelay(NamedPipeClientStream pipe, Guid challenge) : IDisposable
{
    private const string SettingsRoot = @"SOFTWARE\TYPouch\FlyingMouseInput";
    internal Guid Challenge { get; } = challenge;
    internal bool Ready { get; private set; }

    internal static string InstalledPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "TYPouch Input Host", "TYPouch.InputHost.exe");
    internal static string CurrentUserSid
    {
        get { using var identity = WindowsIdentity.GetCurrent(); return identity.User?.Value ?? ""; }
    }
    internal static string? AuthorizedHost(string receiver)
    {
        using var settings = Registry.LocalMachine.OpenSubKey($@"{SettingsRoot}\{CurrentUserSid}");
        return settings?.GetValue("Receiver") as string == receiver ? settings.GetValue("Host") as string : null;
    }

    internal static FlyingMouseAdministratorRelay? Connect(string receiver, string host, out Exception? failure)
    {
        failure = null;
        if (AuthorizedHost(receiver) != host) return null;
        using var process = Process.GetCurrentProcess();
        string path = $@"\\.\pipe\TYPouch.FlyingMouse.InputHost.v1.{CurrentUserSid}.{process.SessionId}";
        // Request only data access. Generic write also grants creation of server instances.
        const uint dataAccess = 0x00100003;
        const uint asynchronousAnonymous = 0x40100000;
        var handle = CreateFile(path, dataAccess, 0, IntPtr.Zero, 3, asynchronousAnonymous, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            failure = new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the administrator input pipe.");
            handle.Dispose();
            return null;
        }
        if (!IsInstalledServer(handle))
        {
            failure = new UnauthorizedAccessException("The administrator input pipe server could not be verified.");
            handle.Dispose();
            return null;
        }
        NamedPipeClientStream? channel = null;
        try
        {
            channel = new NamedPipeClientStream(PipeDirection.InOut, true, true, handle);
            using var deadline = new CancellationTokenSource(120);
            var challenge = AdministratorInputTransport.ReadChallengeAsync(channel, deadline.Token).GetAwaiter().GetResult();
            return new(channel, challenge);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            failure = error;
            if (channel is null) handle.Dispose();
            else channel.Dispose();
            return null;
        }
    }

    internal void Deliver(AdministratorInputProof proof, bool apply)
    {
        if (proof.Challenge != Challenge) throw new InvalidDataException("The administrator input proof used another challenge.");
        using var deadline = new CancellationTokenSource(120);
        AdministratorInputTransport.DeliverAsync(pipe, proof, apply, deadline.Token).GetAwaiter().GetResult();
        Ready = true;
    }

    public void Dispose()
    {
        Ready = false;
        pipe.Dispose();
    }
    private static bool IsInstalledServer(SafePipeHandle pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe, out uint pid)) return false;
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return false;
        var path = new StringBuilder(1024);
        int length = path.Capacity;
        string worker = Path.Combine(Path.GetDirectoryName(InstalledPath)!, "TYPouch.FlyingMouse.InputHost.exe");
        return QueryFullProcessImageName(process, 0, path, ref length) &&
            string.Equals(path.ToString(), worker, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
}
