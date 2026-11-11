namespace TYSearch.Commands;

// A resolved, launch-ready description. The Windows launcher turns this into a
// ShellExecuteEx call; keeping resolution pure makes it unit-testable.
public sealed record CommandPlan
{
    public required CommandKind Kind { get; init; }
    public string? FileName { get; init; }
    public string? Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
    public RunWindowStyle WindowStyle { get; init; }
    public bool RequireElevation { get; init; }
    public SpecialAction? Action { get; init; }
}

public static class CommandResolver
{
    public const string ArgToken = "{arg}";

    public static CommandPlan Resolve(AppCommand command, string args)
    {
        if (command.Kind == CommandKind.Special)
        {
            // Resolve shell-backed system actions without depending on the trigger spelling.
            var systemTarget = command.Action switch
            {
                SpecialAction.Shutdown or SpecialAction.Restart => "shutdown.exe",
                SpecialAction.OpenHosts => "notepad.exe",
                SpecialAction.OpenControlPanel => "control.exe",
                SpecialAction.OpenTaskManager => "taskmgr.exe",
                _ => null
            };
            if (systemTarget is not null)
            {
                var parameters = command.Action switch
                {
                    SpecialAction.Shutdown => "/s /t 0",
                    SpecialAction.Restart => "/r /t 0",
                    SpecialAction.OpenHosts => "\"" + System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts") + "\"",
                    _ => null
                };
                return new CommandPlan
                {
                    Kind = CommandKind.Executable, FileName = systemTarget, Arguments = parameters,
                    RequireElevation = command.RequireElevation, WindowStyle = command.WindowStyle
                };
            }
            return new CommandPlan
            {
                Kind = CommandKind.Special,
                Action = command.Action
            };
        }

        string target = Environment.ExpandEnvironmentVariables(command.Target ?? string.Empty);
        string? arguments = ExpandArgs(command.Arguments, args);
        if (arguments is not null)
        {
            arguments = Environment.ExpandEnvironmentVariables(arguments);
        }
        string? workingDir = string.IsNullOrWhiteSpace(command.WorkingDirectory)
            ? null
            : Environment.ExpandEnvironmentVariables(command.WorkingDirectory);

        // Shell syntax is evaluated only for the explicitly selected command-line type.
        if (command.Kind == CommandKind.ShellCommand)
        {
            var line = string.IsNullOrWhiteSpace(arguments) ? target : target + " " + arguments;
            target = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            arguments = "/d /s /c \"" + line + "\"";
        }

        return new CommandPlan
        {
            Kind = command.Kind,
            FileName = target,
            Arguments = arguments,
            WorkingDirectory = workingDir,
            WindowStyle = command.WindowStyle,
            RequireElevation = command.RequireElevation
        };
    }

    private static string? ExpandArgs(string? template, string args)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return string.IsNullOrWhiteSpace(args) ? null : args;
        }

        if (template.Contains(ArgToken, StringComparison.Ordinal))
        {
            return template.Replace(ArgToken, args);
        }

        return string.IsNullOrWhiteSpace(args) ? template : $"{template} {args}";
    }
}
