using System.Text.RegularExpressions;

namespace TYSearch.Commands;

// In-memory command table. The table is small (< 200 entries) so the full set
// is loaded at startup and indexed in a case-insensitive dictionary for O(1) lookup.
public sealed class CommandRegistry
{
    private static readonly Regex KeywordPattern = new("^[A-Za-z0-9_]{1,32}$", RegexOptions.Compiled);

    private readonly Dictionary<string, AppCommand> _byWord =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AppCommand> _commands;

    public CommandRegistry(IEnumerable<AppCommand> commands)
    {
        _commands = commands.ToList();
        foreach (var command in _commands.Where(c => c.Enabled))
        {
            Index(command.Keyword, command);
            foreach (var alias in command.Aliases)
            {
                Index(alias, command);
            }
        }
    }

    private void Index(string word, AppCommand command)
    {
        // First registration wins; duplicates are reported separately through validation.
        _byWord.TryAdd(word, command);
    }

    public IReadOnlyList<AppCommand> Commands => _commands;

    public IReadOnlyCollection<string> Keywords => _byWord.Keys;

    public AppCommand? Match(string keyword) =>
        keyword is not null && _byWord.TryGetValue(keyword, out var command) ? command : null;

    public bool IsDangerous(AppCommand command) =>
        BuiltInCommands.DangerousKeywords.Contains(command.Keyword)
        || command.Kind == CommandKind.Special && command.Action is
            SpecialAction.Sleep or SpecialAction.Shutdown or SpecialAction.Restart;

    // Splits raw input into the first token and the remaining argument text.
    public static (string Keyword, string Args) SplitFirstToken(string input)
    {
        var trimmed = input.Trim();
        var space = trimmed.IndexOf(' ');
        return space < 0
            ? (trimmed, string.Empty)
            : (trimmed[..space], trimmed[(space + 1)..].Trim());
    }

    // 9.4 keyword rules: 1-32 chars, letters/digits/underscore, globally unique and
    // not colliding with a built-in word.
    public static (bool Ok, string? Error) ValidateKeyword(
        string keyword, IEnumerable<AppCommand> existing, AppCommand? self)
    {
        if (string.IsNullOrWhiteSpace(keyword) || !KeywordPattern.IsMatch(keyword))
        {
            return (false, "关键字只能包含 1-32 位字母、数字或下划线。");
        }

        var builtInWords = BuiltInCommands.Create()
            .SelectMany(c => new[] { c.Keyword }.Concat(c.Aliases))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (builtInWords.Contains(keyword))
        {
            return (false, "关键字与内置指令冲突。");
        }

        var clash = existing.FirstOrDefault(c =>
            !ReferenceEquals(c, self)
            && c.Enabled
            && (c.Keyword.Equals(keyword, StringComparison.OrdinalIgnoreCase)
                || c.Aliases.Any(a => a.Equals(keyword, StringComparison.OrdinalIgnoreCase))));
        return clash is null ? (true, null) : (false, "关键字必须全局唯一。");
    }

    public static CommandRegistry Build(IEnumerable<AppCommand> userCommands)
    {
        var all = BuiltInCommands.Create().Concat(userCommands).ToList();
        return new CommandRegistry(all);
    }
}
