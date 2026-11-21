using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TYPouch.Translate;

// Own at most two local workers, with bounded in-memory results and no network access.
public sealed class CTranslate2Translator : ITranslator, IDisposable
{
    private readonly ModelManager _models;
    private readonly string _worker;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, Worker> _workers = [];
    private int _disposed;
    private long _revision;
    private FileSystemWatcher? _watcher, _workerWatcher;
    private sealed class Worker(Process process, string stamp) : IDisposable
    {
        internal Process Process { get; } = process;
        internal string Stamp { get; } = stamp;
        internal Task<string> Errors { get; } = process.StandardError.ReadToEndAsync();
        internal Dictionary<string, string> Results { get; } = new(StringComparer.Ordinal);
        internal Queue<string> Order { get; } = new();
        internal long Revision = -1;
        private int _disposed, _characters;
        internal void Remember(string source, string translated)
        {
            if (source.Length + translated.Length > 24000 || Results.ContainsKey(source)) return;
            while (Order.Count >= 128 || _characters + source.Length + translated.Length > 262144)
            {
                string first = Order.Dequeue(); _characters -= first.Length + Results[first].Length; Results.Remove(first);
            }
            Results[source] = translated; Order.Enqueue(source); _characters += source.Length + translated.Length;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { if (!Process.HasExited) { Process.Kill(entireProcessTree: true); Process.WaitForExit(5000); } }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            Process.Dispose();
        }
    }
    public CTranslate2Translator(ModelManager models, string? workerPath = null)
    {
        _models = models;
        _worker = workerPath ?? Path.Combine(AppContext.BaseDirectory, "Runtime", "translate_worker.py");
        _models.Replacing += InvalidateWorkers;
    }
    public TranslationChannel Channel => TranslationChannel.OfflineModel;
    public bool IsAvailable => _disposed == 0 && File.Exists(_worker)
        && File.Exists(Path.Combine(_models.ModelDirectory("runtime"), "python.exe"));

