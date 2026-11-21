using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using TYPouch.Core.Lan;

namespace TYPouch.App.Lan;

public abstract class LanObservable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public void Refresh() => Changed(string.Empty);
}

public sealed class LanDevice : LanObservable
{
    public LanPeer Peer { get; set; }
    public string Group { get; set; }
    public LanDevice(LanPeer peer, string group) { Peer = peer; Group = group; }
    public string Id => Peer.Id;
    public string Name => Peer.Name;
    public bool Online => DateTimeOffset.UtcNow - Peer.LastSeenUtc < TimeSpan.FromSeconds(40);
    public int UnreadCount { get; set; }
    public bool HasUnread => UnreadCount > 0;
    public string UnreadLabel => UnreadCount > 99 ? "99+" : UnreadCount.ToString();
    public string Detail => $"{(Online ? "在线" : "离线")} · {Peer.ProtocolLabel} · {Peer.Address}:{Peer.Port}";
}

public sealed class LanRecord : LanObservable
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PeerId { get; set; } = "";
    public string PeerName { get; set; } = "";
    public string PeerAddress { get; set; } = "";
    public int PeerPort { get; set; }
    public LanProtocol Protocol { get; set; }
    public string Text { get; set; } = "";
    public bool Outgoing { get; set; }
    public bool IsFile { get; set; }
    // Older journal entries predate file attention tracking and must not flash again.
    public bool FileNoticeSeen { get; set; } = true;
    private bool _isFileArrivalHighlighted;
    // Keep the arrival cue visible after the unread notice is acknowledged.
    [JsonIgnore] public bool IsFileArrivalHighlighted
    {
        get => _isFileArrivalHighlighted;
        set { if (_isFileArrivalHighlighted == value) return; _isFileArrivalHighlighted = value; Changed(); }
    }
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string State { get; set; } = "Sending";
    public string? SavedPath { get; set; }
    public string FileName { get; set; } = "";
    public long Bytes { get; set; }
    public long TotalBytes { get; set; }
    public string? CurrentFile { get; set; }
    public long FileBytes { get; set; }
    public long FileTotalBytes { get; set; }
    public bool Forced { get; set; }
    public string? SourcePath { get; set; }
    public string? FailureReason { get; set; }
    [JsonIgnore] public bool PendingReceive { get; set; }
    [JsonIgnore] public bool LocalQueuePending { get; set; }
    [JsonIgnore] public TransferOffer? Offer { get; set; }
    [JsonIgnore] public bool CanReceive => IsFile && !Outgoing && PendingReceive && State == "Waiting";
    [JsonIgnore] public bool CanCancel => (Active && !CanReceive) || (LocalQueuePending && State == "Unknown");
    [JsonIgnore] public string CancelLabel => LocalQueuePending && State == "Unknown" ? "移出队列" : "取消";
    [JsonIgnore] public bool CanActivate => IsFile && Outgoing && State == "Waiting" && !Forced && Protocol == LanProtocol.Native;
    [JsonIgnore] public bool CanRetry => IsFile && Outgoing && !Active && SourcePath is { Length: > 0 };
    [JsonIgnore] public bool CanOpen => IsFile && !Outgoing && State == "Completed" && SavedPath is { Length: > 0 };
    [JsonIgnore] public double Rate { get; set; }
    [JsonIgnore] public string Heading => $"{(Outgoing ? "我 → " + PeerName : PeerName + " → 我")}  ·  {TimestampUtc.ToLocalTime():MM-dd HH:mm:ss}";
    [JsonIgnore] public string Content => IsFile ? FileName : Text;
    [JsonIgnore] public double Percent => TotalBytes <= 0 ? (State == "Completed" ? 100 : 0) : Math.Min(100, Bytes * 100d / TotalBytes);
    [JsonIgnore] public bool Active => State is "Preparing" or "OfflineQueued" or "Queued" or "Sending" or "Waiting" or "Accepted" or "Transferring" or "Verifying" or "AwaitingReceipt";
    [JsonIgnore] public string StatusText => State switch
    {
        "Preparing" => "正在准备本机文件队列", "OfflineQueued" => "已在本机排队 · 等待目标上线及服务开启",
        "QueueRemoved" => "已移出本机队列 · 对方接收结果未确认",
        "Queued" => "等待发送名额", "Sending" => "发送中", "Delivered" => "已送达 · 未读", "PeerAcknowledged" => "对方程序已确认 · 已读待回执", "Read" => "已读", "Waiting" => Outgoing ? "等待对方接收" : "等待保存",
        "Accepted" => "对方已接受", "Transferring" => Outgoing ? "发送中" : "接收中", "Verifying" => "校验中",
        "PeerReceipt" => "对方已返回阅读回执", "AwaitingReceipt" => "数据已发送 · 等待对方接收回执",
        "Completed" => Outgoing ? "对方已接收" : "已接收", "Rejected" => Outgoing ? "对方已拒绝" : "已拒绝接收", "Canceled" => "已取消",
        "SenderCanceled" => Outgoing ? "我已取消发送" : "对方已取消发送", "ReceiverCanceled" => Outgoing ? "对方已取消接收" : "我已取消接收",
        "Skipped" => Outgoing ? "对方已跳过" : "已跳过", "DataSent" => "数据已发送 · 对方保存结果未确认", "Unknown" => "回执待确认", "Failed" => "失败", _ => State
    };
    [JsonIgnore] public string Details => IsFile
        ? $"{StatusText} · {(Forced ? "主动发送" : "普通发送")} · {Percent:F0}% · {Size(Bytes)} / {Size(TotalBytes)}"
        : StatusText;
    [JsonIgnore] public string SpeedText => State == "Transferring"
        ? $"{Size((long)Rate)}/s · 剩余{(Rate > 0 ? TimeSpan.FromSeconds(Math.Min(999999, Math.Max(0, TotalBytes - Bytes) / Rate)).ToString(@"hh\:mm\:ss") : "估算中")} · 当前 {CurrentFile} ({Size(FileBytes)} / {Size(FileTotalBytes)})"
        : FailureReason is { Length: > 0 } ? FailureReason : SavedPath is { Length: > 0 } ? "保存位置：" + SavedPath : "";
    public static string Size(long bytes) => bytes >= 1073741824 ? $"{bytes / 1073741824d:F2} GB" : bytes >= 1048576 ? $"{bytes / 1048576d:F1} MB" : bytes >= 1024 ? $"{bytes / 1024d:F1} KB" : $"{bytes} B";
}
