using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TYPouch.Core.Lan;

internal sealed class LanFrame
{
    public int Version { get; set; } = 1;
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public string SenderId { get; set; } = "";
    public string? RecipientId { get; set; }
    public string Name { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ComputerName { get; set; }
    public int Port { get; set; }
    public string? Text { get; set; }
    public string? Status { get; set; }
    public string? Kind { get; set; }
    public string? SavedPath { get; set; }
    public bool Forced { get; set; }
    public TransferEntry[]? Entries { get; set; }
    public string? Hash { get; set; }
}

internal static class LanWire
{
    public const int MaximumControlBytes = 4 * 1024 * 1024;
    public static async Task WriteAsync(Stream stream, LanFrame frame, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > MaximumControlBytes) throw new InvalidDataException("Control frame exceeds limit.");
        var header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await stream.WriteAsync(header, deadline.Token); await stream.WriteAsync(bytes, deadline.Token);
    }
    public static async Task<LanFrame> ReadAsync(Stream stream, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        var header = new byte[4]; await stream.ReadExactlyAsync(header, deadline.Token);
        var count = BinaryPrimitives.ReadInt32BigEndian(header);
        if (count <= 0 || count > MaximumControlBytes) throw new InvalidDataException("Invalid control frame length.");
        var bytes = new byte[count]; await stream.ReadExactlyAsync(bytes, deadline.Token);
        var result = JsonSerializer.Deserialize<LanFrame>(bytes) ?? throw new InvalidDataException("Empty control frame.");
        if (result.Version != 1) throw new InvalidDataException("Unsupported LAN protocol version.");
        return result;
    }
    public static void ValidateId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl)) throw new InvalidDataException("Invalid identifier.");
    }
}


