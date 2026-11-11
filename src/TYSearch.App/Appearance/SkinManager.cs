using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace TYSearch.App.Appearance;

public sealed record SkinLoadResult(string SkinId, ResourceDictionary Resources, bool UsedFallback, string? ErrorCode);

// Custom skins contain data only; only fixed, compiled theme dictionaries are loaded.
public sealed class SkinManager : IDisposable
{
    private const int MaxSkinBytes = 65536;
    private static readonly IReadOnlyDictionary<string, string> Themes = new Dictionary<string, string>
    {
        ["fresh"] = "Fresh", ["dark"] = "Dark", ["gray"] = "Gray", ["eye"] = "Eye"
    };
    private static readonly IReadOnlyDictionary<string, string> ColorKeys = new Dictionary<string, string>
    {
        ["window.background"] = "WindowBackgroundBrush", ["window.border"] = "WindowBorderBrush",
        ["searchbox.background"] = "SearchBoxBackgroundBrush", ["searchbox.border"] = "SearchBoxBorderBrush",
        ["searchbox.borderFocused"] = "SearchBoxBorderFocusedBrush", ["searchbox.text"] = "SearchBoxTextBrush",
        ["searchbox.placeholder"] = "PlaceholderBrush", ["accent"] = "AccentBrush",
        ["modeTab.activeText"] = "ModeTabActiveTextBrush", ["modeTab.inactiveText"] = "ModeTabInactiveTextBrush",
        ["result.background"] = "ResultBackgroundBrush", ["result.hover"] = "ResultHoverBrush",
        ["result.selected"] = "ResultSelectedBrush", ["result.title"] = "ResultTitleBrush",
        ["result.path"] = "ResultPathBrush", ["result.meta"] = "ResultMetaBrush",
        ["result.keywordHighlight"] = "KeywordHighlightBrush", ["statusbar.background"] = "StatusBarBackgroundBrush",
        ["statusbar.text"] = "StatusBarTextBrush", ["scrollbar.thumb"] = "ScrollbarThumbBrush"
    };
    public static IReadOnlyList<string> BuiltInIds { get; } = Array.AsReadOnly(Themes.Keys.ToArray());
    public static IReadOnlyList<string> ColorTokens { get; } = Array.AsReadOnly(ColorKeys.Keys.ToArray());

    private readonly Application _application;
    private readonly Func<bool> _systemDarkMode;
    private readonly bool _listening;
    private ResourceDictionary? _active;
    private bool _followSystem;
    private bool _disposed;
    public string UserSkinDirectory { get; }
    public string CurrentSkinId { get; private set; } = "fresh";
    public event Action<SkinLoadResult>? SkinChanged;

    public SkinManager(Application application, string? userSkinDirectory = null,
        Func<bool>? systemDarkMode = null, bool listenToSystemChanges = true)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _application.Dispatcher.VerifyAccess();
        UserSkinDirectory = Path.GetFullPath(userSkinDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TYsearch", "skins"));
        _systemDarkMode = systemDarkMode ?? ReadWindowsDarkMode;
        if (listenToSystemChanges)
        {
            SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
            _listening = true;
        }
    }

    // Call on the UI thread; the caller owns persistence and status-bar messaging.
    public SkinLoadResult Apply(string? skinId, bool followSystemDarkMode = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _application.Dispatcher.VerifyAccess();
        _followSystem = followSystemDarkMode;
        var result = Load(followSystemDarkMode ? (_systemDarkMode() ? "dark" : "fresh") : skinId);
        var dictionaries = _application.Resources.MergedDictionaries;
        if (_active is not null) dictionaries.Remove(_active);
        // Replace the startup theme as well, without touching unrelated dictionaries.
        foreach (var old in dictionaries.Where(IsBuiltInDictionary).ToArray()) dictionaries.Remove(old);
        dictionaries.Add(result.Resources);
        _active = result.Resources;
        CurrentSkinId = result.SkinId;
        SkinChanged?.Invoke(result);
        return result;
    }