    public async Task WarmUpAsync(CancellationToken token = default)
    {
        foreach (var pair in new[] { (Language.English, Language.Chinese), (Language.Chinese, Language.English) })
        {
            token.ThrowIfCancellationRequested();
            await ExecuteAsync(new() { Text = "", Source = pair.Item1, Target = pair.Item2 }, token, true).ConfigureAwait(false);
        }
    }
    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
    {
        // Cancel the caller promptly while an already written request keeps its pipe reader.
        var operation = Task.Run(() => ExecuteAsync(request, cancellationToken, false), cancellationToken);
        try { return await operation.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = operation.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<TranslationResult> ExecuteAsync(TranslationRequest request, CancellationToken cancellationToken, bool warmup)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed != 0) throw new ObjectDisposedException(nameof(CTranslate2Translator));
        using var queue = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        queue.CancelAfter(TimeSpan.FromSeconds(warmup ? 30 : 60));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var stage = TranslationWorkerError.QueueTimeout;
        bool acquired = false, modelAccess = false; string? id = null; Worker? worker = null;
        try
        {
            await _gate.WaitAsync(queue.Token).ConfigureAwait(false); acquired = true;
            await _models.AccessGate.WaitAsync(queue.Token).ConfigureAwait(false); modelAccess = true;
            queue.Token.ThrowIfCancellationRequested();
            stage = TranslationWorkerError.LoadTimeout;
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            if (!IsAvailable) return Failed(request, "请先在设置中下载或导入离线翻译模型及运行库。");
            EnsureWatchers();
            string pair = request.Target == Language.English ? "zh->en" : "en->zh";
            id = _models.InstalledModelIds().FirstOrDefault(candidate => _models.ReadMetadata(candidate)?.Pair == pair);
            if (id is null) return Failed(request, "请先在设置中下载或导入对应的离线翻译模型。");
            // Full hashes precede each new process; file stamps invalidate loaded workers after edits/imports.
            lock (_workers) _workers.TryGetValue(id, out worker);
            long revision = Interlocked.Read(ref _revision);
            string? stamp = worker?.Revision == revision ? worker.Stamp : await Task.Run(() => Stamp(id), timeout.Token).ConfigureAwait(false);
            if (worker is not null && (stamp != worker.Stamp || worker.Process.HasExited)) { Remove(id, worker); worker = null; }
            if (stamp is null) return Failed(request, "离线模型或运行库文件缺失，请重新导入。");
            if (worker is null)
            {
                bool valid = await Task.Run(() => _models.Validate(id) == ModelStatus.Valid && _models.Validate("runtime") == ModelStatus.Valid, timeout.Token).ConfigureAwait(false);
                if (!valid || stamp != Stamp(id)) return Failed(request, "离线模型或运行库 SHA-256 校验失败，请重新导入。");
                if (_models.ReadMetadata(id)?.Engine != "ctranslate2") return Failed(request, "该模型的推理引擎不受支持。");
                var info = new ProcessStartInfo
                {
                    FileName = Path.Combine(_models.ModelDirectory("runtime"), "python.exe"), UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = _models.ModelDirectory(id)
                };
                foreach (string arg in new[] { "-I", "-B", _worker, "--server", _models.ModelDirectory(id) }) info.ArgumentList.Add(arg);
                info.Environment["OMP_NUM_THREADS"] = "2";
                var process = new Process { StartInfo = info };
                try { if (!process.Start()) { process.Dispose(); return Failed(request, "无法启动本地翻译引擎。"); } }
                catch { process.Dispose(); throw; }
                worker = new(process, stamp);
                lock (_workers)
                {
                    if (_disposed != 0) { worker.Dispose(); _stop.Token.ThrowIfCancellationRequested(); }
                    _workers[id] = worker;
                }
                string? ready = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (ready is null) return await ReadFailureAsync(request, id, worker, timeout.Token).ConfigureAwait(false);
                using var handshake = JsonDocument.Parse(ready);
                if (!handshake.RootElement.TryGetProperty("ready", out var value) || value.ValueKind != JsonValueKind.True)
                    throw new InvalidDataException("Invalid local worker handshake.");
            }
            worker.Revision = revision;
            // A newer query can reuse this worker even if the initiating query was superseded during startup.
            if (cancellationToken.IsCancellationRequested) return Failed(request, "查询已取消。");
            if (warmup) return new() { Ok = true, Text = "", Channel = Channel, DetectedSource = request.Source, Target = request.Target };
            if (worker.Results.TryGetValue(request.Text, out string? cached)) return Result(cached);
            stage = TranslationWorkerError.InferenceTimeout;
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await worker.Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { text = request.Text }).AsMemory(), timeout.Token).ConfigureAwait(false);
            await worker.Process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            string? json = await worker.Process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (json is null) return await ReadFailureAsync(request, id, worker, timeout.Token).ConfigureAwait(false);
            if (json.Length > 131072) throw new InvalidDataException("Local translation response too large.");
            using var document = JsonDocument.Parse(json);
            string? translated = document.RootElement.GetProperty("text").GetString();
            if (string.IsNullOrWhiteSpace(translated)) return Failed(request, "本地模型未返回译文。");
            timeout.Token.ThrowIfCancellationRequested();
            worker.Remember(request.Text, translated);
            return Result(translated);
        }
        catch (OperationCanceledException) when (queue.IsCancellationRequested && stage == TranslationWorkerError.QueueTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failed(request, "离线翻译引擎正忙，请稍后重试。", workerError: stage);
        }
        catch (OperationCanceledException)
        {
            if (worker is not null && id is not null) Remove(id, worker);
            return Failed(request, stage == TranslationWorkerError.LoadTimeout
                ? "加载离线翻译引擎超时，请稍后重试。"
                : "离线翻译推理超时，请分段翻译或稍后重试。", workerError: stage);
        }
        catch (Exception ex) when (ex is IOException or JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (worker is not null && id is not null)
            {
                TranslationResult? failure = null;
                try { if (worker.Process.HasExited) failure = await FailureAsync(request, worker, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception nested) when (nested is IOException or InvalidOperationException) { }
                Remove(id, worker); if (failure is not null) return failure;
            }
            return Failed(request, "无法使用离线模型，请在设置中检查安装状态。");
        }
        finally { if (modelAccess) _models.AccessGate.Release(); if (acquired) _gate.Release(); }
        TranslationResult Result(string text) => new() { Ok = true, Text = text, Channel = Channel, DetectedSource = request.Source, Target = request.Target };
    }
    private string? Stamp(string id)
    {
        string? model = _models.PackStamp(id), runtime = _models.PackStamp("runtime");
        if (model is null || runtime is null || !File.Exists(_worker)) return null;
        return model + runtime + ModelManager.ComputeSha256(_worker);
    }
    private void EnsureWatchers()
    {
        // Overflow invalidates the fast path too; the next request rechecks the file tree.
        if (_watcher is null && Directory.Exists(_models.RootDirectory)) _watcher = Watch(_models.RootDirectory, "*", true);
        if (_workerWatcher is null) _workerWatcher = Watch(Path.GetDirectoryName(_worker)!, Path.GetFileName(_worker), false);
        FileSystemWatcher Watch(string path, string filter, bool recursive)
        {
            var watcher = new FileSystemWatcher(path, filter) { IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime };
            watcher.Changed += (_, _) => Interlocked.Increment(ref _revision);
            watcher.Created += (_, _) => Interlocked.Increment(ref _revision);
            watcher.Deleted += (_, _) => Interlocked.Increment(ref _revision);
            watcher.Renamed += (_, _) => Interlocked.Increment(ref _revision);
            watcher.Error += (_, _) => Interlocked.Increment(ref _revision);
            watcher.EnableRaisingEvents = true; return watcher;
        }
    }
    private void InvalidateWorkers()
    {
        lock (_workers) { foreach (var worker in _workers.Values) worker.Dispose(); _workers.Clear(); }
        Interlocked.Increment(ref _revision);
    }
    private async Task<TranslationResult> ReadFailureAsync(TranslationRequest request, string id, Worker worker, CancellationToken token)
    {
        try { return await FailureAsync(request, worker, token).ConfigureAwait(false); }
        finally { Remove(id, worker); }
    }

    private async Task<TranslationResult> FailureAsync(TranslationRequest request, Worker worker, CancellationToken token)
    {
        await worker.Process.WaitForExitAsync(token).ConfigureAwait(false);
        string errors = await worker.Errors.ConfigureAwait(false);
        int code = worker.Process.ExitCode;
        var kind = NativeFailureKind(code) ?? WorkerFailureKind(errors);
        return Failed(request, $"本地翻译引擎运行失败（退出码 0x{code:X8}；{WorkerFailureReason(kind)}）。请记录代码以便排查。", code, kind);
    }
    private void Remove(string id, Worker worker)
    {
        lock (_workers) { if (_workers.GetValueOrDefault(id) == worker) _workers.Remove(id); }
        worker.Dispose();
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _models.Replacing -= InvalidateWorkers;
        _watcher?.Dispose(); _workerWatcher?.Dispose();
        InvalidateWorkers();
    }
    // Native failures can terminate Python before it emits a structured exception.
    private static TranslationWorkerError? NativeFailureKind(int code) => unchecked((uint)code) switch
    {
        0xC0000005 => TranslationWorkerError.NativeCrash,
        0xC000001D => TranslationWorkerError.InstructionSet,
        0xC0000135 or 0xC0000139 or 0xC0000142 => TranslationWorkerError.Dependency,
        0xC000007B or 0xC000012F => TranslationWorkerError.Architecture,
        _ => null
    };

    private static TranslationWorkerError WorkerFailureKind(string diagnostic)
    {
        // Only a fixed category may leave stderr; source text and paths are never displayed.
        var last = diagnostic.TrimEnd().Split('\n').LastOrDefault()?.Trim();
        if (last is null || last.Length > 256) return TranslationWorkerError.Unknown;
        try
        {
            using var document = JsonDocument.Parse(last);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String)
                return TranslationWorkerError.Unknown;
            return error.GetString() switch
            {
                "MemoryError" => TranslationWorkerError.Memory,
                "ImportError" or "ModuleNotFoundError" => TranslationWorkerError.Dependency,
                "PermissionError" => TranslationWorkerError.Access,
                "OSError" or "FileNotFoundError" => TranslationWorkerError.File,
                "ValueError" or "RuntimeError" => TranslationWorkerError.Processing,
                "UnicodeError" or "UnicodeDecodeError" or "UnicodeEncodeError" => TranslationWorkerError.Encoding,
                "JSONDecodeError" => TranslationWorkerError.Request,
                _ => TranslationWorkerError.Unknown
            };
        }
        catch (JsonException) { return TranslationWorkerError.Unknown; }
    }

    private static string WorkerFailureReason(TranslationWorkerError kind) => kind switch
    {
        TranslationWorkerError.Memory => "内存不足",
        TranslationWorkerError.Dependency => "运行库依赖加载失败",
        TranslationWorkerError.Access => "运行库访问被拒绝",
        TranslationWorkerError.File => "本地引擎文件访问失败",
        TranslationWorkerError.Processing => "引擎内部处理异常",
        TranslationWorkerError.Encoding => "文本编码处理异常",
        TranslationWorkerError.Request => "请求处理异常",
        TranslationWorkerError.NativeCrash => "原生引擎访问异常，请保留代码与日志",
        TranslationWorkerError.InstructionSet => "当前 CPU 或运行环境不支持引擎使用的指令",
        TranslationWorkerError.Architecture => "引擎组件架构或二进制格式不匹配，请重新安装对应的 x64 版本",
        _ => "未返回可识别的错误类别"
    };

    private TranslationResult Failed(TranslationRequest request, string error, int? exitCode = null, TranslationWorkerError? workerError = null) => new()
    {
        Ok = false, Error = error, WorkerExitCode = exitCode, WorkerError = workerError, Channel = Channel, DetectedSource = request.Source, Target = request.Target
    };
}
