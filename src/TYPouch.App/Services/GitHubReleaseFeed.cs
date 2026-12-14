using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using TYPouch.App.Config;
using TYPouch.App.Screenshot;

namespace TYPouch.App.Services;

internal sealed record ReleaseAsset(string Name, long Bytes, string Sha256, Uri Uri);
internal sealed record AppRelease(Version Version, ReleaseAsset Installer);
internal sealed record ComponentRelease(Version Version, ReleaseAsset Archive, string ManifestSha256, string? RuntimeSha256);

internal sealed class GitHubReleaseFeed(HttpClient? http = null, string? downloadRoot = null)
{
    internal const string ReleasesUrl = "https://github.com/hoursjl/TYPouch-Release/releases";
    private const int MaxCatalogBytes = 64 * 1024;
    private const long MaxAssetBytes = 512L * 1024 * 1024;
    private const string ComponentsTag = "components";
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(30);
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly HttpClient _http = http ?? SharedClient;
    private readonly string _root = downloadRoot ?? Path.Combine(AppPaths.Current.DataDirectory, "updates");

    internal async Task<AppRelease> GetAppAsync(CancellationToken token)
    {
        using var catalog = await ReadCatalogAsync(new Uri(ReleasesUrl + "/latest/download/typouch-update-win-x64.json"), token)
            .ConfigureAwait(false);
        var root = catalog.RootElement;
        if (ReadString(root, "channel") != "stable") throw InvalidCatalog();
        var version = ReadVersion(root, "version");
        string name = $"TYPouch-{version}-Light-Setup-win-x64.exe";
        return new(version, ReadAsset(Property(root, "installer"), "v" + version, name));
    }

    internal async Task<ComponentRelease> GetComponentAsync(string id, CancellationToken token)
    {
        if (id is not ("ocr" or "opus-mt-en-zh" or "opus-mt-zh-en"))
            throw new ArgumentException("Unknown component.", nameof(id));
        using var catalog = await ReadCatalogAsync(AssetUri(ComponentsTag, "typouch-components-win-x64.json"), token)
            .ConfigureAwait(false);
        var components = Property(catalog.RootElement, "components");
        var component = Property(components, id);
        var version = ReadVersion(component, "version");
        var name = $"TYPouch-{id}-{version}-win-x64.zip";
        string? runtime = null;
        if (id != "ocr")
        {
            runtime = ReadSha256(component, "runtimeSha256");
            string other = id == "opus-mt-en-zh" ? "opus-mt-zh-en" : "opus-mt-en-zh";
            if (runtime != ReadSha256(Property(components, other), "runtimeSha256")) throw InvalidCatalog();
        }
        return new(version, ReadAsset(Property(component, "archive"), ComponentsTag, name),
            ReadSha256(component, "manifestSha256"), runtime);
    }

