namespace TYSearch.Commands;

// The 13 phase-1 built-in commands. Short pinyin is the primary keyword; the
// English/legacy word is an alias. Targets use shell aliases/protocols so both
// Win32 and UWP system apps resolve. Built-ins can be disabled but never deleted.
public static class BuiltInCommands
{
    public const string LockKeyword = "lock";
    public const string SleepKeyword = "sleep";
    public const string RestartKeyword = "restart";
    public const string ShutdownKeyword = "shutdown";

    public static readonly IReadOnlySet<string> DangerousKeywords =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SleepKeyword, RestartKeyword, ShutdownKeyword };

    public static IReadOnlyList<AppCommand> Create() => new List<AppCommand>
    {
        new()
        {
            Keyword = "jsq", DisplayName = "计算器", Kind = CommandKind.Executable,
            Target = "calc:", IsBuiltIn = true, Aliases = new[] { "calc" }
        },
        new()
        {
            Keyword = "jsb", DisplayName = "记事本", Kind = CommandKind.Executable,
            Target = "notepad.exe", IsBuiltIn = true, Aliases = new[] { "notepad" }
        },
        new()
        {
            Keyword = "ht", DisplayName = "画图", Kind = CommandKind.Executable,
            Target = "mspaint:", IsBuiltIn = true, Aliases = new[] { "mspaint" }
        },
        new()
        {
            Keyword = "cmd", DisplayName = "命令提示符", Kind = CommandKind.Executable,
            Target = "cmd.exe", IsBuiltIn = true
        },
        new()
        {
            Keyword = "ps", DisplayName = "PowerShell", Kind = CommandKind.Executable,
            Target = "powershell.exe", IsBuiltIn = true, Aliases = new[] { "powershell" }
        },
        new()
        {
            Keyword = "kzmb", DisplayName = "控制面板", Kind = CommandKind.Executable,
            Target = "control.exe", IsBuiltIn = true, Aliases = new[] { "control" }
        },
        new()
        {
            Keyword = "zcb", DisplayName = "注册表编辑器", Kind = CommandKind.Executable,
            Target = "regedit.exe", IsBuiltIn = true, Aliases = new[] { "regedit" }
        },
        new()
        {
            Keyword = "rwq", DisplayName = "任务管理器", Kind = CommandKind.Executable,
            Target = "taskmgr.exe", IsBuiltIn = true, Aliases = new[] { "taskmgr" }
        },
        new()
        {
            Keyword = "hosts", DisplayName = "打开 hosts", Kind = CommandKind.Executable,
            Target = "notepad.exe",
            Arguments = @"%SystemRoot%\System32\drivers\etc\hosts", IsBuiltIn = true
        },
        new()
        {
            Keyword = SleepKeyword, DisplayName = "睡眠", Kind = CommandKind.Special,
            Action = SpecialAction.Sleep, IsBuiltIn = true
        },
        new()
        {
            Keyword = RestartKeyword, DisplayName = "重启", Kind = CommandKind.Executable,
            Target = "shutdown.exe", Arguments = "/r /t 0", IsBuiltIn = true
        },
        new()
        {
            Keyword = ShutdownKeyword, DisplayName = "关机", Kind = CommandKind.Executable,
            Target = "shutdown.exe", Arguments = "/s /t 0", IsBuiltIn = true
        },
        new()
        {
            Keyword = LockKeyword, DisplayName = "锁屏", Kind = CommandKind.Special,
            Action = SpecialAction.Lock, IsBuiltIn = true
        }
    };
}
