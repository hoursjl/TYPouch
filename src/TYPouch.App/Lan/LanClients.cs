using TYPouch.Core.Lan;

namespace TYPouch.App.Lan;

public sealed partial class LanController
{
    private string _deviceViewSignature = "";
    private readonly Dictionary<string, DateTimeOffset> _removedDeviceAt = new(StringComparer.Ordinal);

    internal bool IsRemovedDevice(string peerId) => _removedDeviceAt.ContainsKey(peerId);

    internal void RemoveOfflineDevice(LanDevice device)
    {
        if (!Devices.Contains(device)) return;
        var routes = Devices.Where(d => SameClient(d, device)).ToArray();
        if (routes.Any(d => d.Online)) return;
        if (Records.Any(r => r.IsFile && (r.Active || r.LocalQueuePending || r.PendingReceive) && ClientMatchesRecord(device, r)))
            throw new InvalidOperationException("此设备还有待处理的文件任务，请先完成或取消任务。");

        // Keep history and ignore discovery events queued before removal.
        var removedAt = DateTimeOffset.UtcNow;
        foreach (var route in routes) _removedDeviceAt[route.Id] = removedAt;
        if (_selected is not null && routes.Contains(_selected)) Selected = null;
        foreach (var route in routes) Devices.Remove(route);
        RefreshDeviceView(true);
    }

    // Keep wire identities intact; only the client list combines protocol routes.
    internal static bool SameClient(LanDevice left, LanDevice right) => left.Id == right.Id ||
        SameAddress(left, right.Peer.Address);

    private static bool SameAddress(LanDevice device, string address) =>
        !string.IsNullOrWhiteSpace(address)
        && string.Equals(device.Peer.Address, address, StringComparison.OrdinalIgnoreCase);

    private bool ClientMatchesRecord(LanDevice device, LanRecord record) => device.Id == record.PeerId
        || SameAddress(device, record.PeerAddress)
        || Devices.Any(d => d.Id == record.PeerId && SameClient(d, device));

    private LanDevice PreferredDevice(LanDevice device) => Devices.Where(d => SameClient(d, device))
        .OrderByDescending(d => d.Online)
        .ThenBy(d => d.Peer.Protocol switch { LanProtocol.Native => 0, LanProtocol.Nwt => 1, _ => 2 })
        .ThenByDescending(d => d.Peer.LastSeenUtc).ThenBy(d => d.Id, StringComparer.Ordinal).First();

    private bool SelectedMatches(LanRecord record) => _selected is not null && ClientMatchesRecord(_selected, record);

    private LanPeer? FindPeer(string peerId) => Devices.FirstOrDefault(d => d.Id == peerId)?.Peer;

    private void RefreshDeviceView(bool force = false)
    {
        var signature = string.Join("\n", Devices.Where(d => ReferenceEquals(d, PreferredDevice(d))).Select(d => d.Id));
        if (!force && signature == _deviceViewSignature) return;
        _deviceViewSignature = signature;
        var selected = _selected is null ? null : PreferredDevice(_selected);
        DevicesView.Refresh();
        if (selected is not null) Selected = selected;
    }
}