    internal async Task<ReleaseDownload> DownloadAsync(ReleaseAsset asset, IProgress<string>? progress, CancellationToken token)
    {
        var directory = Path.Combine(_root, "download-" + Guid.NewGuid().ToString("N"));
        if (!OfflineOcrPack.IsLocalNormalPath(directory)) throw new IOException("更新目录必须位于本机普通目录。");
        Directory.CreateDirectory(directory);
        var download = new ReleaseDownload(Path.Combine(directory, asset.Name));
        try
        {
            using var response = await OpenAsync(asset.Uri, token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != asset.Bytes)
                throw new InvalidDataException("下载文件大小与发布清单不符。");
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = new FileStream(download.FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long received = 0;
            int reported = -1;
            int count;
            while ((count = await ReadAsync(input, buffer, token).ConfigureAwait(false)) != 0)
            {
                received += count;
                if (received > asset.Bytes) throw new InvalidDataException("下载文件超过发布清单中的大小。");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                int percent = (int)(received * 100 / asset.Bytes);
                if (percent == reported) continue;
                progress?.Report($"正在下载… {percent}%");
                reported = percent;
            }
            if (received != asset.Bytes || Convert.ToHexString(hash.GetHashAndReset()) != asset.Sha256)
                throw new InvalidDataException("下载文件不完整或 SHA-256 校验失败。");
            await output.FlushAsync(token).ConfigureAwait(false);
            return download;
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

    internal static bool HasManifest(string directory, string name, string sha256)
    {
        var path = Path.Combine(directory, name);
        return OfflineOcrPack.IsLocalNormalPath(path) && File.Exists(path)
            && new FileInfo(path).Length <= 16 * 1024 * 1024
            && TYPouch.Translate.ModelManager.ComputeSha256(path) == sha256;
    }

    internal static bool IsUpdateAvailable(Version current, Version available) => available > current;

    private async Task<JsonDocument> ReadCatalogAsync(Uri uri, CancellationToken token)
    {
        try
        {
            using var response = await OpenAsync(uri, token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaxCatalogBytes) throw InvalidCatalog();
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var data = new byte[MaxCatalogBytes + 1];
            int received = 0, count;
            while ((count = await ReadAsync(input, data.AsMemory(received), token).ConfigureAwait(false)) != 0)
            {
                received += count;
                if (received > MaxCatalogBytes) throw InvalidCatalog();
            }
            var document = JsonDocument.Parse(data.AsMemory(0, received), new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out int level) && level == 1)
                return document;
            document.Dispose();
            throw InvalidCatalog();
        }
        catch (JsonException error) { throw InvalidCatalog(error); }
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri uri, CancellationToken token)
    {
        for (int redirects = 0; redirects <= 5; redirects++)
        {
            if (!IsReleaseUri(uri)) throw new InvalidDataException("更新链接超出 GitHub Releases 下载范围。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("TYPouch-Update/1");
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(NetworkTimeout);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("连接 GitHub 超时，请稍后重试。");
            }
            if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentEncoding.Count == 0)
                return response;
            using (response)
            {
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } target)
                {
                    uri = new Uri(uri, target);
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new IOException("GitHub 下载项暂不可用，请确认公开发布后重试。");
                throw new IOException($"GitHub 下载失败（HTTP {(int)response.StatusCode}）。");
            }
        }
        throw new IOException("GitHub 下载重定向次数过多。");
    }

    private static async ValueTask<int> ReadAsync(Stream input, Memory<byte> buffer, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(NetworkTimeout);
        try { return await input.ReadAsync(buffer, budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("GitHub 下载长时间无响应，请重试。");
        }
    }

    private static bool IsReleaseUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return false;
        return uri.Host switch
        {
            "github.com" => uri.AbsoluteUri.StartsWith(ReleasesUrl + "/", StringComparison.Ordinal),
            "release-assets.githubusercontent.com" or "objects.githubusercontent.com" => true,
            _ => false
        };
    }

    private static Uri AssetUri(string tag, string name) => new($"{ReleasesUrl}/download/{tag}/{name}");

    private static ReleaseAsset ReadAsset(JsonElement asset, string tag, string name)
    {
        var size = Property(asset, "bytes");
        if (ReadString(asset, "name") != name || size.ValueKind != JsonValueKind.Number ||
            !size.TryGetInt64(out long bytes) || bytes is < 1 or > MaxAssetBytes)
            throw InvalidCatalog();
        return new(name, bytes, ReadSha256(asset, "sha256"), AssetUri(tag, name));
    }

    private static Version ReadVersion(JsonElement element, string property)
    {
        string? text = ReadString(element, property);
        if (!Version.TryParse(text, out var version) || version.Build < 0 || version.Revision >= 0 || version.ToString(3) != text)
            throw InvalidCatalog();
        return version;
    }

    private static string ReadSha256(JsonElement element, string property)
    {
        string? hash = ReadString(element, property);
        if (hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit)) throw InvalidCatalog();
        return hash.ToUpperInvariant();
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : throw InvalidCatalog();

    private static string ReadString(JsonElement element, string name)
    {
        var property = Property(element, name);
        return property.ValueKind == JsonValueKind.String ? property.GetString()! : throw InvalidCatalog();
    }

    private static InvalidDataException InvalidCatalog(Exception? error = null) => new("GitHub 发布清单格式无效。", error);
}

internal sealed class ReleaseDownload(string path) : IDisposable
{
    internal string FilePath { get; } = path;
    internal bool KeepFile { get; set; }

    public void Dispose()
    {
        if (KeepFile) return;
        try
        {
            File.Delete(FilePath);
            Directory.Delete(Path.GetDirectoryName(FilePath)!);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
