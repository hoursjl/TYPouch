using System.IO;
using System.Text;

namespace TYPouch.App.Services;

internal sealed record OnlineDiagnosticLog(string Name, string Text, bool Truncated);

internal static class OnlineDiagnosticLogs
{
    internal const int BytesPerLog = 8 * 1024;
    private static readonly string[] Families = ["app", "flying-mouse"];

    internal static async Task<OnlineDiagnosticLog[]> ReadAsync(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(directory) || !SafeEntry(directory, FileAttributes.Directory)) return [];
        var logs = new List<OnlineDiagnosticLog>(Families.Length);
        foreach (string family in Families)
        {
            int remaining = BytesPerLog;
            bool truncated = false;
            var chunks = new Stack<string>();
            for (int rotation = 0; rotation <= 3 && remaining > 0; rotation++)
            {
                token.ThrowIfCancellationRequested();
                string name = rotation == 0 ? $"{family}.log" : $"{family}.{rotation}.log";
                string file = Path.Combine(directory, name);
                if (!SafeEntry(file, 0)) continue;
                try
                {
                    await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                    // Read a bounded tail and discard partial lines at each end.
                    long length = stream.Length;
                    long start = Math.Max(0, length - remaining);
                    stream.Position = start;
                    byte[] bytes = new byte[(int)(length - start)];
                    int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
                    int first = start == 0 ? 0 : Array.IndexOf(bytes, (byte)'\n', 0, count) + 1;
                    int last = count == 0 ? -1 : Array.LastIndexOf(bytes, (byte)'\n', count - 1, count);
                    truncated |= start > 0 || last + 1 < count || count < bytes.Length;
                    if (start > 0) remaining = 0;
                    if (start > 0 && first == 0 || last < first) continue;
                    string text = Encoding.UTF8.GetString(bytes, first, last - first + 1);
                    int size = Encoding.UTF8.GetByteCount(text);
                    if (size > last - first + 1) { truncated = true; continue; }
                    chunks.Push(text);
                    remaining -= last - first + 1;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { truncated = true; }
            }
            if (chunks.Count > 0) logs.Add(new($"{family}.log", string.Concat(chunks), truncated || remaining <= 0));
        }
        return logs.ToArray();
    }

    internal static bool IsValid(OnlineDiagnosticLog[]? logs) => logs is { Length: <= 2 } &&
        logs.All(log => log is not null && (log.Name is "app.log" or "flying-mouse.log") &&
            log.Text is not null && Encoding.UTF8.GetByteCount(log.Text) <= BytesPerLog)
        && logs.Select(log => log.Name).Distinct(StringComparer.Ordinal).Count() == logs.Length;

    private static bool SafeEntry(string path, FileAttributes required)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return !attributes.HasFlag(FileAttributes.ReparsePoint) && (attributes & FileAttributes.Directory) == required;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
