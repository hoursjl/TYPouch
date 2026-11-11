using System.IO;

namespace TYSearch.App.Config;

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
        ConfigDirectory = IsPortable ? Path.Combine(application, "data") : Path.Combine(
            roamingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TYsearch");
        DataDirectory = IsPortable ? ConfigDirectory : Path.Combine(
            localDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TYsearch");
    }
}
