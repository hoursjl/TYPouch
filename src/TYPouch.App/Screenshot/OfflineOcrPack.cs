using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TYPouch.App.Screenshot;

internal static class OfflineOcrPack
{
    private const string Manifest = "ocr-runtime.json";
    private const string OriginalManifestHash = "CE8973F8D4CAC0871E72DBB21BA40B600C9ECC55BDEBE1638D67777CB7BDF044";
    private static readonly string? ReleaseManifestHash = typeof(OfflineOcrPack).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == "OcrManifestSHA256")?.Value;
    private static readonly string[] RequiredFiles =
    [
        "python.exe", "python312.dll", "python312._pth",
        "site/rapidocr_onnxruntime/models/ch_PP-OCRv4_det_infer.onnx",
        "site/rapidocr_onnxruntime/models/ch_ppocr_mobile_v2.0_cls_infer.onnx",
        "site/rapidocr_onnxruntime/models/ch_PP-OCRv4_rec_infer.onnx",
        "wx/plugin/wxocr.dll", "wx/host/Weixin.exe", "wx/host/runtime/mmmojo_64.dll"
    ];

    internal static SemaphoreSlim RuntimeGate { get; } = new(1, 1);

    internal static bool IsInstalled(string root) => File.Exists(Path.Combine(root, Manifest)) &&
        RequiredFiles.All(file => File.Exists(Path.Combine(root, file)));

    internal static bool MatchesRelease(string root, string manifestHash, CancellationToken token)
    {
        if (!Services.GitHubReleaseFeed.HasManifest(root, Manifest, manifestHash) || !IsInstalled(root)) return false;
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, Manifest)));
        var files = document.RootElement.GetProperty("files").Deserialize<PackFile[]>() ?? throw InvalidPack();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(root, file.Path);
            if (!IsLocalNormalPath(path) || !File.Exists(path) || new FileInfo(path).Length != file.Bytes
                || !TYPouch.Translate.ModelManager.ComputeSha256(path).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal static async Task ImportAsync(string archivePath, string destination, CancellationToken token, string? onlineManifestHash = null)
    {
        destination = Path.GetFullPath(destination);
        if (!IsLocalNormalPath(destination)) throw new IOException("离线 OCR 目录必须位于本机普通目录。");
        await RuntimeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() => ExtractAndInstall(archivePath, destination, token, onlineManifestHash), token).ConfigureAwait(false);
        }
        finally { RuntimeGate.Release(); }
    }

    private static void ExtractAndInstall(string archivePath, string destination, CancellationToken token, string? onlineManifestHash)
    {
        using var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 512L * 1024 * 1024) throw InvalidPack();
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var metadata = archive.GetEntry(Manifest);
        if (metadata is null || metadata.Length is < 1 or > 1024 * 1024) throw InvalidPack();
        var manifestBytes = new byte[(int)metadata.Length];
        using (var stream = metadata.Open())
        {
            stream.ReadExactly(manifestBytes);
            if (stream.ReadByte() != -1) throw InvalidPack();
        }

        // The manifest is trusted independently of the archive because the payload contains executables.
        string digest = Convert.ToHexString(SHA256.HashData(manifestBytes));
        bool trusted = onlineManifestHash is not null
            ? digest.Equals(onlineManifestHash, StringComparison.OrdinalIgnoreCase)
            : digest.Equals(OriginalManifestHash, StringComparison.OrdinalIgnoreCase) ||
                digest.Equals(ReleaseManifestHash, StringComparison.OrdinalIgnoreCase);
        if (!trusted)
            throw new InvalidDataException("OCR ZIP 不是此版本支持的官方组件包，请使用随 TYPouch 发布的组件 ZIP。");
        using var document = JsonDocument.Parse(manifestBytes);
        if (document.RootElement.GetProperty("id").GetString() != "dual-ocr-v1-win-x64") throw InvalidPack();
        var files = document.RootElement.GetProperty("files").Deserialize<PackFile[]>() ?? throw InvalidPack();
        var byName = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!byName.TryAdd(name, entry) || ((entry.ExternalAttributes >> 16) & 0xF000) is not (0 or 0x8000) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0) throw InvalidPack();
        }
        if (byName.Count != files.Length + 1) throw InvalidPack();
        foreach (string required in RequiredFiles)
            if (!byName.ContainsKey(required)) throw InvalidPack();

        string stage = destination + ".import-" + Guid.NewGuid().ToString("N");
        string previous = stage + ".previous";
        try
        {
            Directory.CreateDirectory(stage);
            string prefix = stage + Path.DirectorySeparatorChar;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                string name = file.Path.Replace('\\', '/');
                if (!byName.TryGetValue(name, out var entry) || entry.Length != file.Bytes) throw InvalidPack();
                string target = Path.GetFullPath(Path.Combine(stage, name));
                if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw InvalidPack();
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                ExtractVerified(entry, target, file, token);
            }
            File.WriteAllBytes(Path.Combine(stage, Manifest), manifestBytes);
            token.ThrowIfCancellationRequested();
            if (!IsLocalNormalPath(destination)) throw new IOException("离线 OCR 目录已更改，请重试。");
            if (Directory.Exists(destination)) Directory.Move(destination, previous);
            try { Directory.Move(stage, destination); }
            catch
            {
                if (Directory.Exists(previous)) Directory.Move(previous, destination);
                throw;
            }
            TryClean(previous);
        }
        finally { TryClean(stage); }
    }

    private static void ExtractVerified(ZipArchiveEntry entry, string target, PackFile file, CancellationToken token)
    {
        using var source = entry.Open();
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long written = 0;
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            written += count;
            if (written > file.Bytes) throw InvalidPack();
            output.Write(buffer, 0, count);
            hash.AppendData(buffer, 0, count);
        }
        if (written != file.Bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw InvalidPack();
    }

    internal static bool IsLocalNormalPath(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            string root = Path.GetPathRoot(path)!;
            if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType == DriveType.Network) return false;
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            {
                try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false; }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static InvalidDataException InvalidPack() => new("OCR ZIP 文件不完整或校验失败，请重新获取官方组件包。");

    private static void TryClean(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed record PackFile(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("bytes")] long Bytes,
        [property: JsonPropertyName("sha256")] string Sha256);
}
