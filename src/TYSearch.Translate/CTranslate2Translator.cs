using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TYSearch.Translate;

// Starts the packaged local CPU worker without a shell or any network access.
public sealed class CTranslate2Translator : ITranslator
{
    private readonly ModelManager _models;
    private readonly string _worker;
    public CTranslate2Translator(ModelManager models, string? workerPath = null)
    {
        _models = models;
        _worker = workerPath ?? Path.Combine(AppContext.BaseDirectory, "Runtime", "translate_worker.py");
    }
    public TranslationChannel Channel => TranslationChannel.OfflineModel;
    public bool IsAvailable => File.Exists(_worker)
        && File.Exists(Path.Combine(_models.ModelDirectory("runtime"), "python.exe"));

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pair = request.Target == Language.English ? "zh->en" : "en->zh";
        var id = _models.InstalledModelIds().FirstOrDefault(candidate => _models.ReadMetadata(candidate)?.Pair == pair);
        if (id is null || !IsAvailable) return Failed(request, "请先在设置中下载或导入离线翻译模型及运行库。");
        var valid = await Task.Run(() => _models.Validate(id) == ModelStatus.Valid
            && _models.Validate("runtime") == ModelStatus.Valid, cancellationToken).ConfigureAwait(false);
        if (!valid) return Failed(request, "离线模型或运行库 SHA-256 校验失败，请重新导入。");
        var info = _models.ReadMetadata(id)!;
        if (info.Engine != "ctranslate2") return Failed(request, "该模型的推理引擎不受支持。");
        var processInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(_models.ModelDirectory("runtime"), "python.exe"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = _models.ModelDirectory(id)
        };
        processInfo.ArgumentList.Add("-I");
        processInfo.ArgumentList.Add("-B");
        processInfo.ArgumentList.Add(_worker);
        processInfo.ArgumentList.Add(_models.ModelDirectory(id));
        processInfo.Environment["OMP_NUM_THREADS"] = "2";
        using var process = new Process { StartInfo = processInfo };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (!process.Start()) return Failed(request, "无法启动本地翻译引擎。");
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { text = request.Text }).AsMemory(), timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // A worker may exit before reading stdin; retain its actual failure instead of the broken pipe.
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                if (process.ExitCode == 0) throw;
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var json = await output.ConfigureAwait(false);
            var diagnostic = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var kind = NativeFailureKind(process.ExitCode) ?? WorkerFailureKind(diagnostic);
                return Failed(request, $"本地翻译引擎运行失败（退出码 0x{process.ExitCode:X8}；{WorkerFailureReason(kind)}）。请记录代码以便排查。", process.ExitCode, kind);
            }
            using var document = JsonDocument.Parse(json);
            var text = document.RootElement.GetProperty("text").GetString();
            if (string.IsNullOrWhiteSpace(text)) return Failed(request, "本地模型未返回译文。");
            return new TranslationResult { Ok = true, Text = text, Channel = Channel, DetectedSource = request.Source, Target = request.Target };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(request, "离线翻译超时，请缩短文本后重试。");
        }
        catch (Exception ex) when (ex is IOException or JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Failed(request, "无法使用离线模型，请在设置中检查安装状态。");
        }
        finally
        {
            try { if (process.Id != 0 && !process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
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
