using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TYSearch.Translate;

public sealed record VerifiedDownloadSpec(string Url, long Size, string? Sha256 = null, string? Md5ETag = null);
public sealed record VerifiedDownloadResult(string FilePath, string Sha256, string Verification);

/// <summary>Explicit setup downloads only; completed chunks survive cancellation and retries.</summary>
public sealed class VerifiedDownloader
{
    public const int ChunkSize = 256 * 1024;
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly HttpClient _http;
    private readonly int _parallel, _attempts;
    private readonly TimeSpan _timeout;

    public VerifiedDownloader(HttpClient? httpClient = null, int maxParallel = 8, int maxAttempts = 3,
        TimeSpan? requestTimeout = null)
    {
        _http = httpClient ?? SharedClient;
        _parallel = Math.Clamp(maxParallel, 1, 8);
        _attempts = Math.Clamp(maxAttempts, 1, 5);
        _timeout = TimeSpan.FromMilliseconds(Math.Clamp((requestTimeout ?? TimeSpan.FromSeconds(30)).TotalMilliseconds, 10, 30000));
    }

    public static void ValidateSource(VerifiedDownloadSpec source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !string.IsNullOrEmpty(uri.UserInfo) || source.Size <= 0 || source.Size > 16L * 1024 * 1024 * 1024)
            throw new ArgumentException("下载地址或预期文件大小无效。");
        if (source.Sha256 is not null && !IsHex(source.Sha256, 64))
            throw new ArgumentException("预期 SHA-256 格式无效。");
        if (source.Md5ETag is not null && !IsHex(NormalizeMd5(source.Md5ETag), 32))
            throw new ArgumentException("预期上游 MD5 ETag 格式无效。");
        if (source.Sha256 is null && source.Md5ETag is null)
            throw new InvalidOperationException("尚无可信的上游校验值，暂不能下载此文件。");
    }

    public async Task<VerifiedDownloadResult> DownloadAsync(VerifiedDownloadSpec source, string destination,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        ValidateSource(source);
        cancellationToken.ThrowIfCancellationRequested();
        destination = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        SafePath(parent, Path.GetFileName(destination));
        string cache = destination + ".parts";
        Directory.CreateDirectory(cache);
        RejectLink(cache);
        // One writer per final file; another installation fails without damaging its cache.
        await using var cacheLock = new FileStream(SafePath(cache, ".download.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var existing = await VerifyAsync(source, destination, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            await WriteManifestAsync(source, existing, cancellationToken).ConfigureAwait(false);
            progress?.Report("文件校验完成：100%（使用已下载文件）");
            return existing;
        }

        string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(source))));
        string generation = SafePath(cache, identity);
        Directory.CreateDirectory(generation);
        await File.WriteAllTextAsync(SafePath(generation, "source.json"), JsonSerializer.Serialize(source), cancellationToken).ConfigureAwait(false);
        int chunks = checked((int)((source.Size + ChunkSize - 1) / ChunkSize));
        long complete = 0;
        int lastPercent = -1;
        progress?.Report("下载准备：按 256KB 分块，最多 8 路并行，可断点续传。");
        await Parallel.ForEachAsync(Enumerable.Range(0, chunks), new ParallelOptions
        {
            MaxDegreeOfParallelism = _parallel, CancellationToken = cancellationToken
        }, async (index, token) =>
        {
            long start = (long)index * ChunkSize;
            int length = (int)Math.Min(ChunkSize, source.Size - start);
            string part = SafePath(generation, $"{index:D6}.part");
            if (!await ValidPartAsync(part, length, token).ConfigureAwait(false))
            {
                byte[] bytes = await FetchChunkAsync(source, start, length, token).ConfigureAwait(false);
                await File.WriteAllBytesAsync(SafePath(generation, $"{index:D6}.tmp"), bytes, token).ConfigureAwait(false);
                File.Move(SafePath(generation, $"{index:D6}.tmp"), part, true);
                string hash = Convert.ToHexString(SHA256.HashData(bytes));
                await File.WriteAllTextAsync(SafePath(generation, $"{index:D6}.hash.tmp"), hash, token).ConfigureAwait(false);
                File.Move(SafePath(generation, $"{index:D6}.hash.tmp"), SafePath(generation, $"{index:D6}.sha256"), true);
            }
            long done = Interlocked.Add(ref complete, length);
            int percent = (int)(done * 100 / source.Size);
            int prior;
            do { prior = Volatile.Read(ref lastPercent); if (percent <= prior) break; }
            while (Interlocked.CompareExchange(ref lastPercent, percent, prior) != prior);
            if (percent > prior) progress?.Report($"下载进度：{percent}%（{done / 1024:N0}/{source.Size / 1024:N0} KB）");
        }).ConfigureAwait(false);

        string assembly = SafePath(generation, "assembled.tmp");
        progress?.Report("下载完成，正在合并并校验完整文件。");
        await using (var output = new FileStream(assembly, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
        {
            for (int i = 0; i < chunks; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var part = new FileStream(SafePath(generation, $"{i:D6}.part"), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                await part.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        var verified = await VerifyAsync(source, assembly, cancellationToken).ConfigureAwait(false);
        if (verified is null)
        {
            File.Delete(assembly);
            // Never endlessly reuse a complete but incorrect upstream generation.
            for (int i = 0; i < chunks; i++)
            {
                File.Delete(SafePath(generation, $"{i:D6}.part"));
                File.Delete(SafePath(generation, $"{i:D6}.sha256"));
            }
            throw new InvalidDataException("下载文件的完整性校验失败，原文件已保留。");
        }
        cancellationToken.ThrowIfCancellationRequested();
        SafePath(parent, Path.GetFileName(destination));
        verified = verified with { FilePath = destination };
        // Stage provenance before publication; each rename stays on the same volume.
        await WriteManifestAsync(source, verified, cancellationToken).ConfigureAwait(false);
        File.Move(assembly, destination, true);
        progress?.Report(source.Sha256 is not null ? "SHA-256 校验完成：100%。" : "上游 MD5 ETag 校验完成：100%；已另行计算本地 SHA-256。");
        return verified;
    }

    private async Task<byte[]> FetchChunkAsync(VerifiedDownloadSpec source, long start, int length, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(_timeout);
            var token = budget.Token;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
                request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                if (source.Md5ETag is not null)
                    request.Headers.IfMatch.Add(new EntityTagHeaderValue('"' + NormalizeMd5(source.Md5ETag) + '"'));
                var pending = _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                HttpResponseMessage response;
                try { response = await pending.WaitAsync(token).ConfigureAwait(false); }
                catch
                {
                    _ = pending.ContinueWith(task =>
                    {
                        if (task.Status == TaskStatus.RanToCompletion) task.Result.Dispose();
                        else if (task.IsFaulted) _ = task.Exception;
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }
                using (response)
                {
                    if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
                        throw new HttpRequestException("下载服务器暂时不可用。");
                    var range = response.Content.Headers.ContentRange;
                    if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes"
                        || range.From != start || range.To != start + length - 1 || range.Length != source.Size
                        || response.Content.Headers.ContentEncoding.Any(e => e != "identity")
                        || response.Content.Headers.ContentLength is long size && size != length)
                        throw new InvalidDataException("服务器未返回正确的 HTTP Range 分块，请稍后重试。");
                    if (source.Md5ETag is not null && (response.Headers.ETag is not { IsWeak: false } etag
                        || !etag.Tag.Trim('"').Equals(NormalizeMd5(source.Md5ETag), StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("服务器 ETag 与固定的上游 MD5 不一致。");
                    using var stream = await response.Content.ReadAsStreamAsync(token).WaitAsync(token).ConfigureAwait(false);
                    var bytes = new byte[length];
                    int read = 0;
                    while (read < length)
                    {
                        int count = await stream.ReadAsync(bytes.AsMemory(read), token).AsTask().WaitAsync(token).ConfigureAwait(false);
                        if (count == 0) throw new IOException("下载分块提前结束。");
                        read += count;
                    }
                    if (await stream.ReadAsync(new byte[1], token).AsTask().WaitAsync(token).ConfigureAwait(false) != 0)
                        throw new InvalidDataException("下载分块超过预期大小。");
                    return bytes;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (attempt >= _attempts) throw new IOException("分块下载失败或超时，已保留可续传缓存。", ex);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> ValidPartAsync(string part, int length, CancellationToken token)
    {
        string sidecar = Path.ChangeExtension(part, ".sha256");
        RejectLink(part); RejectLink(sidecar);
        if (!File.Exists(part) || new FileInfo(part).Length != length || !File.Exists(sidecar)
            || new FileInfo(sidecar).Length != 64) return false;
        string expected = await File.ReadAllTextAsync(sidecar, token).ConfigureAwait(false);
        if (!IsHex(expected, 64)) return false;
        return (await HashAsync(part, SHA256.Create(), token).ConfigureAwait(false)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<VerifiedDownloadResult?> VerifyAsync(VerifiedDownloadSpec source, string path, CancellationToken token)
    {
        RejectLink(path);
        if (!File.Exists(path) || new FileInfo(path).Length != source.Size) return null;
        string sha = await HashAsync(path, SHA256.Create(), token).ConfigureAwait(false);
        if (source.Sha256 is not null && !sha.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
        if (source.Md5ETag is not null && !(await HashAsync(path, MD5.Create(), token).ConfigureAwait(false))
            .Equals(NormalizeMd5(source.Md5ETag), StringComparison.OrdinalIgnoreCase)) return null;
        return new(path, sha, source.Sha256 is not null ? "pinned-sha256" : "upstream-md5-etag");
    }

    private static async Task<string> HashAsync(string path, HashAlgorithm algorithm, CancellationToken token)
    {
        using (algorithm)
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
            return Convert.ToHexString(await algorithm.ComputeHashAsync(stream, token).ConfigureAwait(false)).ToLowerInvariant();
    }

    private static async Task WriteManifestAsync(VerifiedDownloadSpec source, VerifiedDownloadResult result, CancellationToken token)
    {
        string parent = Path.GetDirectoryName(result.FilePath)!;
        string name = Path.GetFileName(result.FilePath) + ".verification.json";
        string final = SafePath(parent, name), temporary = SafePath(parent, name + ".tmp");
        var manifest = new { source.Url, source.Size, expectedSha256 = source.Sha256, expectedUpstreamMd5ETag = source.Md5ETag,
            computedSha256 = result.Sha256, verifiedBy = result.Verification };
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(manifest, ModelManager.JsonOptions), token).ConfigureAwait(false);
        File.Move(temporary, final, true);
    }

    private static string SafePath(string root, string relative)
    {
        RejectLink(root);
        return ModelManager.SafeFile(root, relative);
    }
    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("下载目录或文件不能是链接。");
    }
    private static bool IsHex(string value, int length) => Regex.IsMatch(value, "\\A[0-9a-fA-F]{" + length + "}\\z");
    private static string NormalizeMd5(string value) => value.Trim('"');
}
