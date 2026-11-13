using System.Collections.ObjectModel;
using System.Text.Json;
using TYSearch.App.Commands;
using TYSearch.App.Config;
using TYSearch.App.Search;
using TYSearch.Commands;
using TYSearch.Web;

namespace TYSearch.App.Settings;

// Owns an isolated draft; callers receive another clone at the save boundary.
internal sealed class SettingsDraft
{
    public AppConfig Config { get; }
    public ObservableCollection<EngineEntry> Engines { get; }
    public ObservableCollection<CommandEntry> Commands { get; }

    public SettingsDraft(AppConfig source)
    {
        Config = Clone(source);
        Config.Hotkey ??= new();
        Config.Hotkey.Summon ??= new();
        Config.Hotkey.SearchToggle ??= new();
        Config.Window ??= new();
        Config.Behavior ??= new();
        Config.Appearance ??= new();
        Config.Web ??= new();
        Config.Commands ??= new();
        Config.Translation ??= new();
        Config.Screenshot ??= new();
        WebEngineMapper.SeedDefaultsIfMissing(Config.Web);
        Config.Commands.UserCommands ??= new();
        Engines = new(Config.Web.Engines);
        Commands = new(Config.Commands.UserCommands);
    }

    public static T Clone<T>(T source) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(source))!;

    public string? ValidateEngine(EngineEntry entry, EngineEntry? self = null)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) return "请输入引擎名称。";
        if (string.IsNullOrWhiteSpace(entry.Id)) return "引擎 ID 不能为空。";
        if (Engines.Any(e => !ReferenceEquals(e, self) && string.Equals(e.Id, entry.Id, StringComparison.OrdinalIgnoreCase)))
            return "引擎 ID 已存在。";
        return UrlTemplate.Validate(entry.UrlTemplate).Ok ? null : "URL 必须为 http / https，并包含 {q} 或 %s 占位符。";
    }

    public string? ValidateCommand(CommandEntry entry, CommandEntry? self = null)
    {
        if (string.IsNullOrWhiteSpace(entry.DisplayName)) return "请输入指令名称。";
        if (!Enum.TryParse<CommandKind>(entry.Kind, true, out var kind) || !Enum.IsDefined(kind)) return "请选择有效的指令类型。";
        if (!Enum.TryParse<RunWindowStyle>(entry.WindowStyle, true, out var style) || !Enum.IsDefined(style)) return "请选择有效的窗口样式。";
        // Disabled entries also reserve their words, so enabling later cannot change routing.
        var existing = Commands.Where(c => !ReferenceEquals(c, self))
            .Select(c => CommandConfigMapper.ToModel(c) with { Enabled = true }).ToList();
        var words = new[] { entry.Keyword }.Concat(entry.Aliases ?? new()).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var word in words)
        {
            var result = CommandRegistry.ValidateKeyword(word, existing, null);
            if (!result.Ok) return $"“{word}”：{result.Error}";
            if (!seen.Add(word)) return "关键字和别名不能重复。";
            if (word.Equals(Config.Translation.TriggerWord, StringComparison.OrdinalIgnoreCase))
                return $"“{word}”与翻译前缀冲突。";
        }
        if (kind == CommandKind.Special)
        {
            if (!Enum.TryParse<SpecialAction>(entry.Action, true, out var action) || !Enum.IsDefined(action)) return "请选择系统动作。";
        }
        else if (string.IsNullOrWhiteSpace(entry.Target)) return "请输入目标。";
        else if (kind == CommandKind.Uri && (!Uri.TryCreate(entry.Target, UriKind.Absolute, out var uri) || uri.IsFile))
            return "请输入完整的网址或协议 URI（例如 https:// 或 ms-settings:）。";
        return null;
    }

    public string? Validate()
    {
        if (Config.Hotkey.Summon.MaxIntervalMs is < 250 or > 600) return "常规：双击 Ctrl 间隔须为 250–600 毫秒。";
        if (Config.Hotkey.SearchToggle.Validate(Config.Translation) is { } shortcutError) return shortcutError;
        if (Config.Screenshot.Validate(Config.Hotkey.SearchToggle, Config.Translation) is { } screenshotError) return screenshotError;
        if (!double.IsFinite(Config.Window.Opacity) || Config.Window.Opacity is < .5 or > 1) return "常规：透明度须为 50%–100%。";
        if (!double.IsFinite(Config.Window.TopPercent) || Config.Window.TopPercent is < 0 or > .9) return "常规：窗口顶部位置须为 0%–90%。";
        if (!double.IsFinite(Config.Window.Width) || !double.IsFinite(Config.Window.Height) || Config.Window.Width < 400 || Config.Window.Height < 240)
            return "常规：搜索窗口宽度至少 400，高度至少 240。";
        foreach (var engine in Engines)
            if (ValidateEngine(engine, engine) is { } error) return $"引擎“{engine.Name}”：{error}";
        if (new EngineRegistry(Engines.Select(WebEngineMapper.ToModel)).DefaultEngine is null) return "搜索引擎：至少保留一个启用的引擎。";
        var prefix = Config.Translation.TriggerWord;
        var prefixCheck = CommandRegistry.ValidateKeyword(prefix, Array.Empty<AppCommand>(), null);
        if (!prefixCheck.Ok) return $"翻译前缀：{prefixCheck.Error}";
        foreach (var command in Commands)
            if (ValidateCommand(command, command) is { } error) return $"指令“{command.DisplayName}”：{error}";
        if (Config.Translation.SelectionHotkeyEnabled && (Config.Translation.SelectionVirtualKey is < 65 or > 90
            || Config.Translation.SelectionModifiers is not { Count: > 0 }
            || Config.Translation.SelectionModifiers.Any(m => m is not ("Ctrl" or "Alt" or "Shift" or "Win"))))
            return "翻译：选区热键须包含修饰键和 A–Z 字母。";
        return null;
    }

    public AppConfig Snapshot()
    {
        Config.Web.Engines = Engines.ToList();
        var shortcut = 0;
        foreach (var engine in Config.Web.Engines) engine.Shortcut = engine.Enabled && shortcut < 9 ? ++shortcut : 0;
        Config.Commands.UserCommands = Commands.ToList();
        return Clone(Config);
    }
}