    public void RefreshSystemTheme()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _application.Dispatcher.VerifyAccess();
        if (_followSystem) Apply(CurrentSkinId, true);
    }

    public SkinLoadResult Load(string? skinId)
    {
        if (skinId is not null && Themes.ContainsKey(skinId)) return BuiltIn(skinId);
        if (!IsCustomId(skinId)) return Fallback("invalid_skin_id");
        try
        {
            using var stream = File.OpenRead(Path.Combine(UserSkinDirectory, skinId!, "skin.json"));
            if (stream.Length > MaxSkinBytes) return Fallback("skin_too_large");
            // Bound the read even if another process grows the file after opening it.
            var bytes = new byte[MaxSkinBytes + 1];
            int count = 0, read;
            while (count < bytes.Length && (read = stream.Read(bytes, count, bytes.Length - count)) > 0) count += read;
            if (count > MaxSkinBytes) return Fallback("skin_too_large");
            var json = new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('\uFEFF');
            return ParseCustomSkin(json, skinId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
                                   or ArgumentException or DecoderFallbackException)
        {
            return Fallback("skin_unreadable");
        }
    }

    public static SkinLoadResult ParseCustomSkin(string json, string? expectedId = null)
    {
        if (json is null || json.Length > MaxSkinBytes || Encoding.UTF8.GetByteCount(json) > MaxSkinBytes)
            return Fallback("skin_too_large");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            ValidateKeys(root, "id", "name", "version", "isDark", "colors", "metrics", "fonts", "images");
            var id = root.GetProperty("id").GetString();
            Require(IsCustomId(id) && (expectedId is null || expectedId == id), "invalid_skin_id");
            if (root.TryGetProperty("version", out var version)) Require(version.GetInt32() == 1, "invalid_version");
            if (root.TryGetProperty("name", out var name)) Require(name.ValueKind == JsonValueKind.String && name.GetString()!.Length is > 0 and <= 128, "invalid_name");
            if (root.TryGetProperty("isDark", out var isDark)) _ = isDark.GetBoolean();
            var colors = root.GetProperty("colors");
            ValidateKeys(colors, ColorKeys.Keys.Append("window.opacity").ToArray());
            var resources = BuiltIn("fresh").Resources;
            foreach (var (token, key) in ColorKeys)
            {
                Require(colors.TryGetProperty(token, out var value), "missing_color:" + token);
                var color = value.GetString();
                Require(color is not null && Regex.IsMatch(color, "\\A#(?:[0-9a-fA-F]{6}|[0-9a-fA-F]{8})\\z"), "invalid_color:" + token);
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color!));
                brush.Freeze(); resources[key] = brush;
            }
            if (colors.TryGetProperty("window.opacity", out var opacity))
                resources["WindowOpacityValue"] = Number(opacity, 0.5, 1, "window.opacity");
            if (root.TryGetProperty("metrics", out var metrics))
            {
                ValidateKeys(metrics, "cornerRadius", "searchBoxRadius", "rowHeight", "windowOpacity");
                SetNumber(metrics, "cornerRadius", "WindowCornerRadius", 0, 32, resources, true);
                SetNumber(metrics, "searchBoxRadius", "SearchBoxCornerRadius", 0, 32, resources, true);
                SetNumber(metrics, "rowHeight", "RowHeightValue", 24, 96, resources);
                SetNumber(metrics, "windowOpacity", "WindowOpacityValue", 0.5, 1, resources);
            }
            if (root.TryGetProperty("fonts", out var fonts))
            {
                ValidateKeys(fonts, "baseSize", "ui", "mono");
                SetNumber(fonts, "baseSize", "BaseFontSize", 9, 24, resources);
                SetFont(fonts, "ui", "UiFontFamily", resources);
                SetFont(fonts, "mono", "MonoFontFamily", resources);
            }
            if (root.TryGetProperty("images", out var images))
            {
                ValidateKeys(images, "window.backgroundImage", "searchbox.backgroundImage", "imageScale9");
                Require(images.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.Null), "images_not_supported");
            }
            return new SkinLoadResult(id!, resources, false, null);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException
                                   or KeyNotFoundException or ArgumentException or OverflowException)
        {
            // Error codes never contain raw JSON, file paths or arbitrary exception text.
            return Fallback(ex is SkinValidationException validation ? validation.Code : "invalid_skin_json");
        }
    }

    public static bool ReadWindowsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed || _application.Dispatcher.HasShutdownStarted) return;
        _application.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed && _followSystem) RefreshSystemTheme();
        }));
    }

    public void Dispose()
    {
        _application.Dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        if (_listening) SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        SkinChanged = null;
    }

    private static bool IsCustomId(string? id) => id is not null &&
        Regex.IsMatch(id, "\\A[a-z][a-z0-9_-]{0,63}\\z") && !Themes.ContainsKey(id);
    private static Uri ThemeUri(string id) => new($"/{typeof(SkinManager).Assembly.GetName().Name};component/Themes/{Themes[id]}.xaml", UriKind.Relative);
    private static SkinLoadResult BuiltIn(string id) => new(id, new ResourceDictionary { Source = ThemeUri(id) }, false, null);
    private static SkinLoadResult Fallback(string error) => BuiltIn("fresh") with { UsedFallback = true, ErrorCode = error };
    private static bool IsBuiltInDictionary(ResourceDictionary dictionary) => Themes.Keys.Any(id =>
        dictionary.Source?.OriginalString == ThemeUri(id).OriginalString ||
        dictionary.Source?.OriginalString == $"Themes/{Themes[id]}.xaml");

    private static void ValidateKeys(JsonElement element, params string[] allowed)
    {
        Require(element.ValueKind == JsonValueKind.Object, "expected_object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            Require(allowed.Contains(property.Name, StringComparer.Ordinal) && seen.Add(property.Name), "unknown_or_duplicate_token");
    }
    private static double Number(JsonElement value, double min, double max, string token)
    {
        var number = value.GetDouble();
        Require(double.IsFinite(number) && number >= min && number <= max, "invalid_metric:" + token);
        return number;
    }
    private static void SetNumber(JsonElement parent, string token, string key, double min, double max,
        ResourceDictionary resources, bool radius = false)
    {
        if (!parent.TryGetProperty(token, out var value)) return;
        var number = Number(value, min, max, token);
        resources[key] = radius ? (object)new CornerRadius(number) : number;
    }
    private static void SetFont(JsonElement parent, string token, string key, ResourceDictionary resources)
    {
        if (!parent.TryGetProperty(token, out var value)) return;
        var family = value.GetString();
        // Family names only: reject URI, file, pack and embedded-font references.
        Require(family is { Length: > 0 and <= 128 } && Regex.IsMatch(family, "\\A[\\p{L}\\p{N} ,_-]+\\z"), "invalid_font");
        resources[key] = new FontFamily(family!);
    }
    private static void Require(bool condition, string code)
    {
        if (!condition) throw new SkinValidationException(code);
    }
    private sealed class SkinValidationException(string code) : FormatException
    {
        public string Code { get; } = code;
    }
}
