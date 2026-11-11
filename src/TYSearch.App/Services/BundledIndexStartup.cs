using System.IO;

namespace TYSearch.App.Services;

// Owns prerequisite policy; native engine and initializer operations remain separately testable.
public sealed class BundledIndexStartup
{
    private readonly BundledIndexService _index;
    private readonly Func<bool> _serviceExists;
    private readonly Func<CancellationToken, Task<bool>> _initialize;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public string AutomaticAttemptPath => Path.Combine(_index.DataDirectory, "automatic-setup-attempted");

    public BundledIndexStartup(BundledIndexService index, Func<bool>? serviceExists = null,
        Func<CancellationToken, Task<bool>>? initialize = null)
    {
        _index = index;
        _serviceExists = serviceExists ?? BundledIndexPrerequisite.ServiceExists;
        _initialize = initialize ?? BundledIndexPrerequisite.InitializeAsync;
    }

    public async Task<BundledIndexStatus> PrepareAsync(bool retryInitialization = false,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var status = await _index.StartAsync(cancellationToken: cancellationToken);
            if (status.State != BundledIndexState.NeedsNtfsPermission) return status;
            // Registration alone is not health. Do not reinstall a service owned by another app.
            if (_serviceExists())
                return status with { Message = "本地索引服务已存在但尚未就绪，请检查其运行状态。" };

            cancellationToken.ThrowIfCancellationRequested();
            if (!ReserveAutomaticAttempt() && !retryInitialization)
                return status with { Message = "本地索引准备未完成，可在设置的常规页点击“重试索引准备”。" };

            var stopped = await _index.StopOwnedAsync(cancellationToken);
            if (stopped.State != BundledIndexState.Stopped) return stopped;
            if (!await _initialize(cancellationToken))
                return status with { Instance = null, Message = "本地索引准备未完成或授权已取消，可在设置的常规页重试。" };
            // The installer can finish before the service opens its pipe.
            for (var attempt = 0; ; attempt++)
            {
                status = await _index.StartAsync(cancellationToken: cancellationToken);
                if (status.State != BundledIndexState.NeedsNtfsPermission || attempt >= 25) return status;
                await Task.Delay(200, cancellationToken);
            }
        }
        finally { _gate.Release(); }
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
