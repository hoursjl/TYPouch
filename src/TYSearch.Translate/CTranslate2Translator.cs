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
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { text = request.Text }).AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var json = await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) return Failed(request, "本地翻译引擎运行失败，请检查模型包和运行库。");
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
    private TranslationResult Failed(TranslationRequest request, string error) => new()
    {
        Ok = false, Error = error, Channel = Channel, DetectedSource = request.Source, Target = request.Target
    };
}
