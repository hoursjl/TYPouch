namespace TYSearch.Web;

// Holds the ordered engine table and resolves the default engine, Ctrl+1..9
// shortcuts and the currently enabled subset.
public sealed class EngineRegistry
{
    public const int MaxShortcut = 9;

    private readonly List<SearchEngine> _engines;

    public EngineRegistry(IEnumerable<SearchEngine> engines)
    {
        _engines = engines.ToList();
    }

    public IReadOnlyList<SearchEngine> Engines => _engines;

    public IReadOnlyList<SearchEngine> EnabledEngines =>
        _engines.Where(e => e.Enabled).ToList();

    public SearchEngine? DefaultEngine => EnabledEngines.FirstOrDefault();

    // Resolves a Ctrl+1..9 shortcut against the enabled, ordered subset.
    public SearchEngine? ByShortcut(int oneBasedIndex)
    {
        if (oneBasedIndex < 1 || oneBasedIndex > MaxShortcut)
        {
            return null;
        }
        var enabled = EnabledEngines;
        return oneBasedIndex <= enabled.Count ? enabled[oneBasedIndex - 1] : null;
    }

    public static IReadOnlyList<SearchEngine> CreateBuiltIn() => new List<SearchEngine>
    {
        new()
        {
            Id = "bing",
            Name = "必应",
            UrlTemplate = "https://cn.bing.com/search?q={q}",
            Enabled = true,
            IsBuiltIn = true,
            ShortcutIndex = 1
        },
        new()
        {
            Id = "google",
            Name = "Google",
            UrlTemplate = "https://www.google.com/search?q={q}",
            Enabled = true,
            IsBuiltIn = true,
            ShortcutIndex = 2
        },
        new()
        {
            Id = "baidu",
            Name = "百度",
            UrlTemplate = "https://www.baidu.com/s?wd={q}",
            Enabled = true,
            IsBuiltIn = true,
            ShortcutIndex = 3
        }
    };
}
