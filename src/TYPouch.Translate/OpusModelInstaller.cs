using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TYPouch.Translate;

/// <summary>Explicit setup only. Offline imports and inference never trigger downloads.</summary>
public sealed class OpusModelInstaller
{
    // Official archive pins were verified against the complete upstream downloads.
    public static IDictionary<string, VerifiedDownloadSpec> DefaultCatalog { get; } =
        new ConcurrentDictionary<string, VerifiedDownloadSpec>(new Dictionary<string, VerifiedDownloadSpec>
        {
            ["opus-mt-en-zh"] = new("https://object.pouta.csc.fi/Tatoeba-MT-models/eng-zho/opus-2020-07-17.zip", 288947487,
                "ab90e5583fa3ec46d8c5c50f106cbd65221978cd052c7e2059981439325ae24b"),
            ["opus-mt-zh-en"] = new("https://object.pouta.csc.fi/Tatoeba-MT-models/zho-eng/opus-2020-07-17.zip", 288654138,
                "9749101f963f552a270ff4de0c8b69c88f51c358d6b4cc87760aff2cffcf4067")
        });

    private static readonly (string Name, VerifiedDownloadSpec Source)[] RuntimeSources =
    {
        ("python-3.12.10-embed-amd64.zip", new("https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip", 11133606,
            "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3")),
        ("ctranslate2-4.6.0-cp312-cp312-win_amd64.whl", new("https://files.pythonhosted.org/packages/ec/4c/0ecd260233290bee4b2facec4d8e755e57d8781d68f276e1248433993c9f/ctranslate2-4.6.0-cp312-cp312-win_amd64.whl", 19470040,
            "511cdf810a5bf6a2cec735799e5cd47966e63f8f7688fdee1b97fed621abda00")),
        ("numpy-2.2.6-cp312-cp312-win_amd64.whl", new("https://files.pythonhosted.org/packages/36/fa/8c9210162ca1b88529ab76b41ba02d433fd54fecaf6feb70ef9f124683f1/numpy-2.2.6-cp312-cp312-win_amd64.whl", 12614190,
            "c1f9540be57940698ed329904db803cf7a402f3fc200bfe599334c9bd84a40b2")),
        ("sentencepiece-0.2.1-cp312-cp312-win_amd64.whl", new("https://files.pythonhosted.org/packages/2d/81/92df5673c067148c2545b1bfe49adfd775bcc3a169a047f5a0e6575ddaca/sentencepiece-0.2.1-cp312-cp312-win_amd64.whl", 1054671,
            "4cdc7c36234fda305e85c32949c5211faaf8dd886096c7cea289ddc12a2d02de")),
        ("PyYAML-6.0.2-cp312-cp312-win_amd64.whl", new("https://files.pythonhosted.org/packages/0c/e8/4f648c598b17c3d06e8753d7d13d57542b30d56e6c2dedf9c331ae56312e/PyYAML-6.0.2-cp312-cp312-win_amd64.whl", 156338,
            "7e7401d0de89a9a855c839bc697c079a4af81cf878373abd7dc625847d25cbd8")),
        ("setuptools-80.9.0-py3-none-any.whl", new("https://files.pythonhosted.org/packages/a3/dc/17031897dae0efacfea57dfd3a82fdd2a2aeb58e0ff71b77b87e44edc772/setuptools-80.9.0-py3-none-any.whl", 1201486,
            "062d34222ad13e0cc312a4c02d73f059e86a4acbfbdea8f8f76b28c99f306922"))
    };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InstallLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] RuntimeRequiredFiles =
    {
        "python.exe", "python312.dll", "python312.zip", "python312._pth", "ctranslate2/__init__.py",
        "numpy/__init__.py", "sentencepiece/__init__.py", "yaml/__init__.py", "pkg_resources/__init__.py"
    };
    private readonly ModelManager _models;
    private readonly string _worker;
    private readonly IDictionary<string, VerifiedDownloadSpec> _catalog;
    private readonly VerifiedDownloader _downloader;
    private readonly SemaphoreSlim _gate;

    public OpusModelInstaller(ModelManager models, string? workerPath = null,
        IDictionary<string, VerifiedDownloadSpec>? catalog = null, VerifiedDownloader? downloader = null)
    {
        _models = models ?? throw new ArgumentNullException(nameof(models));
        _worker = Path.GetFullPath(workerPath ?? Path.Combine(AppContext.BaseDirectory, "Runtime", "translate_worker.py"));
        _catalog = catalog ?? DefaultCatalog;
        _downloader = downloader ?? new VerifiedDownloader();
        _gate = InstallLocks.GetOrAdd(_models.RootDirectory, _ => new SemaphoreSlim(1, 1));
    }

    public async Task InstallAsync(string id, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        RequireDirection(id);
        if (!_catalog.TryGetValue(id, out var source)) throw new InvalidOperationException("模型不在下载目录中。");
        // Refuse unpinned model downloads before even considering a runtime download.
        VerifiedDownloader.ValidateSource(source);
        if (!File.Exists(_worker)) throw new InvalidOperationException("未找到随程序发布的模型转换 worker。");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        string? workspace = null;
        try
        {
            await EnsureRuntimeCoreAsync(progress, ct).ConfigureAwait(false);
            progress?.Report("阶段：下载官方 OPUS-MT 模型原包。");
            string archive = CacheFile(id + ".zip");
            var downloaded = await _downloader.DownloadAsync(source, archive, progress, ct).ConfigureAwait(false);
            workspace = CreateWorkspace();
            string raw = Path.Combine(workspace, "source"), pack = Path.Combine(workspace, "pack");
            Directory.CreateDirectory(raw); Directory.CreateDirectory(pack);
            progress?.Report("阶段：安全解压模型原包，不执行归档中的脚本。");
            await ExtractSafeAsync(archive, raw, false, ct).ConfigureAwait(false);
            progress?.Report("阶段：本地 CPU 转换为 CTranslate2 int8 模型（最长 120 秒）。");
            await RunPythonAsync(_models.ModelDirectory("runtime"), new[] { _worker, "--convert", raw, Path.Combine(pack, "model") },
                120, progress, ct).ConfigureAwait(false);
            RequireFile(pack, "model/model.bin"); RequireFile(pack, "model/config.json");
            RequireFile(pack, "model/source.spm"); RequireFile(pack, "model/target.spm");
            foreach (string notice in new[] { "LICENSE", "README.md" })
            {
                string? original = Directory.EnumerateFiles(raw, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(path => Path.GetFileName(path).Equals(notice, StringComparison.OrdinalIgnoreCase));
                if (original is null) throw new InvalidDataException("官方原包缺少许可证或说明文件。");
                File.Copy(original, ModelManager.SafeFile(pack, notice));
            }
            File.Copy(archive + ".verification.json", ModelManager.SafeFile(pack, "source-verification.json"));
            await WriteMetadataAsync(pack, new ModelInfo
            {
                Id = id, Name = id == "opus-mt-en-zh" ? "OPUS-MT English → Chinese" : "OPUS-MT Chinese → English",
                Pair = id == "opus-mt-en-zh" ? "en->zh" : "zh->en", Engine = "ctranslate2",
                SourceUrl = source.Url, License = "See LICENSE", SourceTokenizer = "model/source.spm",
                TargetTokenizer = "model/target.spm", TargetPrefix = id == "opus-mt-en-zh" ? ">>cmn_Hans<<" : null
            }, "model/model.bin", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            progress?.Report("阶段：全文件 SHA-256 校验并原子导入模型。");
            await ImportPackAsync(pack, id, ct).ConfigureAwait(false);
            progress?.Report($"模型安装完成：{id}；翻译推理完全离线。");
        }
        catch (InvalidDataException ex) { throw new IOException(ex.Message, ex); }
        finally { ModelManager.TryDelete(workspace); _gate.Release(); }
    }

    public async Task EnsureRuntimeAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await EnsureRuntimeCoreAsync(progress, ct).ConfigureAwait(false); }
        catch (InvalidDataException ex) { throw new IOException(ex.Message, ex); }
        finally { _gate.Release(); }
    }

    private async Task EnsureRuntimeCoreAsync(IProgress<string>? progress, CancellationToken ct)
    {
        if (await Task.Run(() => RuntimeValid(), ct).ConfigureAwait(false))
        {
            progress?.Report("运行库已安装且 SHA-256 校验通过。");
            return;
        }
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture
            != System.Runtime.InteropServices.Architecture.X64)
            throw new PlatformNotSupportedException("离线运行库目前仅支持 Windows x64。");
        string workspace = CreateWorkspace();
        try
        {
            string pack = Path.Combine(workspace, "runtime");
            Directory.CreateDirectory(pack);
            foreach (var item in RuntimeSources)
            {
                progress?.Report("阶段：准备运行库组件 " + item.Name);
                string archive = CacheFile(item.Name);
                await _downloader.DownloadAsync(item.Source, archive, progress, ct).ConfigureAwait(false);
                await ExtractSafeAsync(archive, pack, item.Name.EndsWith(".whl", StringComparison.Ordinal), ct).ConfigureAwait(false);
                string notice = ModelManager.SafeFile(pack, "download-checksums/" + item.Name + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(notice)!);
                File.Copy(archive + ".verification.json", notice);
            }
            await File.WriteAllTextAsync(ModelManager.SafeFile(pack, "python312._pth"),
                "python312.zip\n.\nimport site\n", new UTF8Encoding(false), ct).ConfigureAwait(false);
            // sitecustomize also protects callers that use -I without an explicit -B.
            await File.WriteAllTextAsync(ModelManager.SafeFile(pack, "sitecustomize.py"),
                "import sys\nsys.dont_write_bytecode = True\n", new UTF8Encoding(false), ct).ConfigureAwait(false);
            progress?.Report("阶段：隔离测试本地 Python、CT2、numpy、SentencePiece、PyYAML 和 pkg_resources。");
            const string probe = "import sys,ctranslate2,numpy,sentencepiece,yaml,pkg_resources; "
                + "assert sys.version_info[:3]==(3,12,10); assert hasattr(ctranslate2,'Translator'); "
                + "assert ctranslate2.__version__=='4.6.0'; assert numpy.__version__=='2.2.6'; "
                + "assert sentencepiece.__version__=='0.2.1'; assert yaml.__version__=='6.0.2'; "
                + "assert pkg_resources.get_distribution('setuptools').version=='80.9.0'; print('runtime-ok')";
            string output = await RunPythonAsync(pack, new[] { "-c", probe }, 30, progress, ct).ConfigureAwait(false);
            if (output.Trim() != "runtime-ok") throw new InvalidDataException("运行库导入测试未通过。");
            if (Directory.EnumerateFiles(pack, "*.pyc", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("运行库生成了未预期的 Python 缓存文件。");
            await WriteMetadataAsync(pack, new ModelInfo
            {
                Id = "runtime", Name = "Python 3.12.10 / CTranslate2 4.6.0 CPU", Engine = "python-runtime",
                SourceUrl = RuntimeSources[0].Source.Url, License = "See included Python and wheel licenses"
            }, "python.exe", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await ImportPackAsync(pack, "runtime", ct).ConfigureAwait(false);
            progress?.Report("离线运行库安装完成，所有文件已记录 SHA-256。");
        }
        finally { ModelManager.TryDelete(workspace); }
    }

    /// <summary>Import a direction ZIP, or a legacy direction folder, without network access.</summary>
    public Task ImportAsync(string sourceDir, string id, IProgress<string>? progress = null, CancellationToken ct = default) =>
        ImportCoreAsync(sourceDir, id, null, null, progress, ct);

    public Task ImportReleaseAsync(string archive, string id, string modelSha256, string runtimeSha256,
        IProgress<string>? progress = null, CancellationToken ct = default) =>
        ImportCoreAsync(archive, id, modelSha256, runtimeSha256, progress, ct);

    private async Task ImportCoreAsync(string sourceDir, string id, string? modelSha256, string? runtimeSha256,
        IProgress<string>? progress, CancellationToken ct)
    {
        RequireDirection(id);
        sourceDir = Path.GetFullPath(sourceDir);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        string? workspace = null;
        try
        {
            bool archive = File.Exists(sourceDir);
            if (archive)
            {
                if (!Path.GetExtension(sourceDir).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请选择离线翻译 ZIP 包。");
                workspace = CreateWorkspace();
                progress?.Report("阶段：解压离线 ZIP 包，不连接网络。");
                await Task.Run(() => ExtractSafeAsync(sourceDir, workspace, false, ct), ct).ConfigureAwait(false);
                sourceDir = File.Exists(Path.Combine(workspace, "model.json")) ? workspace : Path.Combine(workspace, id);
            }
            progress?.Report("阶段：离线校验所选模型包，不连接网络。");
            if (modelSha256 is not null && !MatchesManifest(sourceDir, modelSha256))
                throw new InvalidDataException("模型清单与 GitHub 发布目录不一致。");
            await ValidatePackAsync(sourceDir, id, ct).ConfigureAwait(false);
            string? runtime = new[] { Path.Combine(sourceDir, "runtime"), Path.Combine(Path.GetDirectoryName(sourceDir)!, "runtime") }
                .FirstOrDefault(path => (!archive || Path.GetFullPath(path).StartsWith(workspace! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    && File.Exists(Path.Combine(path, "model.json")));
            if (runtimeSha256 is not null && (runtime is null || !MatchesManifest(runtime, runtimeSha256)))
                throw new InvalidDataException("共用运行库清单与 GitHub 发布目录不一致。");
            var packs = new List<(string Directory, string Id)>();
            if (runtime is not null)
            {
                await ValidatePackAsync(runtime, "runtime", ct).ConfigureAwait(false);
                bool identical = await Task.Run(() => RuntimeValid() &&
                    ModelManager.ComputeSha256(Path.Combine(runtime, "model.json")) ==
                    ModelManager.ComputeSha256(Path.Combine(_models.ModelDirectory("runtime"), "model.json")), ct).ConfigureAwait(false);
                if (!identical) packs.Add((runtime, "runtime"));
            }
            else if (!await Task.Run(() => RuntimeValid(), ct).ConfigureAwait(false))
                throw new InvalidOperationException("缺少有效离线运行库。请将 runtime 文件夹放在所选模型文件夹内或同级，或先显式安装运行库；原模型未更改。");
            if (archive)
            {
                // Reject undeclared payloads before installing any component from a ZIP.
                var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var directory in new[] { sourceDir, runtime }.OfType<string>())
                    foreach (var relative in _models.ReadMetadataFrom(directory)!.Files.Append("model.json"))
                        allowed.Add(Path.GetRelativePath(workspace!, ModelManager.SafeFile(directory, relative)).Replace('\\', '/'));
                var actual = Directory.EnumerateFiles(workspace!, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(workspace!, file).Replace('\\', '/'));
                if (!allowed.SetEquals(actual)) throw new InvalidDataException("ZIP 包包含未声明文件或其他方向模型，请选择对应方向的完整包。");
            }
            ct.ThrowIfCancellationRequested();
            packs.Add((sourceDir, id));
            progress?.Report("阶段：安装模型和运行库，失败时恢复原安装。");
            var result = await Task.Run(() => _models.ImportPacks(packs), CancellationToken.None).ConfigureAwait(false);
            if (!result.Ok) throw new IOException(result.Error ?? "离线 ZIP 包导入失败。");
            progress?.Report("离线模型导入完成：" + id);
        }
        catch (InvalidDataException ex) { throw new IOException(ex.Message, ex); }
        finally { ModelManager.TryDelete(workspace); _gate.Release(); }
    }

    private static bool MatchesManifest(string directory, string expected)
    {
        var path = ModelManager.SafeFile(directory, "model.json");
        return File.Exists(path) && ModelManager.ComputeSha256(path).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private async Task ValidatePackAsync(string directory, string id, CancellationToken ct)
    {
        var info = _models.ReadMetadataFrom(directory);
        if (info is null || info.Id != id || info.Files is null || info.Checksums is null || info.Files.Count == 0
            || info.Files.Count != info.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count()
            || info.Engine != (id == "runtime" ? "python-runtime" : "ctranslate2"))
            throw new InvalidDataException("模型包元数据无效或与所选方向不符。");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("离线模型包不能是链接。");
        foreach (string relative in info.Files)
        {
            ct.ThrowIfCancellationRequested();
            string path = ModelManager.SafeFile(directory, relative);
            if (!File.Exists(path) || !info.Checksums.TryGetValue(relative, out string? expected) || expected is null || expected.Length != 64
                || !Convert.ToHexString(await HashAsync(path, ct).ConfigureAwait(false)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("模型包文件缺失或 SHA-256 校验失败。");
        }
        if (id == "runtime")
        {
            foreach (string relative in RuntimeRequiredFiles)
                if (!info.Files.Contains(relative, StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException("运行库缺少必要文件。");
            if (!EnumeratePayloadFiles(directory).ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(info.Files)) throw new InvalidDataException("运行库存在未列入校验清单的文件。");
        }
        else
        {
            if (info.Pair != (id == "opus-mt-en-zh" ? "en->zh" : "zh->en")
                || !info.Files.Contains("model/model.bin", StringComparer.OrdinalIgnoreCase)
                || !info.Files.Contains(info.SourceTokenizer, StringComparer.OrdinalIgnoreCase)
                || !info.Files.Contains(info.TargetTokenizer, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("模型方向、模型文件或分词器元数据无效。");
        }
    }

    private bool RuntimeValid()
    {
        try
        {
            var info = _models.ReadMetadata("runtime");
            return info?.Engine == "python-runtime" && info.Files is not null
                && RuntimeRequiredFiles.All(file => info.Files.Contains(file, StringComparer.OrdinalIgnoreCase))
                && EnumeratePayloadFiles(_models.ModelDirectory("runtime")).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(info.Files)
                && _models.Validate("runtime") == ModelStatus.Valid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private async Task ImportPackAsync(string directory, string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // The existing atomic commit has no cancellation API; finish it once started.
        var result = await Task.Run(() => _models.Import(directory, id), CancellationToken.None).ConfigureAwait(false);
        if (!result.Ok) throw new IOException(result.Error ?? "离线模型包导入失败。");
    }

    private string CacheFile(string name)
    {
        string cache = Path.Combine(_models.RootDirectory, ".downloads");
        Directory.CreateDirectory(cache);
        return ModelManager.SafeFile(cache, name);
    }

    private string CreateWorkspace()
    {
        Directory.CreateDirectory(_models.RootDirectory);
        string directory = ModelManager.SafeFile(_models.RootDirectory, ".setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task WriteMetadataAsync(string directory, ModelInfo info, string primary, CancellationToken ct)
    {
        var files = EnumeratePayloadFiles(directory).OrderBy(relative => relative, StringComparer.Ordinal).ToList();
        var checksums = new Dictionary<string, string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (string relative in files)
        {
            string path = ModelManager.SafeFile(directory, relative);
            checksums[relative] = Convert.ToHexString(await HashAsync(path, ct).ConfigureAwait(false)).ToLowerInvariant();
            bytes = checked(bytes + new FileInfo(path).Length);
        }
        info = info with { Files = files, Checksums = checksums, Bytes = bytes, Sha256 = checksums[primary] };
        await File.WriteAllTextAsync(ModelManager.SafeFile(directory, "model.json"),
            JsonSerializer.Serialize(info, ModelManager.JsonOptions), new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        return await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
    }

    private static IEnumerable<string> EnumeratePayloadFiles(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("模型包目录不能是链接。");
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                string relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                string safe = ModelManager.SafeFile(root, relative);
                if (Directory.Exists(safe)) pending.Push(safe);
                else if (!relative.Equals("model.json", StringComparison.OrdinalIgnoreCase)) yield return relative;
            }
        }
    }

    private static async Task ExtractSafeAsync(string archive, string destination, bool wheel, CancellationToken ct)
    {
        const long maxExpanded = 4L * 1024 * 1024 * 1024;
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 50000) throw new InvalidDataException("归档文件数量过多。");
        long expanded = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            bool directory = name.EndsWith('/');
            name = name.TrimEnd('/');
            if (string.IsNullOrEmpty(name)) continue;
            if (name.Split('/').Any(part => part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || part.Any(char.IsControl) ||
                System.Text.RegularExpressions.Regex.IsMatch(part, @"\A(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)")))
                throw new InvalidDataException("归档含无效的 Windows 文件名。");
            // Wheel data categories map to the isolated interpreter prefix; scripts are never run.
            if (wheel && name.Split('/')[0].EndsWith(".data", StringComparison.Ordinal))
            {
                var segments = name.Split('/');
                if (segments.Length < 3 || segments[1] is not ("purelib" or "platlib" or "data"))
                {
                    if (directory) continue;
                    throw new InvalidDataException("运行库 wheel 含不支持的安装路径。");
                }
                name = string.Join('/', segments.Skip(2));
            }
            int kind = (entry.ExternalAttributes >> 16) & 0xF000;
            if (kind is not (0 or 0x8000 or 0x4000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("归档中不允许链接或特殊文件。");
            if (!names.Add(name)) throw new InvalidDataException("归档含重复或大小写冲突的文件名。");
            string path = ModelManager.SafeFile(destination, name);
            if (directory) { Directory.CreateDirectory(path); continue; }
            expanded = checked(expanded + entry.Length);
            if (expanded > maxExpanded || entry.Length > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("归档解压大小超过限制。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Cross-wheel collisions are rejected rather than silently replacing installed code.
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            using var input = entry.Open();
            var buffer = new byte[65536];
            long written = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                written += count;
                if (written > entry.Length) throw new InvalidDataException("归档条目超过声明长度。");
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
            if (written != entry.Length) throw new InvalidDataException("归档条目不完整。");
        }
    }

    private static async Task<string> RunPythonAsync(string runtime, IEnumerable<string> arguments,
        int timeoutSeconds, IProgress<string>? progress, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = ModelManager.SafeFile(runtime, "python.exe"), WorkingDirectory = runtime,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("-I"); start.ArgumentList.Add("-B");
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        start.Environment["OMP_NUM_THREADS"] = "2";
        using var process = new Process { StartInfo = start };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        bool started = false;
        try
        {
            started = process.Start();
            if (!started) throw new IOException("无法启动本地 Python 运行库。");
            process.StandardInput.Close();
            progress?.Report($"本地进程已启动：PID {process.Id}；最长 {timeoutSeconds} 秒。");
            Task<string> output = DrainAsync(process.StandardOutput, deadline.Token), errors = DrainAsync(process.StandardError, deadline.Token);
            Task exit = process.WaitForExitAsync(deadline.Token);
            var pending = new List<Task> { exit, output, errors };
            try
            {
                while (pending.Count > 0)
                {
                    Task completed = await Task.WhenAny(pending).WaitAsync(deadline.Token).ConfigureAwait(false);
                    // A failed pipe reader must abort now, before a blocked child reaches its deadline.
                    await completed.ConfigureAwait(false);
                    pending.Remove(completed);
                }
            }
            finally
            {
                foreach (Task task in pending)
                    _ = task.ContinueWith(done => { _ = done.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            if (process.ExitCode != 0) throw new InvalidOperationException("本地 Python 自检或模型转换失败，请检查运行库和模型原包。");
            return await output.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("本地 Python 自检或转换超时，已终止进程树。");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new IOException("无法启动本地 Python 运行库，请检查系统依赖和文件权限。", ex);
        }
        finally
        {
            deadline.Cancel();
            if (started)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { }
            }
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            if (text.Length + count > 65536) throw new InvalidDataException("本地进程输出超过限制。");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private static void RequireDirection(string id)
    {
        if (id is not ("opus-mt-en-zh" or "opus-mt-zh-en")) throw new ArgumentException("不支持的离线模型 ID。");
    }
    private static void RequireFile(string directory, string relative)
    {
        if (!File.Exists(ModelManager.SafeFile(directory, relative))) throw new InvalidDataException("转换输出缺少模型或分词器文件。");
    }
}
