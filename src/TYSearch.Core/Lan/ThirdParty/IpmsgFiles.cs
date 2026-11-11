using System.Globalization;
using System.Text;

namespace TYSearch.Core.Lan.ThirdParty;

public sealed record IpmsgFile(int Id, string Name, long Size, long Modified, uint Attributes)
{
    public bool IsDirectory => (Attributes & 0xff) == 2;
}

// File IDs are decimal in offers and hexadecimal in TCP download requests.
public static class IpmsgFiles
{
    public static IReadOnlyList<IpmsgFile> ParseOffer(string extra)
    {
        var files = new List<IpmsgFile>();
        var ids = new HashSet<int>();
        foreach (var entry in extra.Split('\a', StringSplitOptions.RemoveEmptyEntries))
        {
            if (files.Count >= TransferManifest.MaximumEntries) throw new InvalidDataException("Too many IPMSG files.");
            var first = entry.IndexOf(':');
            if (first < 1 || !int.TryParse(entry.AsSpan(0, first), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !ids.Add(id))
                throw new InvalidDataException("Invalid IPMSG file ID.");
            var name = new StringBuilder();
            var cursor = first + 1;
            while (cursor < entry.Length)
            {
                var character = entry[cursor++];
                if (character != ':') { name.Append(character); continue; }
                if (cursor < entry.Length && entry[cursor] == ':') { name.Append(':'); cursor++; continue; }
                break;
            }
            SafePaths.ValidateName(name.ToString());
            var fields = entry[cursor..].Split(':');
            if (fields.Length < 3 || !long.TryParse(fields[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) ||
                !long.TryParse(fields[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var modified) ||
                !uint.TryParse(fields[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var attributes) ||
                size is < 0 or > TransferManifest.MaximumTotalBytes || (attributes & 0xff) is not (1 or 2))
                throw new InvalidDataException("Invalid IPMSG file metadata.");
            files.Add(new(id, name.ToString(), size, modified, attributes));
        }
        if (files.Count == 0) throw new InvalidDataException("Empty IPMSG file offer.");
        _ = Manifest(files);
        return files;
    }

    public static TransferManifest Manifest(IReadOnlyList<IpmsgFile> files) => new(files.Select(f => new TransferEntry(f.Name, f.IsDirectory ? 0 : f.Size, f.IsDirectory)).ToArray());

    public static string EncodeOffer(IEnumerable<IpmsgFile> files) => string.Concat(files.Select(file =>
        FormattableString.Invariant($"{file.Id}:{file.Name.Replace(":", "::")}:{file.Size:x}:{file.Modified:x}:{file.Attributes:x}:\a")));

    public static (long Packet, int File, long Offset) ParseRequest(string body)
    {
        var fields = body.Split(':');
        if (fields.Length < 3 || !long.TryParse(fields[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var packet) || packet < 0 ||
            !int.TryParse(fields[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var file) || file < 0 ||
            !long.TryParse(fields[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var offset) || offset < 0)
            throw new InvalidDataException("Invalid IPMSG file request.");
        return (packet, file, offset);
    }
}
