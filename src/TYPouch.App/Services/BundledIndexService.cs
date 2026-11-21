using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TYPouch.App.Services;

public enum BundledIndexMode { ExistingService, DedicatedService, ElevatedProcess }

public enum BundledIndexState
{
    MissingFiles, IntegrityFailure, NeedsInitializationConsent, NeedsElevationConsent,
    NeedsNtfsPermission, Stopped, Starting, IpcAvailable, DatabaseLoaded,
    InstanceConflict, LaunchCancelled, LaunchUnconfirmed, Failed
}

// DatabaseLoaded reports IPC state only; it does not certify query results or volume coverage.
public sealed record BundledIndexInstance(
    nint Window, int? ProcessId, string? ExecutablePath, bool? DatabaseLoaded,
    bool? IsElevated, uint? IndexedNtfsDriveMask)
{
    public static BundledIndexInstance Absent { get; } = new(0, null, null, null, null, null);
}

public sealed record BundledIndexStatus(
    BundledIndexState State, string Message, BundledIndexInstance? Instance = null);

// Tests can replace all native probes and launches without starting an indexing process.
public interface IBundledIndexPlatform
{
    BundledIndexInstance ProbeInstance();
    bool ServicePipeMayExist(string pipeName);
    bool IsOwnedProcessRunning(int processId, string executablePath);
    int? Launch(ProcessStartInfo startInfo);
    bool RequestExit(BundledIndexInstance instance);
}

/// <summary>
/// Bootstrap for the unmodified, pinned official portable engine.
/// Construction and Inspect are read-only. No service or registry mutations are performed.
/// </summary>
public sealed class BundledIndexService
{
    public const string InstanceName = "TYPouch";
    public const string IpcWindowClass = "EVERYTHING_TASKBAR_NOTIFICATION_(TYPouch)";
    public const string ExistingServicePipe = @"\\.\PIPE\Everything Service";
    public const string DedicatedServicePipe = @"\\.\PIPE\TYPouch.Everything.Service";
    private const string LegacyIpcWindowClass = "EVERYTHING_TASKBAR_NOTIFICATION_(TYsearch)";
    private const string LegacyServicePipe = @"\\.\PIPE\TYsearch.Everything.Service";
    public const string EngineVersion = "1.4.1.1032";
    public const string EngineSha256 = "F191F756996A14A11E5445FA7103D302EFD510CF2FBF920E6C0C8ED51D512E36";
    public const string LicenseSha256 = "C13D19ADCBFD5D07E9512DE9DF99956A3423399ED1FADC5FD33186697AD8DF2F";
    public const string LanguageSha256 = "84E0AE09A9E268424CE85A85135C704C534FF60F92E150413B9DF05A88979BE7";

    private static readonly SemaphoreSlim StartGate = new(1, 1);
    private readonly IBundledIndexPlatform _platform;
    private int? _pendingProcessId;

    public string EngineDirectory { get; }
    public string DataDirectory { get; }
    public string ExecutablePath => Path.Combine(EngineDirectory, "Everything.exe");
    public string ConfigurationPath => Path.Combine(DataDirectory, "Everything.ini");
    public string DatabasePath => Path.Combine(DataDirectory, "Everything.db");
    public string LaunchStatePath => Path.Combine(DataDirectory, "launch-state.json");

