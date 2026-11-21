using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TYPouch.Translate;

public enum ModelStatus { NotInstalled, Valid, ChecksumMismatch, MetadataMissing }

public sealed record ModelInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Pair { get; init; } = "";
    public string Engine { get; init; } = "ctranslate2";
    public long Bytes { get; init; }
    public string Sha256 { get; init; } = "";
    public string? License { get; init; }
    public string? SourceUrl { get; init; }
    public List<string> Files { get; init; } = new();
    public Dictionary<string, string> Checksums { get; init; } = new();
    public string SourceTokenizer { get; init; } = "source.spm";
    public string TargetTokenizer { get; init; } = "target.spm";
    public string? TargetPrefix { get; init; }
}

// Every declared model and tokenizer file is checked before inference or installation.
public sealed class ModelManager
{
    internal SemaphoreSlim AccessGate { get; } = new(1, 1);
    internal event Action? Replacing;
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    public string RootDirectory { get; }
    public ModelManager(string? root = null) => RootDirectory = Path.GetFullPath(root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TYPouch", "models"));

    public string ModelDirectory(string id)
    {
        if (!Regex.IsMatch(id, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}\z"))
            throw new ArgumentException("Invalid model ID.", nameof(id));
        return Path.Combine(RootDirectory, id);
    }
    public IEnumerable<string> InstalledModelIds() => !Directory.Exists(RootDirectory)
        ? Array.Empty<string>() : Directory.EnumerateDirectories(RootDirectory)
            .Where(dir => !Path.GetFileName(dir).StartsWith('.') && File.Exists(Path.Combine(dir, "model.json")))
            .Select(Path.GetFileName).OfType<string>().ToArray();
    public ModelInfo? ReadMetadata(string id) => ReadMetadataFrom(ModelDirectory(id));
    public ModelInfo? ReadMetadataFrom(string directory)
    {
        try
        {
            var path = SafeFile(directory, "model.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<ModelInfo>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
    public ModelStatus Validate(string id)
    {
        try { return ValidateDirectory(ModelDirectory(id)); }
        catch (ArgumentException) { return ModelStatus.MetadataMissing; }
    }
    internal string? PackStamp(string id)
    {
        try
        {
            var directory = ModelDirectory(id);
            var info = ReadMetadata(id);
            if (info?.Files is null || info.Files.Count is < 1 or > 20000) return null;
            var stamp = new System.Text.StringBuilder(ComputeSha256(SafeFile(directory, "model.json")));
            foreach (var relative in info.Files)
            {
                var file = new FileInfo(SafeFile(directory, relative));
                if (!file.Exists) return null;
                stamp.Append('|').Append(relative).Append(':').Append(file.Length).Append(':')
                    .Append(file.LastWriteTimeUtc.Ticks).Append(':').Append(file.CreationTimeUtc.Ticks);
            }
            return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stamp.ToString())));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
    private ModelStatus ValidateDirectory(string directory)
    {
        try
        {
            var info = ReadMetadataFrom(directory);
            if (info is null || info.Files is null || info.Checksums is null) return ModelStatus.MetadataMissing;
            if (info.Files.Count == 0) return ModelStatus.NotInstalled;
            if (info.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != info.Files.Count) return ModelStatus.MetadataMissing;
            foreach (var relative in info.Files)
            {
                var file = SafeFile(directory, relative);
                if (!File.Exists(file)) return ModelStatus.NotInstalled;
                // Single-file legacy packs retain their primary checksum contract.
                var expected = info.Checksums.GetValueOrDefault(relative) ?? (info.Files.Count == 1 ? info.Sha256 : null);
                if (expected is null || !Regex.IsMatch(expected, @"\A[0-9a-fA-F]{64}\z")
                    || !ComputeSha256(file).Equals(expected, StringComparison.OrdinalIgnoreCase)) return ModelStatus.ChecksumMismatch;
            }
            return ModelStatus.Valid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ModelStatus.MetadataMissing; }
    }
    public (bool Ok, string? Error) Import(string sourceDirectory, string id) => ImportPacks([(sourceDirectory, id)]);

    public async Task RemoveAsync(string id, CancellationToken ct = default)
    {
        if (id is not ("opus-mt-en-zh" or "opus-mt-zh-en"))
            throw new ArgumentException("只能删除指定方向的翻译包。", nameof(id));
        await AccessGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string target = ModelDirectory(id);
            // Never traverse links while removing a pack, including links in its ancestors.
            for (string? current = target; current is not null; current = Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("翻译包目录不能包含链接。");
            if (!Directory.Exists(target)) return;
            var pending = new Stack<string>();
            pending.Push(target);
            while (pending.Count > 0)
                foreach (string path in Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    ct.ThrowIfCancellationRequested();
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new ArgumentException("翻译包目录不能包含链接。");
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                }
            ct.ThrowIfCancellationRequested();
            // Retire inference workers before Windows removes their mapped model files.
            Replacing?.Invoke();
            Directory.Delete(target, true);
        }
        finally { AccessGate.Release(); }
    }

    // Stage every component before committing; a model and its runtime roll back together.
    internal (bool Ok, string? Error) ImportPacks(IReadOnlyList<(string Directory, string Id)> packs)
    {
        AccessGate.Wait();
        var pending = new List<PendingImport>();
        bool committed = false;
        try
        {
            if (packs.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != packs.Count)
                return (false, "离线包包含重复组件。");
            foreach (var (directory, id) in packs)
            {
                string source = Path.GetFullPath(directory), target = ModelDirectory(id);
                if (ValidateDirectory(source) != ModelStatus.Valid) return (false, "模型包缺失、元数据损坏或 SHA-256 校验失败。");
                var info = ReadMetadataFrom(source)!;
                if (info.Id != id) return (false, "模型 ID 与元数据不一致。");
                if (source.Equals(target, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(RootDirectory);
                var item = new PendingImport(target, Path.Combine(RootDirectory, ".install-" + Guid.NewGuid().ToString("N")));
                pending.Add(item);
                Directory.CreateDirectory(item.Staging);
                foreach (var relative in info.Files.Append("model.json"))
                {
                    string destination = SafeFile(item.Staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(SafeFile(source, relative), destination);
                }
                if (ValidateDirectory(item.Staging) != ModelStatus.Valid) return (false, "复制后校验失败，原模型已保留。");
            }
            if (pending.Count > 0) Replacing?.Invoke();
            foreach (var item in pending)
            {
                if (Directory.Exists(item.Target))
                {
                    string backup = Path.Combine(RootDirectory, ".previous-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(item.Target, backup);
                    item.Backup = backup;
                }
                Directory.Move(item.Staging, item.Target);
                item.Installed = true;
            }
            committed = true;
            return (true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            string? recovery = null;
            foreach (var item in pending.AsEnumerable().Reverse())
            {
                try
                {
                    if (item.Installed) Directory.Delete(item.Target, true);
                    if (item.Backup is not null) { Directory.Move(item.Backup, item.Target); item.Backup = null; }
                }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    // Keep recovery copies when an external lock also prevents rollback.
                    recovery ??= item.Backup ?? item.Target;
                }
            }
            if (recovery is not null) return (false, "模型导入失败，原文件保留在备份目录，请关闭占用后重试：" + recovery);
            return (false, "模型导入失败：" + ex.Message);
        }
        finally
        {
            foreach (var item in pending) { TryDelete(item.Staging); if (committed) TryDelete(item.Backup); }
            AccessGate.Release();
        }
    }
    private sealed class PendingImport(string target, string staging)
    {
        internal string Target { get; } = target;
        internal string Staging { get; } = staging;
        internal string? Backup { get; set; }
        internal bool Installed { get; set; }
    }
    internal static string SafeFile(string directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':')
            || relative.Split('/', '\\').Any(p => p is ".." or "." or "")) throw new ArgumentException("Invalid model file path.");
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Model file escapes its directory.");
        for (var current = full; current.Length >= root.Length; current = Path.GetDirectoryName(current)!)
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Model packs cannot contain links.");
        return full;
    }
    internal static void TryDelete(string? directory)
    {
        try { if (directory is not null && Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
