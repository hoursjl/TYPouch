using System.IO;
using TYSearch.Core.Lan;

namespace TYSearch.App.Lan;

// Local authorization snapshots are independent of the bounded conversation history.
public sealed class LanOutboxItem
{
    public LanRecord Record { get; set; } = new();
    public LanPeer Peer { get; set; } = new("", "", "", 0, DateTimeOffset.MinValue);
    public List<TransferEntry> Entries { get; set; } = new();
    [System.Text.Json.Serialization.JsonRequired]
    public bool AttemptStarted { get; set; }

    public void Validate()
    {
        if (Record is null || Peer is null || Entries is null || !Record.IsFile || !Record.Outgoing ||
            !Guid.TryParse(Record.Id, out _) || string.IsNullOrWhiteSpace(Peer.Id) ||
            Record.PeerId != Peer.Id || Record.Protocol != Peer.Protocol || !Enum.IsDefined(Peer.Protocol) ||
            string.IsNullOrWhiteSpace(Record.SourcePath) || !Path.IsPathFullyQualified(Record.SourcePath))
            throw new InvalidDataException("Invalid local file queue entry.");
        if (Entries.Any(e => e is null)) throw new InvalidDataException("Invalid source fingerprint.");
        _ = new TransferManifest(Entries);
        if (Entries.Any(e => e.ModifiedUtc is null)) throw new InvalidDataException("Missing source fingerprint.");
    }

    public TransferManifest VerifySource()
    {
        var current = TransferManifest.FromPaths(new[] { Record.SourcePath! });
        var expected = Entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal).ToArray();
        var actual = current.Entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal).ToArray();
        if (expected.Length != actual.Length || expected.Where((e, i) =>
                e.RelativePath != actual[i].RelativePath || e.IsDirectory != actual[i].IsDirectory ||
                e.Length != actual[i].Length || e.ModifiedUtc != actual[i].ModifiedUtc).Any())
            throw new InvalidDataException("源文件或文件夹已变化，请重新确认后重试。");
        return current;
    }
}
