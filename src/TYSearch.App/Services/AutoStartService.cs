using System.IO;
using Microsoft.Win32;

namespace TYSearch.App.Services;

// Inject a fake store for tests; constructing the service never writes the registry.
public interface IAutoStartStore
{
    string? Read();
    void Write(string command);
    void Remove();
}

public sealed class AutoStartService
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "TYsearch";
    private readonly IAutoStartStore _store;

    public AutoStartService(IAutoStartStore? store = null) => _store = store ?? new CurrentUserRunStore();

    // Keep the exact value so rollback can restore a previous installation command.
    public string? CaptureCommand() => _store.Read();

    public void RestoreCommand(string? command)
    {
        if (string.IsNullOrEmpty(command)) _store.Remove();
        else _store.Write(command);
    }

    public bool IsEnabled(string? executablePath = null)
    {
        var current = BuildRunCommand(executablePath ?? CurrentExecutable());
        var configured = _store.Read();
        if (string.Equals(configured, current, StringComparison.OrdinalIgnoreCase)) return true;
        if (configured is not { Length: >= 3 } || configured[0] != '"' || configured[^1] != '"') return false;
        try
        {
            // Both apphosts represent one installation; never adopt another directory or arguments.
            var normalized = BuildRunCommand(configured[1..^1]);
            return string.Equals(Path.GetDirectoryName(normalized[1..^1]),
                Path.GetDirectoryName(current[1..^1]), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return false; }
    }

    // Failures propagate so the caller can keep configuration consistent with Windows.
    public void SetEnabled(bool enabled, string? executablePath = null)
    {
        if (!enabled) { _store.Remove(); return; }
        var path = executablePath ?? CurrentExecutable();
        var command = BuildRunCommand(path);
        if (!File.Exists(path)) throw new ArgumentException("The application executable does not exist.", nameof(executablePath));
        _store.Write(command);
    }

    public static string BuildRunCommand(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) ||
            executablePath.Any(c => char.IsControl(c) || c is '"' or '%') ||
            !string.Equals(Path.GetExtension(executablePath), ".exe", StringComparison.OrdinalIgnoreCase) ||
            !(string.Equals(Path.GetFileName(executablePath), "TYPouch.exe", StringComparison.OrdinalIgnoreCase)
              || string.Equals(Path.GetFileName(executablePath), "TYSearch.exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("An absolute TYPouch.exe or legacy TYSearch.exe path is required.", nameof(executablePath));
        // The apphost path is valid for both framework-dependent and self-contained builds.
        return "\"" + Path.GetFullPath(executablePath) + "\"";
    }

    private static string CurrentExecutable() => Environment.ProcessPath ??
        throw new InvalidOperationException("The current executable path is unavailable.");

    private sealed class CurrentUserRunStore : IAutoStartStore
    {
        public string? Read()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        public void Write(string command)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            key.SetValue(ValueName, command, RegistryValueKind.String);
        }
        public void Remove()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            key?.DeleteValue(ValueName, false);
        }
    }
}
