using System.IO;
using System.Text.Json;
using TYSearch.App.Search;

namespace TYSearch.App.Config;

// Persist atomically; offline translation never stores online credentials.
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    public string ConfigDir { get; }
    public string ConfigPath { get; }
    public bool UsedDefaults { get; private set; }
    public ConfigStore(string? directory = null)
    {
        ConfigDir = Path.GetFullPath(directory ?? AppPaths.Current.ConfigDirectory);
        ConfigPath = Path.Combine(ConfigDir, "config.json");
    }
    public AppConfig Load()
    {
        UsedDefaults = false;
        try
        {
            if (!File.Exists(ConfigPath))
            {
                var defaults = AppConfig.CreateDefault();
                defaults.AutoStart = false;
                Save(defaults);
                return defaults;
            }
            var json = File.ReadAllText(ConfigPath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions)
                ?? throw new JsonException("Configuration root must be an object.");
            // Existing capture users retain manual capture and their separate hotkey choice.
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("screenshot", out var screenshot)
                && screenshot.ValueKind == JsonValueKind.Object
                && !screenshot.TryGetProperty("featureEnabled", out _))
                config.Screenshot.FeatureEnabled = true;
            UsedDefaults = Normalize(config);
            return config;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            UsedDefaults = true;
            var defaults = AppConfig.CreateDefault();
            defaults.AutoStart = false;
            Normalize(defaults);
            return defaults;
        }
    }
    public void Save(AppConfig config)
    {
        Normalize(config);
        var copy = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(config, JsonOptions), JsonOptions)!;
        Directory.CreateDirectory(ConfigDir);
        var temporary = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(copy, JsonOptions));
            if (File.Exists(ConfigPath)) File.Replace(temporary, ConfigPath, null);
            else File.Move(temporary, ConfigPath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static bool Normalize(AppConfig config)
    {
        config.Hotkey ??= new(); config.Hotkey.Summon ??= new();
        config.Hotkey.SearchToggle ??= new();
        config.Screenshot ??= new();
        if (config.Screenshot.OcrEngine is not ("rapid" or "wx")) config.Screenshot.OcrEngine = "rapid";
        config.Window ??= new(); config.Behavior ??= new(); config.Appearance ??= new();
        config.Commands ??= new(); config.Commands.UserCommands ??= new(); config.Commands.ConfirmDangerous ??= new();
        config.Translation ??= new(); config.Translation.SelectionModifiers ??= new() { "Ctrl", "Shift" };
        config.Hotkey.Summon.MaxIntervalMs = Math.Clamp(config.Hotkey.Summon.MaxIntervalMs, 250, 600);
        config.Window.Width = Clamp(config.Window.Width, 560, 1400, 560);
        config.Window.Height = Clamp(config.Window.Height, 360, 1000, 360);
        config.Window.Opacity = Clamp(config.Window.Opacity, 0.5, 1, 0.98);
        config.Window.TopPercent = Clamp(config.Window.TopPercent, 0, 0.9, 0.18);
        if (string.IsNullOrWhiteSpace(config.Translation.TriggerWord) || config.Translation.TriggerWord.Any(char.IsWhiteSpace)) config.Translation.TriggerWord = "fy";
        if (string.IsNullOrWhiteSpace(config.Appearance.CurrentSkin)) config.Appearance.CurrentSkin = "fresh";
        config.Web ??= new(); config.Web.OpenWith = "systemBrowser";
        WebEngineMapper.SeedDefaultsIfMissing(config.Web);
        return NormalizeSkinDirectory(config.Appearance);
    }
    // Repair only the invalid skin root; preserve unrelated user preferences.
    private static bool NormalizeSkinDirectory(AppearanceConfig appearance)
    {
        if (appearance.UserSkinDir is null) return false;
        try
        {
            if (string.IsNullOrWhiteSpace(appearance.UserSkinDir))
                throw new ArgumentException("Skin directory is empty.");
            var directory = Path.GetFullPath(appearance.UserSkinDir);
            // GetFullPath does not reject every invalid directory component.
            var relative = directory[Path.GetPathRoot(directory)!.Length..];
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new NotSupportedException("Skin directory contains an invalid component.");
            appearance.UserSkinDir = directory;
            return false;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            appearance.UserSkinDir = null;
            appearance.CurrentSkin = "fresh";
            return true;
        }
    }

    private static double Clamp(double value, double min, double max, double fallback) => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
