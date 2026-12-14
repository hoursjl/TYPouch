using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace TYPouch.FlyingMouse.InputHost;

internal static class InputHostEnrollment
{
    private const int InteractiveToken = 3;
    private const int CreateOrUpdate = 6;
    private const string TaskPrefix = "TYPouch-FlyingMouse-InputHost-";
    private const string ConfigurationMutex = @"Global\TYPouch.FlyingMouse.InputHost.Configuration";
    private const string DisplayName = "TYPouch 飞鼠管理员窗口授权";

    internal static int Run(string[] arguments, SecurityIdentifier user, string registryRoot)
    {
        if (!ProtectedInstallation() || (arguments is not ["--remove-all"] &&
            (arguments.Length < 2 || arguments[1] != user.Value))) return 2;
        using var configuration = new Mutex(true, ConfigurationMutex, out bool started);
        if (!started) return 2;
        try
        {
            string taskName = TaskPrefix + user.Value;
            string registryPath = $@"{registryRoot}\{user.Value}";
            var scheduler = Type.GetTypeFromCLSID(new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD"), throwOnError: true)!;
            dynamic service = Activator.CreateInstance(scheduler)!;
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            if (arguments is ["--remove-all"])
            {
                // Remove the authority first, then let workers discard pending presses before stopping them.
                Registry.LocalMachine.DeleteSubKeyTree(registryRoot, false);
                dynamic tasks = folder.GetTasks(1);
                var owned = new List<string>();
                foreach (object item in tasks)
                {
                    dynamic registeredTask = item;
                    string name = registeredTask.Name;
                    if (name.StartsWith(TaskPrefix + "S-1-", StringComparison.Ordinal)) owned.Add(name);
                }
                DrainInput(owned.Count != 0);
                foreach (string name in owned) RemoveTask(folder, name);
                return 0;
            }
            if (arguments is ["--revoke", _])
            {
                Registry.LocalMachine.DeleteSubKeyTree(registryPath, false);
                RemoveTask(folder, taskName);
                return 0;
            }
            if (arguments is not ["--enroll", _, string host, string encodedKey, string receiver] || encodedKey.Length > 256)
                return 2;
            byte[] key = Convert.FromBase64String(encodedKey);
            using var validation = new AdministratorInputLease(key, host, receiver, Environment.TickCount64);
            if (MessageBox.Show($"允许以下已配对主机操作本机的管理员窗口？\n\n主机指纹\n{host}\n\n本机指纹\n{receiver}\n\n请核对主机指纹。可通过撤销飞鼠配对停止该主机的控制。",
                DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return 3;
            Registry.LocalMachine.DeleteSubKeyTree(registryPath, false);
            RemoveTask(folder, taskName);
            try
            {
                dynamic task = service.NewTask(0);
                task.RegistrationInfo.Description = "TYPouch authorized input receiver for the current Windows user";
                task.Principal.UserId = user.Value;
                task.Principal.LogonType = InteractiveToken;
                task.Principal.RunLevel = 1;
                task.Settings.ExecutionTimeLimit = "PT0S";
                task.Settings.DisallowStartIfOnBatteries = false;
                task.Settings.StopIfGoingOnBatteries = false;
                task.Settings.MultipleInstances = 2;
                dynamic logon = task.Triggers.Create(9);
                logon.UserId = user.Value;
                dynamic action = task.Actions.Create(0);
                action.Path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "TYPouch.InputHost.exe");
                action.Arguments = "--serve";
                action.WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath);
                using (var settings = Registry.LocalMachine.CreateSubKey(registryPath))
                {
                    settings.SetValue("Host", host);
                    settings.SetValue("HostKey", key, RegistryValueKind.Binary);
                    settings.SetValue("Receiver", receiver);
                    settings.SetValue("Enrollment", Guid.NewGuid().ToString("N"));
                }
                dynamic registered = folder.RegisterTaskDefinition(taskName, task, CreateOrUpdate,
                    user.Value, null, InteractiveToken, "D:P(A;;FA;;;SY)(A;;FA;;;BA)");
                registered.Run(null);
                return 0;
            }
            catch
            {
                Registry.LocalMachine.DeleteSubKeyTree(registryPath, false);
                RemoveTask(folder, taskName);
                throw;
            }
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or CryptographicException or FormatException)
        {
            MessageBox.Show($"授权操作未完成（0x{error.HResult:X8}）。", DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    internal static bool ProtectedInstallation()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return Environment.ProcessPath is { } process && process.Equals(Path.Combine(root, "TYPouch Input Host", "TYPouch.FlyingMouse.InputHost.exe"), StringComparison.OrdinalIgnoreCase);
    }


    private static void DrainInput(bool hasTask)
    {
        if (hasTask) Thread.Sleep(AdministratorInputLease.TimeoutMilliseconds + 100);
    }

    private static void RemoveTask(dynamic folder, string taskName)
    {
        dynamic task;
        try { task = folder.GetTask(taskName); }
        // COM interop can map ERROR_FILE_NOT_FOUND to FileNotFoundException.
        catch (Exception error) when (error is (FileNotFoundException or COMException) &&
            error.HResult == unchecked((int)0x80070002)) { return; }
        task.Stop(0);
        folder.DeleteTask(taskName, 0);
    }
}
