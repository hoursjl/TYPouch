using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using TYPouch.App.Config;

namespace TYPouch.App.Screenshot;

internal sealed record OfflineOcrResult(bool Ok, string Text, string Language, string? Error = null, string? RawText = null)
{
    public bool NeedsOcrPack { get; init; }
}

// Bound each local OCR request in an owned process with cleanup and cancellation.
internal sealed class OfflineOcrService
{
    private readonly string _helperPath;
    private readonly string _temporaryRoot;
    private readonly TimeSpan _timeout;
    private readonly string? _rapidRuntimePath;
    private readonly string _rapidWorkerPath;
    private readonly string _engine;
    private readonly bool _useDefaultRuntime;
    private const int MaximumResponseCharacters = 2 * 1024 * 1024;

    public OfflineOcrService(string? helperPath = null, string? temporaryRoot = null, TimeSpan? timeout = null,
        string? rapidRuntimePath = null, string? rapidWorkerPath = null, string engine = "rapid")
    {
        _helperPath = Path.GetFullPath(helperPath ?? Path.Combine(AppContext.BaseDirectory, "Runtime", "ocr_worker.ps1"));
        _temporaryRoot = Path.GetFullPath(temporaryRoot ?? Path.Combine(AppPaths.Current.DataDirectory, "tmp"));
        _timeout = timeout ?? TimeSpan.FromSeconds(25);
        // Explicit WinRT helpers retain their original test and compatibility behavior.
        _rapidRuntimePath = rapidRuntimePath is not null ? Path.GetFullPath(rapidRuntimePath) :
            helperPath is null ? Path.Combine(AppContext.BaseDirectory, "Runtime", "Ocr") : null;
        _useDefaultRuntime = rapidRuntimePath is null && helperPath is null;
        _engine = engine;
        _rapidWorkerPath = Path.GetFullPath(rapidWorkerPath ?? Path.Combine(AppContext.BaseDirectory, "Runtime",
            engine == "wx" ? "ocr_wx_worker.py" : "ocr_rapid_worker.py"));
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public async Task<OfflineOcrResult> RecognizeAsync(BitmapSource image, CancellationToken cancellationToken)
    {
        if (!_useDefaultRuntime) return await RecognizeCoreAsync(image, _rapidRuntimePath, cancellationToken);
        await OfflineOcrPack.RuntimeGate.WaitAsync(cancellationToken);
        try { return await RecognizeCoreAsync(image, ResolveRuntime(), cancellationToken); }
        finally { OfflineOcrPack.RuntimeGate.Release(); }
    }

    internal static string ImportedRuntime => Path.Combine(AppPaths.Current.DataDirectory, "ocr-runtime");

    internal static string? ResolveRuntime()
    {
        foreach (string root in new[] { ImportedRuntime, Path.Combine(AppContext.BaseDirectory, "Runtime", "Ocr") })
            if (OfflineOcrPack.IsLocalNormalPath(root) && OfflineOcrPack.IsInstalled(root)) return root;
        return null;
    }

    private async Task<OfflineOcrResult> RecognizeCoreAsync(BitmapSource image, string? runtime, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine is not ("rapid" or "wx")) return Failure("文字识别引擎设置无效，请在截图设置中重新选择。");
        if (image.PixelWidth < 1 || image.PixelHeight < 1 || image.PixelWidth > 10000 || image.PixelHeight > 10000 ||
            (long)image.PixelWidth * image.PixelHeight > 16_000_000)
            return Failure("图片过大，请缩小截图范围后重试（最长边 10000 像素，总计 1600 万像素）。");
        if (!LocalNormalPath(_helperPath) || !LocalNormalPath(_temporaryRoot))
            return Failure("离线识别组件和临时目录必须位于本机普通目录，不能使用网络路径或目录链接。");
        var rapid = runtime is not null && Directory.Exists(runtime);
        if (!rapid && (_useDefaultRuntime || runtime is not null))
            return Failure("离线 OCR 未安装或组件不完整，请在「设置 → 截图」导入离线 OCR ZIP。") with { NeedsOcrPack = true };
        var executable = rapid ? Path.Combine(runtime!, "python.exe") :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        if (rapid && (!LocalNormalPath(runtime!) || !LocalNormalPath(_rapidWorkerPath) || !LocalNormalPath(executable) ||
            !File.Exists(executable) || !File.Exists(_rapidWorkerPath)))
            return Failure("离线 OCR 组件不完整，请在「设置 → 截图」重新导入。");
        if (!rapid && !File.Exists(_helperPath)) return Failure("离线文字识别组件缺失，请重新安装 TYPouch。");
        var source = image.IsFrozen ? image : image.Clone();
        source.Freeze();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var token = deadline.Token;
        var directory = Path.Combine(_temporaryRoot, "ocr-" + Guid.NewGuid().ToString("N"));
        Process? process = null;
        try
        {
            Directory.CreateDirectory(directory);
            if (!LocalNormalPath(directory)) return Failure("无法创建安全的本机识别临时目录。");
            var path = Path.Combine(directory, "capture.png");
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoder.Save(file);
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (new FileInfo(path).Length > 16 * 1024 * 1024) return Failure("截图文件过大，请缩小范围后重试。");
            var info = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false), WorkingDirectory = directory
            };
            var arguments = rapid ? new[] { "-I", "-B", _rapidWorkerPath, "--ImageRoot", directory } :
                new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-STA", "-ExecutionPolicy", "Bypass", "-File", _helperPath, "-ImageRoot", directory };
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);
            info.Environment["TEMP"] = directory;
            info.Environment["TMP"] = directory;
            if (_engine == "wx")
            {
                info.Environment["APPDATA"] = directory;
                info.Environment["LOCALAPPDATA"] = directory;
            }
            process = new Process { StartInfo = info };
            if (!process.Start()) return Failure("无法启动离线文字识别，请稍后重试。");
            var stdout = ReadBoundedAsync(process.StandardOutput, MaximumResponseCharacters, token);
            var stderr = ReadBoundedAsync(process.StandardError, 16384, token);
            // Observe read failures even if a misbehaving helper subsequently needs termination.
            _ = stdout.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderr.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { op = "recognize", imagePath = path }).AsMemory(), token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            var text = await stdout.ConfigureAwait(false);
            if (rapid && process.ExitCode != 0 && string.IsNullOrWhiteSpace(text))
                return Failure($"本地 OCR 引擎运行失败（退出码 0x{unchecked((uint)process.ExitCode):X8}），请重新安装或缩小截图范围重试。");
            if (!string.IsNullOrWhiteSpace(await stderr.ConfigureAwait(false))) return Failure("离线文字识别未能完成，请稍后重试。");
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.GetProperty("ok").GetBoolean() && process.ExitCode == 0)
            {
                token.ThrowIfCancellationRequested();
                var raw = root.GetProperty("text").GetString() ?? "";
                return new(true, OcrTextLayout.Rebuild(root, raw), root.GetProperty("language").GetString() ?? "", RawText: raw);
            }
            var kind = root.TryGetProperty("error", out var error) && error.TryGetProperty("kind", out var value) ? value.GetString() : null;
            return Failure(kind switch
            {
                "language_unavailable" => "Windows 未安装可用的离线 OCR 语言组件。请在系统语言设置中添加所需语言的文字识别组件后重试。",
                "initialization" => rapid ? "本地 OCR 引擎无法初始化，请重新安装 TYPouch。" :
                    "当前 Windows 无法使用离线文字识别，请检查系统 OCR 语言组件。",
                "image_limit" => "图片过大，请缩小截图范围后重试。",
                "timeout" => "离线文字识别超时，请缩小截图范围后重试。",
                _ => "离线文字识别未能完成，请缩小范围或稍后重试。"
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failure("离线文字识别超时，请缩小截图范围后重试。"); }
        catch (Exception) { return Failure("离线文字识别未能完成，请稍后重试。"); }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception) { /* Cleanup only targets this request's child process. */ }
                process.Dispose();
            }
            await CleanupDirectoryAsync(directory).ConfigureAwait(false);
        }
    }

    private static async Task CleanupDirectoryAsync(string directory)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!Directory.Exists(directory) || !LocalNormalPath(directory)) return;
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 3) return;
            }
            catch (Exception) { return; }
            // File scanners can briefly hold a completed request's directory.
            await Task.Delay(50 * (attempt + 1)).ConfigureAwait(false);
        }
    }

    private static OfflineOcrResult Failure(string message) => new(false, "", "", message);

    private static bool LocalNormalPath(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != Path.DirectorySeparatorChar) return false;
        try
        {
            var current = Path.GetPathRoot(path)!;
            if (new DriveInfo(current).DriveType == DriveType.Network) return false;
            foreach (var part in new[] { "" }.Concat(path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)))
            {
                if (part.Length > 0) current = Path.Combine(current, part);
                try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false; }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { break; }
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > limit) throw new InvalidDataException("OCR response limit exceeded.");
            output.Append(buffer, 0, read);
        }
        return output.ToString();
    }
}
