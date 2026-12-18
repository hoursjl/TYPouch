using System.IO;

namespace TYPouch.App.Services;

// Owns prerequisite policy; native engine and initializer operations remain separately testable.
public sealed class BundledIndexStartup
{
    private readonly BundledIndexService _index;
    private readonly Func<bool> _serviceExists;
    private readonly Func<CancellationToken, Task<bool>> _initialize;
    private readonly Func<CancellationToken, Task<int>> _startService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _attemptedServiceStart;
    public string AutomaticAttemptPath => Path.Combine(_index.DataDirectory, "automatic-setup-attempted");

    public BundledIndexStartup(BundledIndexService index, Func<bool>? serviceExists = null,
        Func<CancellationToken, Task<bool>>? initialize = null)
        : this(index, serviceExists, initialize, BundledIndexPrerequisite.StartExistingServiceAsync) { }

    public BundledIndexStartup(BundledIndexService index, Func<bool>? serviceExists,
        Func<CancellationToken, Task<bool>>? initialize, Func<CancellationToken, Task<int>> startService)
    {
        _index = index;
        _serviceExists = serviceExists ?? BundledIndexPrerequisite.ServiceExists;
        _initialize = initialize ?? BundledIndexPrerequisite.InitializeAsync;
        _startService = startService;
    }

    public async Task<BundledIndexStatus> PrepareAsync(bool retryInitialization = false,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var status = await _index.StartAsync(cancellationToken: cancellationToken);
            if (status.State != BundledIndexState.NeedsNtfsPermission) return status;
            if (_serviceExists())
            {
                // Startup gets one attempt per run. A user can retry explicitly after cancellation.
                if (_attemptedServiceStart && !retryInitialization)
                    return status with { Message = "本地索引服务尚未就绪，可点击“重试索引准备”。" };
                cancellationToken.ThrowIfCancellationRequested();
                _attemptedServiceStart = true;
                int result = await _startService(cancellationToken);
                if (result is not (0 or 1056))
                    return status with { Message = result switch
                    {
                        1223 => "已取消启动索引服务的 Windows 授权（1223），可再次点击“重试索引准备”。",
                        1058 => "Everything 服务已被禁用（1058），请在 Windows 服务中恢复为自动或手动启动后重试。",
                        1460 => "启动索引服务超时（1460），可再次点击“重试索引准备”。",
                        _ => $"启动索引服务失败（Windows 错误 {result}），可再次点击“重试索引准备”。"
                    } };
                return await WaitForServiceAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!ReserveAutomaticAttempt() && !retryInitialization)
                return status with { Message = "本地索引准备未完成，可在设置的常规页点击“重试索引准备”。" };

            var stopped = await _index.StopOwnedAsync(cancellationToken);
            if (stopped.State != BundledIndexState.Stopped) return stopped;
            if (!await _initialize(cancellationToken))
                return status with { Instance = null, Message = "本地索引准备未完成或授权已取消，可在设置的常规页重试。" };
            return await WaitForServiceAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private async Task<BundledIndexStatus> WaitForServiceAsync(CancellationToken cancellationToken)
    {
        // Start acceptance is not readiness; wait for the pipe and owned IPC instance.
        for (var attempt = 0; ; attempt++)
        {
            var status = await _index.StartAsync(cancellationToken: cancellationToken);
            if (status.State != BundledIndexState.NeedsNtfsPermission) return status;
            if (attempt >= 25)
                return status with { Message = "服务启动请求已完成，但索引连接仍未就绪，可再次点击“重试索引准备”。" };
            await Task.Delay(200, cancellationToken);
        }
    }

    private bool ReserveAutomaticAttempt()
    {
        Directory.CreateDirectory(_index.DataDirectory);
        try
        {
            // Persist before elevation; an exception or restart must not prompt automatically again.
            using var stream = new FileStream(AutomaticAttemptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.WriteByte(1);
            stream.Flush(true);
            return true;
        }
        catch (IOException) when (File.Exists(AutomaticAttemptPath)) { return false; }
    }
}