    public BundledIndexService(string? engineDirectory = null, string? dataDirectory = null,
        IBundledIndexPlatform? platform = null)
    {
        EngineDirectory = AbsoluteDirectory(engineDirectory ?? Path.Combine(AppContext.BaseDirectory, "engine"));
        DataDirectory = AbsoluteDirectory(dataDirectory ?? Path.Combine(TYPouch.App.Config.AppPaths.Current.DataDirectory, "Index", "Everything"));
        if (string.Equals(EngineDirectory, DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Engine and user data directories must be separate.");
        _platform = platform ?? new WindowsPlatform();
    }

    public BundledIndexStatus Inspect()
    {
        try
        {
            if (ValidateBundle() is { } invalid) return invalid;
            var consent = ReadConsent();
            var instance = _platform.ProbeInstance();
            if (instance.Window != 0)
            {
                var status = DescribeInstance(instance);
                if (status.State == BundledIndexState.InstanceConflict) return status;
                var mode = consent?.Mode ?? BundledIndexMode.ExistingService;
                // A cached database can outlive its service; expose the lost backend to setup.
                if (mode != BundledIndexMode.ElevatedProcess && !_platform.ServicePipeMayExist(PipeFor(mode)))
                    return new(BundledIndexState.NeedsNtfsPermission,
                        "索引服务管道当前不可用；已加载的本地数据库不能证明服务仍可用，请检查索引组件。", instance);
                return status;
            }
            if (consent is null)
                return new(BundledIndexState.Stopped, "内置文件已验证；可以自动启动核心本地搜索。");
            if (consent.ProcessId is null)
                return new(BundledIndexState.LaunchUnconfirmed, "上次启动没有返回进程句柄；需要核对 IPC，不能自动重复启动。");
            var pending = _pendingProcessId ?? consent.ProcessId;
            if (pending is int pid && _platform.IsOwnedProcessRunning(pid, ExecutablePath))
                return new(BundledIndexState.Starting, "自带引擎进程仍在启动；IPC 尚未出现，不会重复启动。");
            return new(BundledIndexState.Stopped, "自带文件已验证；索引引擎未运行。");
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            return Failure(ex);
        }
    }

    // Building a plan never grants consent, creates files, or executes the command.
    public ProcessStartInfo CreateStartInfo(BundledIndexMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var elevated = mode == BundledIndexMode.ElevatedProcess;
        var info = new ProcessStartInfo(ExecutablePath)
        {
            WorkingDirectory = DataDirectory,
            UseShellExecute = elevated,
            Verb = elevated ? "runas" : "",
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-instance", InstanceName, "-config", ConfigurationPath,
            "-db", DatabasePath, "-startup" })
            info.ArgumentList.Add(arg);
        return info;
    }

    /// <summary>
    /// Installing or starting TYPouch authorizes normal core indexing; no extra prompt is needed.
    /// Elevation needs a separate affirmative action on every launch; it is never remembered.
    /// </summary>
    public Task<BundledIndexStatus> StartAsync(bool initializationConsent = true,
        bool elevationConsent = false, CancellationToken cancellationToken = default) =>
        StartAsync(BundledIndexMode.ExistingService, initializationConsent, elevationConsent, cancellationToken);

    public async Task<BundledIndexStatus> StartAsync(BundledIndexMode mode,
        bool initializationConsent = true, bool elevationConsent = false,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        await StartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = Inspect();
            if (before.State is not (BundledIndexState.Stopped or BundledIndexState.NeedsInitializationConsent))
                return before;
            if (!initializationConsent)
                return new(BundledIndexState.NeedsInitializationConsent, "调用方尚未授权启动核心本地搜索。");
            if (mode == BundledIndexMode.ElevatedProcess && !elevationConsent)
                return new(BundledIndexState.NeedsElevationConsent, "启动自带引擎需要本次明确同意 Windows 管理员授权。");
            if (mode != BundledIndexMode.ElevatedProcess && !_platform.ServicePipeMayExist(PipeFor(mode)))
                return new(BundledIndexState.NeedsNtfsPermission, "未发现可用服务管道；可由内置官方组件通过 Windows UAC 配置 NTFS 索引权限。");

            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(DataDirectory);
            // A shared lock prevents cooperating application processes from launching together.
            using var bootstrapLock = TryLock();
            if (bootstrapLock is null)
                return new(BundledIndexState.Starting, "另一个 TYPouch 正在引导索引；本次未启动进程。");
            var lockedState = Inspect();
            if (lockedState.State is not (BundledIndexState.Stopped or BundledIndexState.NeedsInitializationConsent))
                return lockedState;
            EnsureConfiguration(mode);
            if (ValidateBundle() is { } invalid) return invalid;
            cancellationToken.ThrowIfCancellationRequested();
            _pendingProcessId = _platform.Launch(CreateStartInfo(mode));
            // This marker records consent and launch acceptance, never indexing success.
            File.WriteAllText(LaunchStatePath, JsonSerializer.Serialize(new Initialization(
                1, mode, DateTimeOffset.UtcNow, _pendingProcessId)), new UTF8Encoding(false));
            if (_pendingProcessId is null)
                return new(BundledIndexState.LaunchUnconfirmed, "启动请求未返回进程句柄；没有确认 IPC，禁止自动重试。");
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var instance = _platform.ProbeInstance();
                if (instance.Window != 0) return DescribeInstance(instance);
                if (_pendingProcessId is int pid && !_platform.IsOwnedProcessRunning(pid, ExecutablePath))
                    return new(BundledIndexState.Failed, "启动进程已退出，且没有对应 IPC；不能认为索引可用。");
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
            return new(BundledIndexState.Starting, "等待 IPC 超时；初始化尚未验证，不会自动重试或提升权限。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new(BundledIndexState.LaunchCancelled, "用户取消了 Windows 授权；未自动重试。");
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            return Failure(ex);
        }
        finally { StartGate.Release(); }
    }

    // Official IPC command 4 is the equivalent of -instance TYPouch -exit.
    // Never use process-name termination or stop the shared Everything service.
    public async Task<BundledIndexStatus> StopOwnedAsync(CancellationToken cancellationToken = default)
    {
        await StartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instance = _platform.ProbeInstance();
            if (instance.Window == 0)
            {
                var state = ReadConsent();
                var pending = _pendingProcessId ?? state?.ProcessId;
                if ((pending is int pid && _platform.IsOwnedProcessRunning(pid, ExecutablePath)) ||
                    state is { ProcessId: null })
                    return new(BundledIndexState.LaunchUnconfirmed, "未发现命名 IPC，无法安全停止待确认的进程；请暂缓覆盖文件。");
                return new(BundledIndexState.Stopped, "自带命名实例未运行；未操作共享服务。");
            }
            if (!SameExecutable(instance.ExecutablePath, ExecutablePath)) return DescribeInstance(instance);
            if (!_platform.RequestExit(instance))
                return new(BundledIndexState.Failed, "命名实例拒绝退出或归属已变化；未强制终止进程。", instance);
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (instance.ProcessId is int pid && !_platform.IsOwnedProcessRunning(pid, ExecutablePath))
                {
                    _pendingProcessId = null;
                    return new(BundledIndexState.Stopped, "自带命名实例已退出；共享 Everything 服务保持运行。");
                }
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            return new(BundledIndexState.Failed, "退出等待超时；请暂缓覆盖引擎文件，不会强制结束进程。", instance);
        }
        catch (Exception ex) when (IsExpectedFailure(ex)) { return Failure(ex); }
        finally { StartGate.Release(); }
    }

