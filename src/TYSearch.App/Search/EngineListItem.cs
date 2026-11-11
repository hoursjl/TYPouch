using TYSearch.Web;
using System.Windows.Media;

namespace TYSearch.App.Search;

// Wraps a SearchEngine for the web-mode engine list, exposing the keyboard
// shortcut label the XAML binds to.
internal sealed record EngineListItem(SearchEngine Engine)
{
    public string Name => Engine.Name;
    public string UrlTemplate => Engine.UrlTemplate;
    public ImageSource Icon => SearchEngineIconProvider.Get(Engine);

    public string ShortcutLabel =>
        Engine.ShortcutIndex is >= 1 and <= EngineRegistry.MaxShortcut
            ? $"Ctrl+{Engine.ShortcutIndex}"
            : string.Empty;
}
