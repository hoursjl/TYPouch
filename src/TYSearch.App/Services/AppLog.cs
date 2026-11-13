using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace TYSearch.App.Services;

public enum AppLogLevel { Information, Warning, Error }
public enum AppLogEvent
{
    ApplicationStarted, ApplicationStopped, ConfigurationLoaded, ConfigurationSaved,
    ConfigurationFailed, SkinApplied, SkinFallback, AutoStartChanged, AutoStartFailed, UnhandledError,
    HotkeyFailed, ModelInstalled, ModelFailed, TranslationCompleted, TranslationFailed, IndexReady, IndexFailed,
    LanDragEnter, LanDragDrop, LanDragError, SearchActivationFailed
}

// Fixed events and numeric error codes prevent accidental query, translation or key logging.
public sealed class AppLog
{
    private static readonly object WriteLock = new();
    private static readonly UTF8Encoding Utf8 = new(false);
    public string LogDirectory { get; }
    public int MaxFileBytes { get; }
    public int MaxFiles { get; }

    public AppLog(string? logDirectory = null, int maxFileBytes = 262144, int maxFiles = 4)
    {
        if (maxFileBytes is < 1024 or > 10485760) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        if (maxFiles is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(maxFiles));
        LogDirectory = Path.GetFullPath(logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TYsearch", "logs"));
        MaxFileBytes = maxFileBytes;
        MaxFiles = maxFiles;
    }

    public bool TryWrite(AppLogEvent eventId, AppLogLevel level = AppLogLevel.Information, int? errorCode = null, long? elapsedMilliseconds = null, int? detailCode = null)
    {
        if (!Enum.IsDefined(eventId) || !Enum.IsDefined(level)) return false;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.UtcNow:O} {level} {eventId}{(errorCode.HasValue ? $" code=0x{errorCode.Value:X8}" : "")}{(detailCode.HasValue ? $" detail=0x{detailCode.Value:X8}" : "")}{(elapsedMilliseconds.HasValue ? $" elapsedMs={Math.Clamp(elapsedMilliseconds.Value, 0, 86400000)}" : "")}\n");
        lock (WriteLock)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                // Enforce new limits even when an earlier run retained more or larger logs.
                foreach (var old in Directory.EnumerateFiles(LogDirectory, "app.*.log"))
                {
                    var suffix = Path.GetFileNameWithoutExtension(old)[4..];
                    if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                        (index >= MaxFiles || new FileInfo(old).Length > MaxFileBytes)) File.Delete(old);
                }
                var path = FilePath(0);
                if (File.Exists(path) && new FileInfo(path).Length > MaxFileBytes) File.Delete(path);
                if (File.Exists(path) && new FileInfo(path).Length + Utf8.GetByteCount(line) > MaxFileBytes)
                {
                    File.Delete(FilePath(MaxFiles - 1));
                    for (var i = MaxFiles - 2; i >= 0; i--)
                        if (File.Exists(FilePath(i))) File.Move(FilePath(i), FilePath(i + 1), true);
                }
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                var bytes = Utf8.GetBytes(line);
                stream.Write(bytes);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return false; }
        }
    }

    private string FilePath(int index) => Path.Combine(LogDirectory, index == 0 ? "app.log" : $"app.{index}.log");
}
