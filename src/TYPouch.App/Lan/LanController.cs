using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Windows.Data;
using System.Windows.Threading;
using TYPouch.App.Services;
using TYPouch.Core.Lan;
using TYPouch.Core.Lan.ThirdParty;

namespace TYPouch.App.Lan;

// The application owns this controller; hiding a view never cancels its transfers.
public sealed partial class LanController : LanObservable, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly LanStorage _storage;
    private readonly AppLog? _log;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<(string Peer, string Id, bool Incoming), TransferProgress> _pending = new();
    private readonly ConcurrentDictionary<string, LanPeer> _pendingPeers = new();
    private ConcurrentDictionary<(string Peer, string Kind, string Id), string> _durableReceipts = new();
    private readonly Dictionary<string, (long Bytes, DateTimeOffset At)> _samples = new();
    private readonly Dictionary<string, CancellationTokenSource> _transfers = new();
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _journalGate = new(1, 1);
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private CancellationTokenSource? _refresh;
    private LanNode? _node;
    private LanDiscovery? _discovery;
    private IpmsgAdapter? _ipmsg;
    private NwtAdapter? _nwt;
    private LanDevice? _selected;
    private string _filter = "";
    private string _notice = "局域网功能已关闭；点击开启后才会发现和连接客户端。";
    private bool _showTasks;
    private bool _viewVisible;
    private bool _windowActive;
    private HashSet<LanRecord>? _visibleMessages;
    private HashSet<LanRecord>? _visibleFiles;
    private bool _disposed;

    public LanPreferences Preferences { get; private set; }
    public ObservableCollection<LanDevice> Devices { get; } = new();
    public ObservableCollection<LanRecord> Records { get; } = new();
    public ICollectionView DevicesView { get; }
    public ICollectionView RecordsView { get; }
    public ICollectionView TasksView { get; }
    public event Action<string, string>? Notification;
    public string? LastNotificationPeerId { get; private set; }
    public event Action? ChangedState;

    public LanController(Dispatcher dispatcher, string configDirectory, string dataDirectory)
        : this(dispatcher, configDirectory, dataDirectory, null) { }

    internal LanController(Dispatcher dispatcher, string configDirectory, string dataDirectory, AppLog? log)
    {
        _dispatcher = dispatcher;
        _log = log;
        _storage = new(configDirectory, dataDirectory);
        Preferences = _storage.LoadPreferences();
        foreach (var record in _storage.LoadHistory())
        {
            if (record.Active) record.State = "Unknown";
            Records.Add(record);
        }
        RestoreOutbox();
        _durableReceipts = ReceiptIndex(Records);
        DevicesView = CollectionViewSource.GetDefaultView(Devices);
        DevicesView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LanDevice.Group)));
        DevicesView.Filter = obj => obj is LanDevice d && ReferenceEquals(d, PreferredDevice(d))
            && (d.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) || d.Peer.Address.Contains(_filter, StringComparison.OrdinalIgnoreCase));
        RecordsView = CollectionViewSource.GetDefaultView(Records);
        RecordsView.Filter = obj => obj is LanRecord r && SelectedMatches(r) && (!r.IsFile || !r.Active);
        TasksView = new ListCollectionView(Records);
        TasksView.Filter = obj => obj is LanRecord r && r.IsFile && r.Active && SelectedMatches(r);
        if (!_outboxBlocked && _storage.RecoveryNotice is { } recovery) _notice = recovery;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Tick(), dispatcher);
        _timer.Start();
    }

    public string MyName => Preferences.Name;
    public bool ThirdPartyEnabled => Preferences.ThirdPartyEnabled;
    public int NativePort => Preferences.NativePort;
    public bool Enabled => Preferences.Enabled;
    public string ServiceToggleText => Enabled ? "关闭功能" : "打开功能";
    public string ServiceText => !Enabled ? "局域网已关闭" : _node is not null ? "局域网已在线" : "局域网未连接";
    public string SelectedTitle => _selected?.Name ?? "选择一个客户端";
    public string SelectedDetail => _selected is null ? "发现同网段和已添加网段中运行的 TYPouch 客户端" : $"{_selected.Detail} · {_selected.Group}";
    public string ReceiveLocation => "接收位置：" + Preferences.ReceiveDirectory;
    public string Scope => $"发现范围：本机网段 + {Preferences.ExtraSubnets.Count} 个额外网段";
    public string Notice { get => _notice; private set { _notice = value; Changed(); ChangedState?.Invoke(); } }
    public int Unread => Enabled ? Records.Count(r => !r.Outgoing && !r.IsFile && r.State != "Read") : 0;
    public int UnseenFiles => Enabled ? Records.Count(r => !r.Outgoing && r.IsFile && !r.FileNoticeSeen) : 0;
    public bool HasUnseenFiles => UnseenFiles > 0;
    public bool CanSend => Enabled && _node is not null && _selected?.Online == true && (_selected.Peer.Protocol switch
    { LanProtocol.Native => true, LanProtocol.Nwt => _nwt is not null, _ => _ipmsg is not null });
    public bool CanForceSend => _selected?.Peer.CanForceSend == true;
    public bool CanSendFiles => Enabled && !_disposed && !_outboxBlocked && _selected is not null && Enum.IsDefined(_selected.Peer.Protocol);
    public bool CanSendFolder => CanSendFiles && _selected?.Peer.Protocol == LanProtocol.Native;
    public bool Running => _node is not null;
    public bool ShowTasks { get => _showTasks; set { _showTasks = value; RecordsView.Refresh(); Changed(); UpdateReadState(); } }
    internal void SelectConversationPeer(string peerId, bool openRemovedHistory = false)
    {
        var device = Devices.FirstOrDefault(d => d.Id == peerId);
        if (device is null)
        {
            if (IsRemovedDevice(peerId) && !openRemovedHistory) return;
            var record = Records.LastOrDefault(r => r.PeerId == peerId);
            if (record is null) return;
            device = Devices.FirstOrDefault(d => SameAddress(d, record.PeerAddress));
            if (device is null)
            {
                if (Devices.Count >= 256) { Notice = "设备列表已满，暂无法定位此历史会话。"; return; }
                // Restored history can be viewed before discovery; never invent online presence.
                var peer = new LanPeer(record.PeerId, record.PeerName, record.PeerAddress, record.PeerPort, DateTimeOffset.MinValue)
                    { Protocol = record.Protocol };
                var group = Preferences.PeerGroups.GetValueOrDefault(peerId, "未分组");
                if (!Preferences.Groups.Contains(group)) group = "未分组";
                device = new LanDevice(peer, group); Devices.Add(device);
            }
        }
        Selected = device;
    }
    public LanDevice? Selected
    {
        get => _selected;
        set
        {
            if (value is not null && Devices.Contains(value)) value = PreferredDevice(value);
            if (ReferenceEquals(_selected, value)) return;
            _selected = value; RefreshTransferViews(); Refresh(); ChangedState?.Invoke(); UpdateReadState();
        }
    }

    public void Filter(string text) { if (_filter == text) return; _filter = text; RefreshDeviceView(true); }
    public void SetViewState(bool visible, bool active, IEnumerable<LanRecord>? visibleMessages = null, IEnumerable<LanRecord>? visibleFiles = null)
    {
        _viewVisible = visible; _windowActive = active;
        _visibleMessages = visibleMessages?.ToHashSet(); _visibleFiles = visibleFiles?.ToHashSet();
        UpdateReadState();
    }
    public void SavePreferences() { _storage.SavePreferences(Preferences); Refresh(); ChangedState?.Invoke(); }

    public async Task InitializeAsync()
    {
        // Only a persisted opt-in may start discovery and listeners at startup.
        if (Preferences.Enabled) await SetEnabledAsync(true);
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        await _stateGate.WaitAsync();
        try
        {
            if (_disposed) return;
            if (!enabled)
            {
                Preferences.Enabled = false;
                Refresh(); ChangedState?.Invoke();
                // Stop all transports even if persisting the preference fails.
                try { SavePreferences(); }
                finally { await StopTransportsAsync(); }
                Notice = "局域网功能已关闭，发现、监听、连接和托盘提醒均已停止。";
            }
            else
            {
                try
                {
                    if (_node is null)
                    {
                        var node = new LanNode(Preferences.DeviceId, Preferences.Name, Preferences.ReceiveDirectory, Preferences.NativePort);
                        node.OnMessage = ReceiveMessageAsync;
                        node.AcceptOffer = ReceiveOfferAsync;
                        node.GetScopedReceiptStatus = (peerId, kind, id) => _durableReceipts.GetValueOrDefault(ReceiptKey(peerId, kind, id));
                        node.OnTransferCompleted = CommitReceivedFileAsync;
                        node.PeerSeen += QueuePeer;
                        node.ScopedReceiptReceived += (peerId, id, state) => _dispatcher.BeginInvoke(() => Receipt(peerId, id, state));
                        node.Progress += progress => { if (_pending.Count < 256 || _pending.ContainsKey(ProgressKey(progress))) _pending[ProgressKey(progress)] = progress; };
                        node.Start();
                        _node = node;
                        _discovery = new LanDiscovery(node);
                        _discovery.PeerSeen += QueuePeer;
                        _discovery.Start();
                        Preferences.Enabled = true;
                        Notice = "局域网收发已开启，正在发现客户端…";
                        if (Preferences.ThirdPartyEnabled) StartThirdParty();
                    }
                    Preferences.Enabled = true;
                    SavePreferences();
                }
                catch
                {
                    Preferences.Enabled = false;
                    await StopTransportsAsync();
                    throw;
                }
            }
        }
        finally { _stateGate.Release(); Refresh(); ChangedState?.Invoke(); }
        if (enabled) await RefreshAsync();
    }

    private async Task StopTransportsAsync()
    {
        _refresh?.Cancel();
        foreach (var transfer in _transfers.Values.ToArray()) transfer.Cancel();
        foreach (var preparation in _preparingFiles.Values.ToArray()) preparation.Cancel();
        var discovery = _discovery; _discovery = null;
        var node = _node; _node = null;
        var ipmsg = _ipmsg; _ipmsg = null;
        var nwt = _nwt; _nwt = null;
        try
        {
            await Task.WhenAll(nwt?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                ipmsg?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                discovery?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                node?.StopAsync() ?? Task.CompletedTask);
        }
        finally
        {
            _pendingPeers.Clear();
            foreach (var device in Devices) { device.Peer = device.Peer with { LastSeenUtc = DateTimeOffset.MinValue }; device.Refresh(); }
        }
    }

    public async Task RefreshAsync()
    {
        if (_disposed || !Preferences.Enabled || _node is null) return;
        await _stateGate.WaitAsync();
        try
        {
            // Retry missing adapters without interrupting existing sessions or native transfers.
            if (!_disposed && Preferences.Enabled && _node is not null && Preferences.ThirdPartyEnabled) StartThirdParty();
        }
        finally { _stateGate.Release(); }
        if (_discovery is null || _disposed) return;
        _refresh?.Cancel();
        _refresh = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _refresh.Token;
        try
        {
            await _discovery.RefreshAsync(Preferences.ExtraSubnets.ToArray(), token);
            if (_ipmsg is not null) await _ipmsg.RefreshAsync(Preferences.ExtraSubnets.ToArray(), token);
            if (_nwt is not null) await _nwt.RefreshAsync(Preferences.ExtraSubnets.ToArray(), token);
            Notice = Preferences.ThirdPartyEnabled
                ? _nwt is not null && _ipmsg is not null
                    ? "已刷新 TYPouch、内网通原生及飞秋/飞鸽客户端。"
                    : "TYPouch 已刷新；部分第三方服务未连接，请检查端口占用后重试刷新。"
                : "发现请求已发送；客户端需已开启局域网接收。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (Expected(ex)) { Notice = "发现失败：" + ex.Message; }
    }

    public void ChangeName(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 40 || name.Any(char.IsControl)) throw new ArgumentException("名称应为1至40个可见字符。");
        Preferences.Name = name;
        if (_node is not null) _node.Name = name;
        if (_ipmsg is not null) _ipmsg.Name = name;
        if (_nwt is not null) _nwt.Name = name;
        SavePreferences();
    }

    public void ChangeReceiveDirectory(string path)
    {
        path = Path.GetFullPath(path);
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)) throw new ArgumentException("请选择本机接收目录。");
        Preferences.ReceiveDirectory = path;
        if (_node is not null) _node.DefaultReceiveDirectory = path;
        _nwt?.ConfigureActiveReceive(Preferences.AllowNwtActiveReceive ? path : null);
        SavePreferences();
    }

    public void SetThirdPartyEnabled(bool enabled)
    {
        Preferences.ThirdPartyEnabled = enabled;
        SavePreferences();
        Notice = enabled
            ? "第三方协议支持已开启；协议监听和发现将在适配器启用后随局域网服务生效。"
            : "第三方协议支持已关闭；不会监听第三方端口或发送探测包。";
    }

    public void SetPorts(int nativePort, int neiwangtongPort, int ipmsgPort)
    {
        ValidatePort(nativePort, nameof(nativePort));
        ValidatePort(neiwangtongPort, nameof(neiwangtongPort));
        ValidatePort(ipmsgPort, nameof(ipmsgPort));
        ValidateThirdPartyPorts(Preferences.ThirdPartyEnabled, nativePort, neiwangtongPort, ipmsgPort);
        var changed = Preferences.NativePort != nativePort;
        Preferences.NativePort = nativePort;
        Preferences.NeiwangtongPort = neiwangtongPort;
        Preferences.IpmsgPort = ipmsgPort;
        SavePreferences();
        Notice = changed && _node is not null
            ? $"端口已保存；当前服务仍使用 {_node.Port}，暂停并重新开启局域网服务后使用 {nativePort}。"
            : "端口设置已保存。";
    }

    private static void ValidatePort(int port, string parameterName)
    {
        if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(parameterName, "端口必须在1024至65535之间。");
    }

    private static void ValidateThirdPartyPorts(bool enabled, int nativePort, int nwtPort, int ipmsgPort)
    {
        if (nwtPort > 65533) throw new ArgumentOutOfRangeException(nameof(nwtPort), "内网通需连续使用三个端口，起始端口不能超过65533。");
        if (enabled && (nativePort == ipmsgPort || (nativePort >= nwtPort && nativePort <= nwtPort + 2) || (ipmsgPort >= nwtPort && ipmsgPort <= nwtPort + 2)))
            throw new ArgumentException("协议端口不能重叠；内网通还使用起始端口后续两个端口。");
    }

    // Validate and persist the complete draft before publishing any changed preferences.
    public async Task ConfigureReceivingAsync(string directory, bool thirdPartyEnabled, bool allowNwtActiveReceive, int nativePort, int neiwangtongPort, int ipmsgPort)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith("\\\\", StringComparison.Ordinal)) throw new ArgumentException("请选择本机接收目录。");
        directory = Path.GetFullPath(directory);
        ValidatePort(nativePort, nameof(nativePort)); ValidatePort(neiwangtongPort, nameof(neiwangtongPort)); ValidatePort(ipmsgPort, nameof(ipmsgPort));
        ValidateThirdPartyPorts(thirdPartyEnabled, nativePort, neiwangtongPort, ipmsgPort);
        await _stateGate.WaitAsync();
        try
        {
            var next = System.Text.Json.JsonSerializer.Deserialize<LanPreferences>(System.Text.Json.JsonSerializer.Serialize(Preferences))!;
            next.ReceiveDirectory = directory; next.ThirdPartyEnabled = thirdPartyEnabled;
            next.AllowNwtActiveReceive = thirdPartyEnabled && allowNwtActiveReceive;
            next.NativePort = nativePort; next.NeiwangtongPort = neiwangtongPort; next.IpmsgPort = ipmsgPort;
            _storage.SavePreferences(next);
            Preferences = next;
            if (_node is not null) _node.DefaultReceiveDirectory = directory;
            if (thirdPartyEnabled) _nwt?.ConfigureActiveReceive(next.AllowNwtActiveReceive ? directory : null);
            if (!thirdPartyEnabled && _ipmsg is not null)
            {
                var adapter = _ipmsg; _ipmsg = null;
                await adapter.DisposeAsync();
            }
            if (!thirdPartyEnabled && _nwt is not null)
            {
                var adapter = _nwt; _nwt = null;
                await adapter.DisposeAsync();
            }
            Notice = "接收设置已保存；第三方兼容开关立即生效，端口修改在下次启动 TYPouch 后生效。";
            Refresh(); ChangedState?.Invoke();
        }
        finally { _stateGate.Release(); }
        if (thirdPartyEnabled && _node is not null) await RefreshAsync();
    }

    private void StartThirdParty()
    {
        if (!Preferences.Enabled || _node is null) return;
        if (_nwt is null) StartNwt();
        if (_ipmsg is not null) return;
        var adapter = new IpmsgAdapter("TY-" + Preferences.DeviceId, Environment.MachineName.Replace(':', '_'), Preferences.Name, Preferences.IpmsgPort);
        adapter.PeerSeen += QueuePeer;
        adapter.OnMessage = ReceiveMessageAsync;
        adapter.DefaultReceiveDirectory = Preferences.ReceiveDirectory;
        adapter.AcceptOffer = ReceiveOfferAsync;
        adapter.OnTransferCompleted = CommitReceivedFileAsync;
        adapter.Progress += progress => { if (_pending.Count < 256 || _pending.ContainsKey(ProgressKey(progress))) _pending[ProgressKey(progress)] = progress; };
        adapter.ReceiptReceived += (peer, id, state) => _dispatcher.BeginInvoke(() => Receipt(peer, id, state));
        adapter.Error += error => _dispatcher.BeginInvoke(() => Notice = "飞秋/飞鸽：" + error);
        try { adapter.Start(); _ipmsg = adapter; }
        catch (SocketException ex)
        {
            _ = adapter.DisposeAsync();
            Notice = $"TYPouch 接收正常；飞秋/飞鸽端口 {Preferences.IpmsgPort} 无法监听：{ex.Message}";
        }
    }

    private void StartNwt()
    {
        var adapter = new NwtAdapter(Preferences.DeviceId, Preferences.Name, Preferences.NeiwangtongPort);
        if (Preferences.AllowNwtActiveReceive) adapter.ConfigureActiveReceive(Preferences.ReceiveDirectory);
        adapter.PeerSeen += QueuePeer;
        adapter.OnMessage = ReceiveMessageAsync;
        adapter.AcceptOffer = ReceiveOfferAsync;
        adapter.OnTransferCompleted = CommitReceivedFileAsync;
        adapter.Progress += progress => { if (_pending.Count < 256 || _pending.ContainsKey(ProgressKey(progress))) _pending[ProgressKey(progress)] = progress; };
        adapter.ReceiptReceived += (peer, id, state) => _dispatcher.BeginInvoke(() => Receipt(peer, id, state));
        adapter.Error += error => _dispatcher.BeginInvoke(() => Notice = "内网通：" + error);
        try { adapter.Start(); _nwt = adapter; }
        catch (SocketException ex)
        {
            _ = adapter.DisposeAsync();
            Notice = $"TYPouch 接收正常；内网通端口 {Preferences.NeiwangtongPort}–{Preferences.NeiwangtongPort + 2} 无法监听：{ex.Message}";
        }
    }

    public void MoveSelectedTo(string group)
    {
        if (_selected is null) return;
        if (!Preferences.Groups.Contains(group)) throw new ArgumentException("分组不存在。");
        foreach (var device in Devices.Where(d => SameClient(d, _selected)))
        {
            device.Group = group; Preferences.PeerGroups[device.Id] = group; device.Refresh();
        }
        RefreshDeviceView(true); SavePreferences();
    }

    public void AddGroup(string group)
    {
        group = group.Trim();
        if (group.Length is < 1 or > 24 || group.Any(char.IsControl) || Preferences.Groups.Contains(group)) throw new ArgumentException("分组名称不能为空或重复，最多24字符。");
        Preferences.Groups.Insert(Math.Max(0, Preferences.Groups.Count - 1), group); SavePreferences();
    }

    public void RenameGroup(string before, string after)
    {
        if (before == "未分组") throw new ArgumentException("未分组不能改名。");
        after = after.Trim();
        if (after.Length is < 1 or > 24 || after.Any(char.IsControl) || Preferences.Groups.Contains(after)) throw new ArgumentException("新分组名称不能为空或重复。");
        var index = Preferences.Groups.IndexOf(before);
        if (index < 0) return;
        Preferences.Groups[index] = after;
        foreach (var id in Preferences.PeerGroups.Keys.ToArray()) if (Preferences.PeerGroups[id] == before) Preferences.PeerGroups[id] = after;
        foreach (var device in Devices.Where(d => d.Group == before)) { device.Group = after; device.Refresh(); }
        DevicesView.Refresh(); SavePreferences();
    }

    public void DeleteGroup(string group)
    {
        if (group == "未分组") throw new ArgumentException("保留默认未分组。");
        Preferences.Groups.Remove(group);
        foreach (var id in Preferences.PeerGroups.Keys.ToArray()) if (Preferences.PeerGroups[id] == group) Preferences.PeerGroups[id] = "未分组";
        foreach (var device in Devices.Where(d => d.Group == group)) { device.Group = "未分组"; device.Refresh(); }
        DevicesView.Refresh(); SavePreferences();
    }

    public async Task SendMessageAsync(string text, LanPeer? target = null)
    {
        if (_node is null || (target is null && (_selected is null || !_selected.Online))) throw new InvalidOperationException("请选择在线客户端并开启接收。");
        if (string.IsNullOrWhiteSpace(text) || System.Text.Encoding.UTF8.GetByteCount(text) > 32768) throw new ArgumentException("短消息不能为空，UTF-8大小不能超过32KB。");
        var peer = target ?? _selected!.Peer; var node = _node;
        var record = NewRecord(peer, true); record.Text = text; AddRecord(record);
        bool started = false;
        try
        {
            await SaveJournalAsync();
            started = true;
            if (peer.Protocol == LanProtocol.Nwt)
            {
                var adapter = _nwt ?? throw new InvalidOperationException("内网通兼容服务未开启。");
                var state = await adapter.SendMessageAsync(peer, record.Id, text, _lifetime.Token);
                if (record.State is not ("Read" or "PeerReceipt")) record.State = state;
            }
            else if (peer.Protocol == LanProtocol.Ipmsg)
            {
                var adapter = _ipmsg ?? throw new InvalidOperationException("第三方协议服务未开启。");
                var state = await adapter.SendMessageAsync(peer, record.Id, text, _lifetime.Token);
                if (record.State != "Read") record.State = state;
            }
            else
            {
                await node.SendMessageAsync(peer, record.Id, text, _lifetime.Token);
                if (record.State != "Read") record.State = "Delivered";
            }
            _log?.QueueWrite(AppLogEvent.LanMessageSent, AppLogLevel.Debug, detail: (int)peer.Protocol);
        }
        catch (Exception ex) when (Expected(ex))
        {
            if (ex is not OperationCanceledException)
                _log?.QueueWrite(AppLogEvent.LanMessageFailed, AppLogLevel.Warning, ex.HResult, detail: (int)peer.Protocol);
            if (record.State is not ("Delivered" or "Read")) record.State = started ? "Unknown" : "Failed";
            Notice = (started ? "发送未确认：" : "发送失败：") + ex.Message;
        }
        finally { record.Refresh(); await TrySaveJournalAsync(); ChangedState?.Invoke(); }
    }

    // Each selected root owns an invitation independently of the message composer.
    public Task SendFilesAsync(IEnumerable<string> paths, bool forced, LanPeer? target = null)
    {
        if (target is null && _selected is null) throw new InvalidOperationException("请选择文件接收客户端。");
        var peer = target ?? _selected!.Peer;
        var roots = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length > 64) throw new InvalidOperationException("一次最多发送64个根文件或文件夹。");
        if (!Enum.IsDefined(peer.Protocol) || string.IsNullOrWhiteSpace(peer.Id)) throw new InvalidOperationException("文件目标身份无效。");
        if (peer.Protocol != LanProtocol.Native && roots.Any(Directory.Exists)) throw new InvalidOperationException("第三方客户端暂不支持文件夹发送。");
        return EnqueueFilesAsync(roots, forced, peer);
    }

    public void Cancel(string id)
    {
        var record = Records.FirstOrDefault(r => r.Id == id && r.IsFile && r.CanCancel);
        if (record is not null) _ = CancelFileAsync(record);
    }

    public async Task ClearConversationAsync()
    {
        if (_selected is null) return;
        foreach (var record in Records.Where(r => SelectedMatches(r) && !r.Active && !_outbox.Any(i => i.Record.Id == r.Id)).ToArray()) Records.Remove(record);
        await SaveJournalAsync(); Refresh(); ChangedState?.Invoke();
    }

    private void Seen(LanPeer peer)
    {
        if (_disposed || peer.Id == Preferences.DeviceId) return;
        if (_removedDeviceAt.TryGetValue(peer.Id, out var removedAt))
        {
            if (peer.LastSeenUtc <= removedAt) return;
            _removedDeviceAt.Remove(peer.Id);
        }
        var device = Devices.FirstOrDefault(d => d.Id == peer.Id && d.Peer.Protocol == peer.Protocol);
        bool reconnect = device is null || !device.Online;
        if (device is null)
        {
            if (Devices.Count >= 256) return;
            var related = Devices.FirstOrDefault(d => SameClient(d, new LanDevice(peer, "")));
            var group = related?.Group ?? Preferences.PeerGroups.GetValueOrDefault(peer.Id, "未分组");
            if (!Preferences.Groups.Contains(group)) group = "未分组";
            device = new(peer, group); Devices.Add(device);
        }
        else { device.Peer = peer; device.Refresh(); }
        RefreshDeviceView(true);
        RefreshTransferViews();
        Refresh();
        if (reconnect && peer.Protocol == LanProtocol.Native) _ = RecoverReceiptsAsync(peer);
        PumpFileQueue();
    }

    private async Task RecoverReceiptsAsync(LanPeer peer)
    {
        var node = _node; if (node is null) return;
        foreach (var record in Records.Where(r => r.Outgoing && r.PeerId == peer.Id && r.Protocol == peer.Protocol && r.State is "Unknown" or "Delivered").TakeLast(100).ToArray())
        {
            try
            {
                var state = await node.QueryReceiptAsync(peer, record.Id, record.IsFile ? "file" : "message", _lifetime.Token);
                if (state == "Completed" && record.IsFile)
                {
                    record.State = "Completed"; record.Bytes = record.TotalBytes; record.Refresh();
                    var queued = _outbox.FirstOrDefault(i => i.Record.Id == record.Id && i.Peer.Id == peer.Id && i.Peer.Protocol == peer.Protocol);
                    if (queued is not null) await RetireQueueItemAsync(queued);
                }
                else if (!record.IsFile && state is "Read" or "Delivered") Receipt(peer.Id, record.Id, state);
            }
            catch (Exception ex) when (Expected(ex)) { break; }
        }
        await TrySaveJournalAsync();
    }

    private async Task ReceiveMessageAsync(LanPeer peer, string id, string text)
    {
        await _dispatcher.InvokeAsync(() =>
        {
            if (!Enabled || _disposed) throw new OperationCanceledException("LAN receiving is disabled.");
            Seen(peer);
            if (!Records.Any(r => r.Id == id && r.PeerId == peer.Id && !r.Outgoing && !r.IsFile))
            {
                var record = NewRecord(peer, false); record.Id = id; record.Text = text; record.State = "Delivered"; AddRecord(record);
                LastNotificationPeerId = peer.Id;
                _log?.QueueWrite(AppLogEvent.LanMessageReceived, AppLogLevel.Debug, detail: (int)peer.Protocol);
                Notification?.Invoke("收到短消息", peer.Name + " 发来一条短消息");
            }
        });
        await _dispatcher.InvokeAsync(SaveJournalAsync).Task.Unwrap();
        await _dispatcher.InvokeAsync(() => { ChangedState?.Invoke(); Refresh(); UpdateReadState(); });
    }

    private void Receipt(string peerId, string id, string state)
    {
        var record = Records.FirstOrDefault(r => r.Id == id && r.PeerId == peerId && r.Outgoing && !r.IsFile);
        if (record is null || (record.State == "Read" && state != "Read") || (record.State == "PeerReceipt" && state == "PeerAcknowledged")) return;
        record.State = state; record.Refresh(); _ = TrySaveJournalAsync();
    }

    private void UpdateReadState()
    {
        if (!_viewVisible || !_windowActive || _showTasks || _selected is null || _node is null) return;
        foreach (var record in Records.Where(r => !r.Outgoing && !r.IsFile && SelectedMatches(r) && r.State != "Read" && (_visibleMessages is null || _visibleMessages.Contains(r))).ToArray())
        {
            record.State = "Read"; record.Refresh();
            var peer = FindPeer(record.PeerId) ?? new LanPeer(record.PeerId, record.PeerName,
                record.PeerAddress, record.PeerPort, record.TimestampUtc) { Protocol = record.Protocol };
            _ = SendReadAsync(record, peer);
        }
        var unseen = Records.Where(r => !r.Outgoing && r.IsFile && !r.FileNoticeSeen && SelectedMatches(r) && _visibleFiles?.Contains(r) == true).ToArray();
        foreach (var record in unseen) { record.FileNoticeSeen = true; record.Refresh(); }
        if (unseen.Length > 0) { Changed(nameof(UnseenFiles)); Changed(nameof(HasUnseenFiles)); _ = TrySaveJournalAsync(); }
        Changed(nameof(Unread)); ChangedState?.Invoke();
    }

    private async Task SendReadAsync(LanRecord record, LanPeer peer)
    {
        try
        {
            await SaveJournalAsync();
            if (peer.Protocol == LanProtocol.Nwt)
            { if (_nwt is not null) await _nwt.SendReadReceiptAsync(peer, record.Id, _lifetime.Token); }
            else if (peer.Protocol == LanProtocol.Ipmsg)
            { if (_ipmsg is not null) await _ipmsg.SendReadReceiptAsync(peer, record.Id, _lifetime.Token); }
            else if (_node is not null) await _node.SendReadReceiptAsync(peer, record.Id, _lifetime.Token);
        }
        catch (Exception ex) when (Expected(ex)) { Notice = "已读回执等待重连同步。"; }
    }

    private void Tick()
    {
        if (_disposed) return;
        bool refreshLists = false;
        foreach (var peerId in _pendingPeers.Keys) if (_pendingPeers.TryRemove(peerId, out var peer)) Seen(peer);
        foreach (var pendingKey in _pending.Keys)
        {
            if (!_pending.TryRemove(pendingKey, out var progress)) continue;
            var id = progress.Id;
            var record = Records.FirstOrDefault(r => r.Id == id && r.PeerId == progress.PeerId && r.IsFile && r.Outgoing != progress.Incoming);
            if (record is null)
            {
                var peer = FindPeer(progress.PeerId) ?? new(progress.PeerId, "客户端", "", 0, DateTimeOffset.UtcNow);
                record = NewRecord(peer, !progress.Incoming); record.Id = id; record.IsFile = true; record.FileName = progress.CurrentFile ?? "接收文件"; AddRecord(record);
            }
            if (record.State == "Completed" && progress.State != "Completed") continue;
            if (record.State is "SenderCanceled" or "ReceiverCanceled" && progress.State != "Completed") continue;
            var now = DateTimeOffset.UtcNow;
            if (progress.BytesPerSecond is { } measuredRate)
            {
                record.Rate = measuredRate;
            }
            else if (_samples.TryGetValue(id, out var sample) && now > sample.At && progress.Bytes >= sample.Bytes)
            {
                var rate = (progress.Bytes - sample.Bytes) / (now - sample.At).TotalSeconds;
                record.Rate = record.Rate <= 0 ? rate : record.Rate * .5 + rate * .5;
            }
            _samples[id] = (progress.Bytes, now);
            string previousState = record.State;
            bool wasDone = previousState == "Completed";
            bool wasActive = record.Active;
            record.State = progress.State; record.Bytes = progress.Bytes; record.TotalBytes = progress.TotalBytes; record.Forced = progress.Forced;
            record.CurrentFile = progress.CurrentFile; record.FileBytes = progress.FileBytes; record.FileTotalBytes = progress.FileTotalBytes;
            // A completed download is a new notice even if its invitation was already viewed.
            if (!record.Outgoing && record.State == "Completed" && !wasDone) record.FileNoticeSeen = false;
            record.SavedPath = progress.SavedPath ?? record.SavedPath; record.Refresh();
            refreshLists |= wasActive != record.Active;
            if (!record.Active)
            {
                if (previousState != record.State && record.State is "Completed" or "Failed")
                {
                    bool completed = record.State == "Completed";
                    int detail = ((int)record.Protocol << 1) | (record.Outgoing ? 1 : 0);
                    _log?.QueueWrite(completed ? AppLogEvent.LanFileCompleted : AppLogEvent.LanFileFailed,
                        completed ? AppLogLevel.Debug : AppLogLevel.Warning, detail: detail);
                }
                _samples.Remove(id); _ = TrySaveJournalAsync();
                if (Enabled && !record.Outgoing && record.State == "Completed" && !wasDone)
                { LastNotificationPeerId = record.PeerId; Notification?.Invoke("文件已接收", $"{record.PeerName} · {record.FileName}\n{record.SavedPath}"); }
            }
        }
        foreach (var device in Devices) device.Refresh();
        RefreshDeviceView();
        Changed(nameof(CanSend));
        Changed(nameof(CanSendFiles));
        Changed(nameof(CanSendFolder));
        RefreshTransferViews(refreshLists);
        PumpFileQueue();
    }

    private static LanRecord NewRecord(LanPeer peer, bool outgoing) => new() { PeerId = peer.Id, PeerName = peer.Name, PeerAddress = peer.Address, PeerPort = peer.Port, Protocol = peer.Protocol, Outgoing = outgoing };
    private static (string Peer, string Kind, string Id) ReceiptKey(string peerId, string kind, string id) => (peerId, kind, id);
    private static (string Peer, string Id, bool Incoming) ProgressKey(TransferProgress p) => (p.PeerId, p.Id, p.Incoming);
    private static ConcurrentDictionary<(string Peer, string Kind, string Id), string> ReceiptIndex(IEnumerable<LanRecord> records) => new(records
        .Where(r => !r.Outgoing && (r.IsFile ? r.State == "Completed" : r.State is "Delivered" or "Read"))
        .GroupBy(r => ReceiptKey(r.PeerId, r.IsFile ? "file" : "message", r.Id))
        .Select(g => new KeyValuePair<(string Peer, string Kind, string Id), string>(g.Key, g.Last().State)));
    private void QueuePeer(LanPeer peer)
    {
        if (!Preferences.Enabled || _disposed) return;
        if (_pendingPeers.Count < 256 || _pendingPeers.ContainsKey(peer.Id)) _pendingPeers[peer.Id] = peer;
    }
    private void AddRecord(LanRecord record)
    {
        while (Records.Count >= 2000)
        {
            var oldest = Records.FirstOrDefault(r => !r.Active && !_outbox.Any(i => i.Record.Id == r.Id));
            if (oldest is null) throw new InvalidOperationException("同时活动的任务过多。");
            Records.Remove(oldest);
        }
        if (record.IsFile && !record.Outgoing) record.FileNoticeSeen = false;
        Records.Add(record);
        RefreshTransferViews();
    }
    private async Task CommitReceivedFileAsync(TransferProgress progress)
    {
        await _dispatcher.InvokeAsync(() => { _pending[ProgressKey(progress)] = progress; Tick(); });
        await _dispatcher.InvokeAsync(SaveJournalAsync).Task.Unwrap();
    }
    private async Task SaveJournalAsync()
    {
        // Only the successful disk snapshot can acknowledge durable reception.
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<List<LanRecord>>(System.Text.Json.JsonSerializer.Serialize(Records.TakeLast(2000).ToList()))!;
        await _journalGate.WaitAsync();
        try
        {
            var retained = await Task.Run(() => _storage.SaveHistory(snapshot));
            _durableReceipts = ReceiptIndex(retained);
        }
        finally { _journalGate.Release(); }
    }
    private async Task TrySaveJournalAsync()
    {
        try { await SaveJournalAsync(); }
        catch (Exception ex) when (Expected(ex)) { Notice = "记录保存失败：" + ex.Message; }
    }
    public static bool Expected(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or FormatException or InvalidOperationException or SocketException or OperationCanceledException or TimeoutException or System.Security.SecurityException or Win32Exception;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _timer.Stop(); _lifetime.Cancel(); _refresh?.Cancel();
        foreach (var cts in _transfers.Values) cts.Cancel();
        _ = StopForExitAsync();
    }
    private async Task StopForExitAsync()
    {
        try { if (_nwt is not null) await _nwt.DisposeAsync(); if (_ipmsg is not null) await _ipmsg.DisposeAsync(); if (_discovery is not null) await _discovery.DisposeAsync(); if (_node is not null) await _node.StopAsync(); }
        catch (Exception ex) when (Expected(ex)) { }
    }
}
