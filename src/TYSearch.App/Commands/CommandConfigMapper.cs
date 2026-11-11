using TYSearch.App.Config;
using TYSearch.Commands;

namespace TYSearch.App.Commands;

// Maps persisted CommandEntry DTOs onto the TYSearch.Commands domain model.
internal static class CommandConfigMapper
{
    public static AppCommand ToModel(CommandEntry entry)
    {
        Enum.TryParse<CommandKind>(entry.Kind, ignoreCase: true, out var kind);
        Enum.TryParse<RunWindowStyle>(entry.WindowStyle, ignoreCase: true, out var style);
        SpecialAction? action = Enum.TryParse<SpecialAction>(entry.Action, ignoreCase: true, out var a)
            ? a
            : null;

        return new AppCommand
        {
            Keyword = entry.Keyword,
            DisplayName = entry.DisplayName,
            Kind = kind,
            Target = entry.Target,
            Arguments = entry.Arguments,
            WorkingDirectory = entry.WorkingDirectory,
            IconPath = entry.IconPath,
            Enabled = entry.Enabled,
            IsBuiltIn = false,
            WindowStyle = style,
            RequireElevation = entry.RequireElevation,
            Aliases = entry.Aliases ?? new List<string>(),
            Action = action
        };
    }

    public static CommandRegistry BuildRegistry(CommandsConfig config)
    {
        var user = (config.UserCommands ?? new List<CommandEntry>())
            .Where(e => e.Enabled)
            .Select(ToModel)
            .ToList();
        return CommandRegistry.Build(user);
    }
}
