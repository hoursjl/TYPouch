using TYSearch.App.Config;
using TYSearch.Web;

namespace TYSearch.App.Search;

// Maps persisted EngineEntry DTOs to the TYSearch.Web domain model and back.
internal static class WebEngineMapper
{
    public static SearchEngine ToModel(EngineEntry entry) => new()
    {
        Id = entry.Id,
        Name = entry.Name,
        UrlTemplate = entry.UrlTemplate,
        IconPath = entry.IconPath,
        Enabled = entry.Enabled,
        IsBuiltIn = entry.Builtin,
        ShortcutIndex = entry.Shortcut
    };

    public static EngineEntry ToEntry(SearchEngine engine) => new()
    {
        Id = engine.Id,
        Name = engine.Name,
        UrlTemplate = engine.UrlTemplate,
        IconPath = engine.IconPath,
        Enabled = engine.Enabled,
        Builtin = engine.IsBuiltIn,
        Shortcut = engine.ShortcutIndex
    };

    public static EngineRegistry BuildRegistry(WebConfig config)
    {
        var engines = config.Engines is { Count: > 0 }
            ? config.Engines.Select(ToModel).ToList()
            : EngineRegistry.CreateBuiltIn().ToList();
        return new EngineRegistry(engines);
    }

    // First-run seeding so config.json always carries the three built-in engines.
    public static void SeedDefaultsIfMissing(WebConfig config)
    {
        if (config.Engines is null || config.Engines.Count == 0)
        {
            config.Engines = EngineRegistry.CreateBuiltIn().Select(ToEntry).ToList();
        }
    }
}
