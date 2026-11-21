using System.Net.NetworkInformation;

namespace TYPouch.App.FlyingMouse;

public sealed partial class FlyingMouseController
{
    public FlyingMouseAdapter[] NetworkAdapters { get; private set; } = [];

    public async Task RefreshNetworkAdaptersAsync()
    {
        try
        {
            var adapters = await Task.Run(FlyingMouseAdapter.Enumerate);
            if (!_disposed) { NetworkAdapters = adapters; Notify(); }
        }
        catch (NetworkInformationException) { }
    }
    // A transport may fail without changing the user's enabled preference or feature lifetime.
    private void StopTransport(string status)
    {
        Suspend(status, diagnosticReason: FlyingMouseReason.Network, allowAutomaticResume: true);
        _transportStop?.Cancel(); _transportStop = null;
        _listener?.Stop(); _listener = null;
        _discovery?.Dispose(); _discovery = null;
        foreach (var peer in _peers.Values.ToArray()) peer.Channel.Dispose();
        _peers.Clear(); _candidates.Clear(); _connecting.Clear(); _adapter = null;
        _recovering = false; _automaticHold = false; MemberPaused = false;
    }

    private void NetworkInterrupted(string status, Exception? error = null)
    {
        if (!Enabled || _disposed) return;
        Log(FlyingMouseEvent.NetworkFailed, reason: FlyingMouseReason.Network, error: error);
        StopTransport(status);
        _nextNetworkCheck = 0;
        Status = status; Notify();
    }

    internal static FlyingMouseAdapter? SelectAdapter(FlyingMouseAdapter[] adapters, string id, string address, bool paired)
    {
        var previous = adapters.Where(a => a.Id == id).ToArray();
        // Pairing stays on its original interface until the user chooses another one.
        if (previous.Length > 0)
            return previous.FirstOrDefault(a => a.Address.ToString() == address) ?? previous[0];
        if (paired && id.Length > 0) return null;
        return adapters.OrderByDescending(a => a.HasInternet).ThenByDescending(a => a.HasGateway)
            .ThenBy(a => a.Index).ThenBy(a => a.Address.ToString(), StringComparer.Ordinal).FirstOrDefault();
    }

    private async Task CheckNetworkAsync(bool force = false)
    {
        if (_disposed || !Enabled || _networkChecking || (!force && Environment.TickCount64 < _nextNetworkCheck)) return;
        _networkChecking = true;
        var session = _networkStop;
        string selectedId = Preferences.AdapterId, selectedAddress = Preferences.AdapterAddress;
        try
        {
            // Network enumeration and Windows connectivity queries never block the input dispatcher.
            var adapters = await Task.Run(FlyingMouseAdapter.Enumerate);
            if (_disposed || !ReferenceEquals(session, _networkStop) || !Enabled ||
                selectedId != Preferences.AdapterId || selectedAddress != Preferences.AdapterAddress) return;
            NetworkAdapters = adapters;
            var selected = SelectAdapter(adapters, selectedId, selectedAddress, Trusted.Count > 0);
            if (_discovery is not null && _adapter is { } current && selected is not null &&
                current.Id == selected.Id && current.Address.Equals(selected.Address) && current.Mask.Equals(selected.Mask)) return;
            StopTransport("网络变化 · 正在自动重连");
            if (selected is null)
            {
                Status = "已启用 · 等待网络恢复，后台自动重连"; Notify(); return;
            }
            _adapter = selected;
            var transport = CancellationTokenSource.CreateLinkedTokenSource(session!.Token);
            _transportStop = transport;
            _discovery = new(selected, LocalId, Preferences.Host, transport.Token);
            _discovery.Discovered += candidate => _ui.BeginInvoke(() =>
            { if (ReferenceEquals(_transportStop, transport)) OnDiscovered(candidate); });
            _discovery.Fault += _ => _ui.BeginInvoke(() =>
            { if (ReferenceEquals(_transportStop, transport)) NetworkInterrupted("网络中断 · 等待自动重连"); });
            if (!Preferences.Host)
            {
                var listener = new System.Net.Sockets.TcpListener(selected.Address, FlyingMouseNetwork.ControlPort);
                _listener = listener; listener.Start(4);
                _ = AcceptAsync(listener, transport.Token);
            }
            _discovery.Start();
            if (Preferences.AdapterId != selected.Id || Preferences.AdapterAddress != selected.Address.ToString())
            {
                Preferences.AdapterId = selected.Id; Preferences.AdapterAddress = selected.Address.ToString();
                _store.SavePreferences();
            }
            Status = Trusted.Count > 0 ? "已启用 · 正在自动重连已配对电脑" : "已启用 · 正在查找电脑";
            Log(FlyingMouseEvent.Started); Notify();
        }
        catch (Exception e) when (Expected(e) || e is NetworkInformationException)
        {
            if (ReferenceEquals(session, _networkStop) && Enabled) NetworkInterrupted("网络暂不可用 · 后台自动重试", e);
        }
        finally { _networkChecking = false; _nextNetworkCheck = Environment.TickCount64 + 2000; }
    }

    public async Task SelectNetworkAdapterAsync(FlyingMouseAdapter adapter)
    {
        Preferences.AdapterId = adapter.Id; Preferences.AdapterAddress = adapter.Address.ToString();
        _store.SavePreferences();
        if (Enabled) { NetworkInterrupted("网口已更换 · 正在重新连接"); await CheckNetworkAsync(true); }
        else Notify();
    }
}
