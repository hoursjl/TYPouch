namespace TYSearch.Core.Routing;

public enum InputRoute { Translate, Command, Web, Local }

// Immutable classification of the raw query. Routing order (design 9.5):
// fy translation prefix -> command keyword -> explicit web mode -> local file search.
public sealed record RouteResult(InputRoute Route, string Keyword, string Remainder)
{
    public bool HasRemainder => !string.IsNullOrWhiteSpace(Remainder);
}

public static class InputRouter
{
    public const string DefaultTranslateWord = "fy";

    public static RouteResult Route(
        string query,
        bool webMode,
        IReadOnlyCollection<string> commandKeywords,
        string translateWord = DefaultTranslateWord)
    {
        var trimmed = query.Trim();
        var space = trimmed.IndexOf(' ');
        string first = space < 0 ? trimmed : trimmed[..space];
        string remainder = space < 0 ? string.Empty : trimmed[(space + 1)..].Trim();

        if (first.Equals(translateWord, StringComparison.OrdinalIgnoreCase)
            && remainder.Length > 0)
        {
            return new RouteResult(InputRoute.Translate, first, remainder);
        }

        if (first.Length > 0 && ContainsKeyword(commandKeywords, first))
        {
            return new RouteResult(InputRoute.Command, first, remainder);
        }

        return webMode
            ? new RouteResult(InputRoute.Web, first, remainder)
            : new RouteResult(InputRoute.Local, first, remainder);
    }

    private static bool ContainsKeyword(IReadOnlyCollection<string> keywords, string word)
    {
        foreach (var keyword in keywords)
        {
            if (keyword.Equals(word, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