    private BundledIndexStatus? ValidateBundle()
    {
        foreach (var (name, hash) in new[] { ("Everything.exe", EngineSha256),
            ("Everything.lng", LanguageSha256), ("License.txt", LicenseSha256) })
        {
            var path = Path.Combine(EngineDirectory, name);
            if (!File.Exists(path)) return new(BundledIndexState.MissingFiles, $"缺少内置索引文件：{name}");
            using var stream = File.OpenRead(path);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), hash, StringComparison.OrdinalIgnoreCase))
                return new(BundledIndexState.IntegrityFailure, $"内置索引文件校验失败：{name}");
        }
        return null;
    }

    private BundledIndexStatus DescribeInstance(BundledIndexInstance instance)
    {
        if (!SameExecutable(instance.ExecutablePath, ExecutablePath))
            return new(BundledIndexState.InstanceConflict, "命名 IPC 的进程路径无法确认属于自带引擎；未启动或控制该进程。", instance);
        return instance.DatabaseLoaded == true
            ? new(BundledIndexState.DatabaseLoaded, "命名实例报告数据库已加载；搜索结果与卷覆盖仍需独立验证。", instance)
            : new(BundledIndexState.IpcAvailable, "命名 IPC 已出现；数据库尚未确认加载，NTFS 权限可能仍不可用。", instance);
    }

    private Initialization? ReadConsent()
    {
        if (!File.Exists(LaunchStatePath)) return null;
        try
        {
            var value = JsonSerializer.Deserialize<Initialization>(File.ReadAllText(LaunchStatePath));
            return value is { Schema: 1 } && Enum.IsDefined(value.Mode) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private FileStream? TryLock()
    {
        try { return new FileStream(Path.Combine(DataDirectory, "bootstrap.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private void EnsureConfiguration(BundledIndexMode mode)
    {
        if (!File.Exists(ConfigurationPath))
        {
            using var stream = new FileStream(ConfigurationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write("[Everything]\r\napp_data=0\r\nrun_as_admin=0\r\nrun_in_background=1\r\n"
                + "show_tray_icon=0\r\ncheck_for_updates_on_startup=0\r\nhttp_server_enabled=0\r\n"
                + "etp_server_enabled=0\r\nallow_http_server=0\r\nallow_etp_server=0\r\n");
        }
        // Do not silently overwrite user configuration or honor persisted self-elevation.
        ValidateAdminOption(ConfigurationPath, true);
        // Everything also reads bootstrap settings beside its executable.
        foreach (var name in new[] { "Everything.ini", "Everything-TYPOUCH.ini", "Everything-TYSEARCH.ini" })
        {
            var path = Path.Combine(EngineDirectory, name);
            if (File.Exists(path)) ValidateAdminOption(path, false);
        }
        // In 1.4, -service-pipe-name performs configuration and exits instead of starting IPC.
        // Store the runtime pipe in our INI, including for configurations from earlier builds.
        var lines = File.ReadAllLines(ConfigurationPath).ToList();
        var section = lines.FindIndex(line => line.Trim().Equals("[Everything]", StringComparison.OrdinalIgnoreCase));
        if (section < 0) throw new InvalidOperationException("The private configuration needs an Everything section.");
        var end = lines.FindIndex(section + 1, line => line.TrimStart().StartsWith('['));
        if (end < 0) end = lines.Count;
        var entries = Enumerable.Range(section + 1, end - section - 1).Where(index =>
            lines[index].Split('=', 2)[0].Trim().Equals("service_pipe_name", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length > 1) throw new InvalidOperationException("The private service pipe setting is ambiguous.");
        var setting = "service_pipe_name=" + PipeFor(mode);
        if (entries.Length == 1 && lines[entries[0]] == setting) return;
        if (entries.Length == 1) lines[entries[0]] = setting;
        else lines.Insert(end, setting);
        File.WriteAllLines(ConfigurationPath, lines, new UTF8Encoding(false));
    }

    private static void ValidateAdminOption(string path, bool required)
    {
        var adminOptions = File.ReadLines(path).Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2 && parts[0].Trim().Equals("run_as_admin", StringComparison.OrdinalIgnoreCase))
            .Select(parts => parts[1].Trim()).ToArray();
        if ((required && adminOptions.Length != 1) || adminOptions.Any(value => value != "0"))
            throw new InvalidOperationException("Bootstrap configuration must not enable run_as_admin.");
    }

    private string PipeFor(BundledIndexMode mode)
    {
        if (mode == BundledIndexMode.ExistingService) return ExistingServicePipe;
        // An installed service keeps its original pipe until it is upgraded independently.
        return _platform.ServicePipeMayExist(DedicatedServicePipe) || !_platform.ServicePipeMayExist(LegacyServicePipe)
            ? DedicatedServicePipe : LegacyServicePipe;
    }

    private static string AbsoluteDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(c => char.IsControl(c) || c == '"'))
            throw new ArgumentException("An absolute directory without control characters is required.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool SameExecutable(string? actual, string expected) => actual is not null &&
        string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);

    private static bool IsExpectedFailure(Exception ex) => ex is IOException or UnauthorizedAccessException
        or Win32Exception or InvalidOperationException or System.Security.SecurityException;
    private static BundledIndexStatus Failure(Exception ex) => new(BundledIndexState.Failed, "内置索引引导失败：" + ex.Message);
    private sealed record Initialization(int Schema, BundledIndexMode Mode, DateTimeOffset AuthorizedAtUtc, int? ProcessId);

    private sealed class WindowsPlatform : IBundledIndexPlatform
    {
        public BundledIndexInstance ProbeInstance()
        {
            var window = FindWindow(IpcWindowClass, null);
            if (window == 0) window = FindWindow(LegacyIpcWindowClass, null);
            if (window == 0) return BundledIndexInstance.Absent;
            GetWindowThreadProcessId(window, out var pid);
            uint? indexed = 0;
            var drives = GetLogicalDrives();
            for (var drive = 0; drive < 26; drive++)
            {
                if ((drives & (1u << drive)) == 0) continue;
                var included = ReadIpc(window, 400, drive);
                if (included is null) { indexed = null; break; }
                if (included != 0) indexed |= 1u << drive;
            }
            return new(window, pid == 0 ? null : checked((int)pid), ProcessPath(pid),
                ReadIpc(window, 401) is { } loaded ? loaded != 0 : null,
                ReadIpc(window, 403) is { } admin ? admin != 0 : null, indexed);
        }

        public bool ServicePipeMayExist(string pipeName)
        {
            if (WaitNamedPipe(pipeName, 1)) return true;
            // Busy or timed-out pipes are candidates, not proof of protocol compatibility.
            return Marshal.GetLastWin32Error() is 121 or 231;
        }

        public bool IsOwnedProcessRunning(int processId, string executablePath) =>
            processId > 0 && SameExecutable(ProcessPath((uint)processId), executablePath);

        public int? Launch(ProcessStartInfo startInfo)
        {
            using var process = Process.Start(startInfo);
            return process?.Id;
        }

        public bool RequestExit(BundledIndexInstance instance)
        {
            var current = ProbeInstance();
            if (current.Window != instance.Window || current.ProcessId != instance.ProcessId ||
                instance.ExecutablePath is null || !SameExecutable(current.ExecutablePath, instance.ExecutablePath))
                return false;
            return ReadIpc(instance.Window, 4) is not null;
        }

        private static long? ReadIpc(nint window, int command, int argument = 0) =>
            SendMessageTimeout(window, 0x400, (nuint)command, argument, 3, 100, out var result) != 0
                ? unchecked((long)result) : null;

        private static string? ProcessPath(uint processId)
        {
            if (processId == 0) return null;
            using var process = OpenProcess(0x1000, false, processId);
            if (process.IsInvalid) return null;
            var buffer = new StringBuilder(32768);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? buffer.ToString() : null;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint FindWindow(string className, string? title);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint SendMessageTimeout(nint window, uint message, nuint wParam,
            nint lParam, uint flags, uint timeout, out nuint result);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WaitNamedPipe(string name, uint timeout);
        [DllImport("kernel32.dll")]
        private static extern uint GetLogicalDrives();
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);
    }
}
