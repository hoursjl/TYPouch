using System.IO;

namespace TYPouch.App.Config;

// Portable builds keep all writable state beside the application, under data/.
public sealed class AppPaths
{
    public static AppPaths Current { get; } = new();
    public bool IsPortable { get; }
    public string ConfigDirectory { get; }
    public string DataDirectory { get; }
    public string SkinsDirectory => Path.Combine(ConfigDirectory, "skins");
    public string ModelsDirectory => Path.Combine(DataDirectory, "models");
    public string LogsDirectory => Path.Combine(DataDirectory, "logs");

    public AppPaths(string? applicationDirectory = null, string? roamingDirectory = null, string? localDirectory = null)
    {
        var application = Path.GetFullPath(applicationDirectory ?? AppContext.BaseDirectory);
        IsPortable = File.Exists(Path.Combine(application, "portable.marker"));
        ConfigDirectory = IsPortable ? Path.Combine(application, "data") : DataRoot(
            roamingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        DataDirectory = IsPortable ? ConfigDirectory : DataRoot(
            localDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    }

    private static string DataRoot(string parent)
    {
        var current = Path.Combine(parent, "TYPouch");
        var legacy = Path.Combine(parent, "TYsearch");
        // Reuse an existing store in place so an upgrade or rollback keeps all user data.
        return Directory.Exists(current) || !Directory.Exists(legacy) ? current : legacy;
    }
}
