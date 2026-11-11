using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TYSearch.Translate;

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
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    public string RootDirectory { get; }
    public ModelManager(string? root = null) => RootDirectory = Path.GetFullPath(root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TYsearch", "models"));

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
    // Staging prevents partial imports from damaging the last working installation.
    public (bool Ok, string? Error) Import(string sourceDirectory, string id)
    {
        string? staging = null, backup = null;
        try
        {
            var target = ModelDirectory(id);
            sourceDirectory = Path.GetFullPath(sourceDirectory);
            if (ValidateDirectory(sourceDirectory) != ModelStatus.Valid) return (false, "模型包缺失、元数据损坏或 SHA-256 校验失败。");
            var info = ReadMetadataFrom(sourceDirectory)!;
            if (!id.Equals(info.Id, StringComparison.Ordinal)) return (false, "模型 ID 与元数据不一致。");
            if (sourceDirectory.Equals(target, StringComparison.OrdinalIgnoreCase)) return (true, null);
            Directory.CreateDirectory(RootDirectory);
            staging = Path.Combine(RootDirectory, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            foreach (var relative in info.Files.Append("model.json"))
            {
                var destination = SafeFile(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(SafeFile(sourceDirectory, relative), destination);
            }
            if (ValidateDirectory(staging) != ModelStatus.Valid) return (false, "复制后校验失败，原模型已保留。");
            if (Directory.Exists(target))
            {
                backup = Path.Combine(RootDirectory, ".previous-" + Guid.NewGuid().ToString("N"));
                Directory.Move(target, backup);
            }
            try { Directory.Move(staging, target); staging = null; }
            catch
            {
                if (backup is not null) { Directory.Move(backup, target); backup = null; }
                throw;
            }
            return (true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return (false, "模型导入失败：" + ex.Message); }
        finally { TryDelete(staging); TryDelete(backup); }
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