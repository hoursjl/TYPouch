namespace TYSearch.Commands;

public enum CommandKind { Executable, ShellCommand, Uri, Special }

public enum RunWindowStyle { Normal, Hidden, Minimized, Maximized }

public enum SpecialAction { Lock, Sleep, Shutdown, Restart, Mute, OpenHosts, OpenControlPanel, OpenTaskManager }

// A trigger keyword launches a target through the shell. Aliases are alternate
// trigger words sharing the same action; matching is case-insensitive.
public sealed record AppCommand
{
    public required string Keyword { get; init; }
    public required string DisplayName { get; init; }
    public CommandKind Kind { get; init; }
    public string? Target { get; init; }
    public string? Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? IconPath { get; init; }
    public bool Enabled { get; init; } = true;
    public bool IsBuiltIn { get; init; }
    public RunWindowStyle WindowStyle { get; init; } = RunWindowStyle.Normal;
    public bool RequireElevation { get; init; }
    public IReadOnlyList<string> Aliases { get; init; } = Array.Empty<string>();
    public SpecialAction? Action { get; init; }
}
