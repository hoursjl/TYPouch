using System.Text.Json;
using System.Text.Json.Serialization;

namespace TYPouch.App.Config;

// M0 subset of the design document section 6.2 / 10 schema.
// Unknown future nodes are preserved through ExtensionData so milestone
// configs never erase fields written by a newer build.
public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public bool AutoStart { get; set; } = true;
    public bool DetailedLogging { get; set; }
    public HotkeyConfig Hotkey { get; set; } = new();
    public WindowConfig Window { get; set; } = new();
    public BehaviorConfig Behavior { get; set; } = new();
    public AppearanceConfig Appearance { get; set; } = new();
    public WebConfig Web { get; set; } = new();
    public CommandsConfig Commands { get; set; } = new();
    public TranslationConfig Translation { get; set; } = new();
    public ScreenshotConfig Screenshot { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public static AppConfig CreateDefault() => new();
}

public sealed class HotkeyConfig
{
    public SummonConfig Summon { get; set; } = new();
    public SearchToggleConfig SearchToggle { get; set; } = new();
    public object? Fallback { get; set; }
}

public sealed class SearchToggleConfig
{
    public bool Enabled { get; set; }
    public bool Ctrl { get; set; } = true;
    public bool Alt { get; set; } = true;
    public bool Shift { get; set; }
    public bool Win { get; set; }
    public int VirtualKey { get; set; } = 0x20;

    // Win32 MOD_ALT, MOD_CONTROL, MOD_SHIFT and MOD_WIN.
    internal uint ModifierMask => (Alt ? 1u : 0) | (Ctrl ? 2u : 0) | (Shift ? 4u : 0) | (Win ? 8u : 0);

    internal string? Validate(TranslationConfig translation)
    {
        if (!Enabled) return null;
        if (ModifierMask == 0 || (VirtualKey != 0x20 && VirtualKey is not (>= 'A' and <= 'Z')))
            return "搜索栏快捷键须包含修饰键和 A–Z 字母或空格。";
        if (translation.SelectionHotkeyEnabled && translation.SelectionVirtualKey == VirtualKey
            && GetModifierMask(translation.SelectionModifiers) == ModifierMask)
            return "搜索栏快捷键与选区翻译快捷键重复，请更换其中一个。";
        return null;
    }

    internal static uint GetModifierMask(IEnumerable<string>? modifiers)
    {
        uint mask = 0;
        foreach (var modifier in modifiers ?? Enumerable.Empty<string>())
            mask |= modifier switch { "Alt" => 1u, "Ctrl" => 2u, "Shift" => 4u, "Win" => 8u, _ => 0u };
        return mask;
    }
}

public sealed class SummonConfig
{
    public string Kind { get; set; } = "doubleTap";
    public int VirtualKey { get; set; } = 17; // VK_CONTROL
    public int MaxIntervalMs { get; set; } = 400;
}

public sealed class WindowConfig
{
    // Keep an empty search invocation compact; LAN mode applies its own minimum height.
    public double Width { get; set; } = 560;
    public double Height { get; set; } = 360;
    public double TopPercent { get; set; } = 0.18;
    public double Opacity { get; set; } = 0.98;
    public bool AlwaysOnTop { get; set; } = true;
}

public sealed class BehaviorConfig
{
    public bool RandomPhrases { get; set; } = true;
    public bool CloseOnFocusLoss { get; set; } = true;
    public bool HideOnEscape { get; set; } = true;
}

public sealed class AppearanceConfig
{
    public string CurrentSkin { get; set; } = "fresh";
    public bool FollowSystemDarkMode { get; set; }
    public string? UserSkinDir { get; set; }
}

public sealed class WebConfig
{
    // Only "systemBrowser" is supported in phase 1; WebView2 preview is phase 2.
    public string OpenWith { get; set; } = "systemBrowser";
    public bool SuggestEnabled { get; set; }
    public List<EngineEntry> Engines { get; set; } = new();
}

public sealed class EngineEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string UrlTemplate { get; set; } = "";
    public string? IconPath { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Builtin { get; set; }
    public int Shortcut { get; set; }
}

public sealed class CommandsConfig
{
    public bool ExecuteOnUniqueMatch { get; set; }
    public List<string> ConfirmDangerous { get; set; } = new() { "sleep", "restart", "shutdown" };
    public List<CommandEntry> UserCommands { get; set; } = new();
}

public sealed class CommandEntry
{
    public string Keyword { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Kind { get; set; } = "Executable";
    public string? Target { get; set; }
    public string? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? IconPath { get; set; }
    public bool Enabled { get; set; } = true;
    public string WindowStyle { get; set; } = "Normal";
    public bool RequireElevation { get; set; }
    public List<string> Aliases { get; set; } = new();
    public string? Action { get; set; }
}

public sealed class TranslationConfig
{
    public string TriggerWord { get; set; } = "fy";
    public bool SelectionHotkeyEnabled { get; set; } = true;
    public List<string> SelectionModifiers { get; set; } = new() { "Ctrl", "Shift" };
    public int SelectionVirtualKey { get; set; } = 68; // VK_D
}
