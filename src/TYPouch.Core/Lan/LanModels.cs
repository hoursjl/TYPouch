using System.Text.Json.Serialization;

namespace TYPouch.Core.Lan;

public enum LanProtocol { Native, Ipmsg, Nwt }
public sealed record LanPeer(string Id, string Name, string Address, int Port, DateTimeOffset LastSeenUtc)
{
    public LanProtocol Protocol { get; init; }
    public bool SupportsUtf8 { get; init; }
    public string? ProtocolVersion { get; init; }
    public string? User { get; init; }
    public string? Host { get; init; }
    public bool CanForceSend => Protocol == LanProtocol.Native;
    public string ProtocolLabel => Protocol switch { LanProtocol.Native => "TYPouch", LanProtocol.Nwt => "内网通", _ => "飞秋 / 飞鸽 (IPMSG)" };
}
public enum FileConflictPolicy { KeepBoth, Replace }
public sealed record ExistingFileIdentity(string Path, long Length, long ModifiedUtcTicks)
{
    public static ExistingFileIdentity Capture(string path)
    {
        var file = new FileInfo(System.IO.Path.GetFullPath(path));
        return new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
    }
}
public sealed record ReceiveDecision(string Directory, string? SingleFileName = null)
{
    public FileConflictPolicy ConflictPolicy { get; init; }
    public ExistingFileIdentity? ExistingFile { get; init; }
    public bool Skip { get; init; }
}
public sealed record TransferOffer(string Id, LanPeer Sender, TransferManifest Manifest, bool Forced);
public sealed record TransferProgress(string Id, string PeerId, bool Incoming, long Bytes, long TotalBytes,
    string? CurrentFile, long FileBytes, long FileTotalBytes, string State, string? SavedPath = null, bool Forced = false)
{
    public double? BytesPerSecond { get; init; }
}
public sealed record TransferEntry(string RelativePath, long Length, bool IsDirectory)
{
    [JsonIgnore] public string? SourcePath { get; init; }
    public DateTimeOffset? ModifiedUtc { get; init; }
}

public sealed class TransferManifest
{
    public const int MaximumEntries = 20000;
    public const long MaximumTotalBytes = 8L * 1024 * 1024 * 1024 * 1024;
    public IReadOnlyList<TransferEntry> Entries { get; }
    public long TotalBytes => Entries.Sum(e => e.Length);
    public TransferManifest(IReadOnlyList<TransferEntry> entries)
    {
        if (entries is null || entries.Count == 0 || entries.Count > MaximumEntries) throw new InvalidDataException("Invalid manifest entry count.");
        var names = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in entries)
        {
            SafePaths.ValidateRelative(entry.RelativePath);
            if (entry.Length < 0 || (entry.IsDirectory && entry.Length != 0) || entry.Length > MaximumTotalBytes - total)
                throw new InvalidDataException("Invalid manifest size.");
            total += entry.Length;
            if (!names.TryAdd(entry.RelativePath, entry.IsDirectory)) throw new InvalidDataException("Duplicate manifest path.");
        }
        foreach (var entry in entries)
        {
            var parts = entry.RelativePath.Split('/');
            for (var n = 1; n < parts.Length; n++)
                if (names.TryGetValue(string.Join('/', parts.Take(n)), out var directory) && !directory)
                    throw new InvalidDataException("A file cannot contain another entry.");
        }
        Entries = Array.AsReadOnly(entries.ToArray());
    }
    public static TransferManifest FromPaths(IEnumerable<string> paths)
    {
        var entries = new List<TransferEntry>();
        foreach (var input in paths)
        {
            var full = Path.GetFullPath(input).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            SafePaths.CheckExistingAncestors(full);
            var rootName = Path.GetFileName(full);
            Add(full, rootName);
        }
        return new TransferManifest(entries);

        void Add(string full, string relative)
        {
            if (entries.Count >= MaximumEntries) throw new InvalidDataException("Too many transfer entries.");
            SafePaths.CheckExistingAncestors(full);
            var attributes = File.GetAttributes(full);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            entries.Add(new TransferEntry(relative, isDirectory ? 0 : new FileInfo(full).Length, isDirectory) { SourcePath = full, ModifiedUtc = File.GetLastWriteTimeUtc(full) });
            if (isDirectory)
                foreach (var child in Directory.EnumerateFileSystemEntries(full)) Add(child, relative + "/" + Path.GetFileName(child));
        }
    }
}

internal static class SafePaths
{
    public static void ValidateRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || path.Contains('\\') || Path.IsPathRooted(path))
            throw new InvalidDataException("Invalid relative path.");
        foreach (var component in path.Split('/')) ValidateName(component);
    }
    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c))) throw new InvalidDataException("Invalid file name.");
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException("Reserved file name.");
    }
    public static void CheckExistingAncestors(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse points are not allowed."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    public static string SenderDirectory(string root, LanPeer sender)
    {
        // Older senders only provide a display name. Treat either value as a single path component.
        var name = new string((sender.Host ?? sender.Name).Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray())
            .Trim().TrimEnd(' ', '.');
        if (name.Length == 0) name = "未知电脑";
        try { ValidateName(name.Split('.')[0].TrimEnd(' ')); }
        catch (InvalidDataException) { name = "_" + name; }
        return Under(root, name);
    }

    public static string Under(string root, string relative)
    {
        ValidateRelative(relative);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Path escapes receive root.");
        CheckExistingAncestors(full);
        return full;
    }
}

