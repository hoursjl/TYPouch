using System.IO;
using System.Text;
using System.Text.Json;

namespace TYPouch.App.Lan;

public sealed class LanPreferences
{
    public const int DefaultNativePort = 42042;
    public const int DefaultNeiwangtongPort = 9011;
    public const int DefaultIpmsgPort = 2425;
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = Environment.MachineName;
    public bool Enabled { get; set; }
    public string LastSendFileDirectory { get; set; } = "";
    public string LastSendFolderDirectory { get; set; } = "";
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    // Third-party protocol adapters are opt-in and remain disabled for legacy configs.
    public bool ThirdPartyEnabled { get; set; }
    public bool AllowNwtActiveReceive { get; set; }
    public int NativePort { get; set; } = DefaultNativePort;
    public int NeiwangtongPort { get; set; } = DefaultNeiwangtongPort;
    public int IpmsgPort { get; set; } = DefaultIpmsgPort;
    public string ReceiveDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "TYPouch");
    public List<string> Groups { get; set; } = new() { "未分组" };
    public Dictionary<string, string> PeerGroups { get; set; } = new();
    public List<string> ExtraSubnets { get; set; } = new();
}

// LAN preferences are independent of an open settings dialog's older snapshot.
public sealed class LanStorage
{
    private readonly string _preferencesPath;
    private readonly string _historyPath;
    private readonly string _outboxPath;
    private readonly object _writeLock = new();
    private const int MaxDataBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public string? RecoveryNotice { get; private set; }

    public LanStorage(string configDirectory, string dataDirectory)
    {
        _preferencesPath = Path.Combine(configDirectory, "lan.json");
        _historyPath = Path.Combine(dataDirectory, "lan", "history.json");
        _outboxPath = Path.Combine(dataDirectory, "lan", "outbox.json");
    }

    public string OutboxPath => _outboxPath;
    public List<LanOutboxItem> LoadOutbox()
    {
        // Never replay a backup: it may predate a cancellation or network attempt.
        if (!File.Exists(_outboxPath)) return new();
        if (new FileInfo(_outboxPath).Length > MaxDataBytes) throw new InvalidDataException("Local file queue exceeds its size limit.");
        var items = JsonSerializer.Deserialize<List<LanOutboxItem>>(File.ReadAllText(_outboxPath), JsonOptions)
            ?? throw new InvalidDataException("Invalid local file queue.");
        ValidateOutbox(items);
        return items;
    }

    public void SaveOutbox(IReadOnlyCollection<LanOutboxItem> items)
    {
        ValidateOutbox(items);
        var json = JsonSerializer.Serialize(items, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxDataBytes) throw new InvalidDataException("本机文件队列清单过大，请减少任务或文件数量。");
        Write(_outboxPath, json);
    }

    private static void ValidateOutbox(IReadOnlyCollection<LanOutboxItem> items)
    {
        if (items.Count > 64 || items.Any(i => i is null) || items.Select(i => i.Record?.Id).Distinct().Count() != items.Count)
            throw new InvalidDataException("Invalid local file queue size or identity.");
        foreach (var item in items) item.Validate();
    }

    public LanPreferences LoadPreferences()
    {
        var p = Read<LanPreferences>(_preferencesPath) ?? new();
        if (!Guid.TryParse(p.DeviceId, out _)) p.DeviceId = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(p.Name)) p.Name = Environment.MachineName;
        p.Name = p.Name.Trim()[..Math.Min(p.Name.Trim().Length, 40)];
        if (string.IsNullOrWhiteSpace(p.ReceiveDirectory) || !Path.IsPathFullyQualified(p.ReceiveDirectory))
            p.ReceiveDirectory = new LanPreferences().ReceiveDirectory;
        p.WindowWidth = double.IsFinite(p.WindowWidth) && p.WindowWidth is >= 320 and <= 10000 ? p.WindowWidth : 0;
        p.WindowHeight = double.IsFinite(p.WindowHeight) && p.WindowHeight is >= 240 and <= 10000 ? p.WindowHeight : 0;
        p.NativePort = NormalizePort(p.NativePort, LanPreferences.DefaultNativePort);
        p.NeiwangtongPort = NormalizePort(p.NeiwangtongPort, LanPreferences.DefaultNeiwangtongPort);
        if (p.NeiwangtongPort > 65533) p.NeiwangtongPort = LanPreferences.DefaultNeiwangtongPort;
        p.IpmsgPort = NormalizePort(p.IpmsgPort, LanPreferences.DefaultIpmsgPort);
        p.Groups = (p.Groups ?? new()).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct().Take(100).ToList();
        if (!p.Groups.Contains("未分组")) p.Groups.Add("未分组");
        p.PeerGroups ??= new();
        p.ExtraSubnets = (p.ExtraSubnets ?? new()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(16).ToList();
        return p;
    }

    public List<LanRecord> LoadHistory() => (Read<List<LanRecord>>(_historyPath) ?? new())
        .Where(r => r is not null && !string.IsNullOrEmpty(r.Id) && !string.IsNullOrEmpty(r.PeerId)).TakeLast(2000).ToList();
    public void SavePreferences(LanPreferences preferences) => Write(_preferencesPath, JsonSerializer.Serialize(preferences, JsonOptions));

    private static int NormalizePort(int value, int fallback) => value is >= 1024 and <= 65535 ? value : fallback;
    public List<LanRecord> SaveHistory(IEnumerable<LanRecord> records)
    {
        var candidates = records.TakeLast(2000).ToArray();
        var retained = new List<LanRecord>();
        var encoded = new List<string>();
        long bytes = 4; // Array brackets and newlines are part of the disk budget.
        for (var i = candidates.Length - 1; i >= 0; i--)
        {
            var json = JsonSerializer.Serialize(candidates[i], JsonOptions);
            var size = Encoding.UTF8.GetByteCount(json) + (encoded.Count == 0 ? 0 : 2);
            if (bytes + size > MaxDataBytes)
            {
                if (encoded.Count == 0) throw new InvalidDataException("A LAN record exceeds its size limit.");
                break;
            }
            bytes += size; retained.Add(candidates[i]); encoded.Add(json);
        }
        retained.Reverse(); encoded.Reverse();
        Write(_historyPath, "[\n" + string.Join(",\n", encoded) + "\n]");
        return retained;
    }

    private T? Read<T>(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            if (new FileInfo(path).Length > MaxDataBytes) throw new InvalidDataException("LAN data exceeds its size limit.");
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // Preserve unreadable user data for recovery; a subsequent save uses a separate backup.
            RecoveryNotice = "局域网配置或记录无法读取，已使用可恢复的默认数据。";
            return default;
        }
    }

    private void Write(string path, string json)
    {
        lock (_writeLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.UTF8.GetBytes(json);
                    stream.Write(bytes); stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, path + ".bak", true);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
