using System.IO;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

public sealed partial class FlyingMouseController
{
    private bool _groupSwitching;
    public int ActiveGroup => Preferences.Host ? _store.State.ActiveGroup : Layout?.ActiveGroup ?? 0;
    public IReadOnlyList<string[]> DeviceGroups => Preferences.Host && _store.State.Groups.Count > 0
        ? _store.State.Groups.Select(g => g.ToArray()).ToArray()
        : Layout?.Groups?.Select(g => g.Devices.Select(d => d.Fingerprint).ToArray()).ToArray()
            ?? [Layout?.Devices.Select(d => d.Fingerprint).ToArray() ?? Trusted.Select(t => t.Fingerprint).Append(LocalId).Where(id => id.Length > 0).Take(8).ToArray()];
    public string GroupLabel => $"第 {ActiveGroup + 1} 组";
    public bool GroupIndicatorVisible => Preferences.ShowGroupIndicator && Enabled && DeviceGroups.Count > 1;
    internal bool ActiveMember(string id) => Layout?.Devices.Any(d => d.Fingerprint == id) == true;
    private string[] ActiveOrder => DeviceGroups[ActiveGroup];
    public string DeviceRemark(string id) => string.IsNullOrEmpty(id) ? "" : Preferences.DeviceRemarks.GetValueOrDefault(id) ?? "";
    public string DeviceDisplayName(string id) => DeviceRemark(id) is { Length: > 0 } remark ? remark : DeviceName(id);
    public string DeviceTitle(string id) => DeviceLabel(id) + (DeviceRemark(id) is { Length: > 0 } remark ? " · " + remark : "");

    public void SetDeviceRemark(string id, string? value)
    {
        if (string.IsNullOrEmpty(id) || !(id == LocalId || Trusted.Any(t => t.Fingerprint == id) ||
            DeviceGroups.Any(g => g.Contains(id)))) throw new ArgumentException("请先选择组内电脑。");
        string remark = (value ?? "").Trim();
        if (remark.Length > 40 || remark.Any(char.IsControl)) throw new ArgumentException("备注最多 40 个字符，不能包含换行或控制字符。");
        bool existed = Preferences.DeviceRemarks.TryGetValue(id, out var previous);
        if (remark.Length == 0) Preferences.DeviceRemarks.Remove(id); else Preferences.DeviceRemarks[id] = remark;
        try { _store.SavePreferences(); }
        catch { if (existed) Preferences.DeviceRemarks[id] = previous!; else Preferences.DeviceRemarks.Remove(id); throw; }
        // Display-only edits must not retire input generations or republish signed layouts.
        Changed?.Invoke();
    }

    private void EnsureHostGroups()
    {
        if (!Preferences.Host || LocalId.Length == 0) throw new InvalidOperationException("请先在主机上启用一次飞鼠。");
        var permitted = Trusted.Select(t => t.Fingerprint).Append(LocalId).ToHashSet();
        bool changed = _store.State.Groups.Count == 0;
        if (changed)
            _store.State.Groups.Add((Layout?.Devices.Select(d => d.Fingerprint) ?? permitted).Where(permitted.Contains).Append(LocalId).Distinct().Take(8).ToArray());
        for (int i = 0; i < _store.State.Groups.Count; i++)
        {
            var next = _store.State.Groups[i].Where(permitted.Contains).Append(LocalId).Distinct().Take(8).ToArray();
            changed |= !_store.State.Groups[i].SequenceEqual(next); _store.State.Groups[i] = next;
        }
        _store.State.ActiveGroup = Math.Clamp(_store.State.ActiveGroup, 0, _store.State.Groups.Count - 1);
        if (changed) _store.SaveState();
    }
    private void AssignNewMember(string id)
    {
        EnsureHostGroups();
        if (_store.State.Groups.Any(g => g.Contains(id))) return;
        int group = _store.State.ActiveGroup;
        if (_store.State.Groups[group].Length < 8) _store.State.Groups[group] = [.. _store.State.Groups[group], id];
        _store.SaveState();
    }
    public void AddGroup()
    {
        EnsureHostGroups();
        if (_store.State.Groups.Count >= 4) throw new InvalidOperationException("最多支持 4 个分组。");
        _store.State.Groups.Add([LocalId]);
        try { _store.SaveState(); } catch { _store.State.Groups.RemoveAt(_store.State.Groups.Count - 1); throw; }
        Changed?.Invoke();
    }
    public async Task RemoveGroupAsync(int group)
    {
        EnsureHostGroups();
        if (_store.State.Groups.Count == 1 || group < 0 || group >= _store.State.Groups.Count) throw new InvalidOperationException("至少保留 1 个分组。");
        if (group == ActiveGroup) throw new InvalidOperationException("请先切到其他分组，再删除此组。");
        var previous = _store.State.Groups[group]; int active = ActiveGroup;
        _store.State.Groups.RemoveAt(group);
        if (_store.State.ActiveGroup > group) _store.State.ActiveGroup--;
        try { _store.SaveState(); }
        catch { _store.State.Groups.Insert(group, previous); _store.State.ActiveGroup = active; throw; }
        // Numeric slots changed, so publish their new signed meaning before another switch.
        if (Enabled) await PublishLayoutAsync(ActiveOrder);
        else Changed?.Invoke();
    }
    public async Task SetGroupOrderAsync(int group, IReadOnlyList<string> order)
    {
        EnsureHostGroups();
        if (group < 0 || group >= _store.State.Groups.Count) throw new ArgumentException("分组不存在。");
        var permitted = Trusted.Select(t => t.Fingerprint).Append(LocalId).ToHashSet();
        if (order.Count is < 1 or > 8 || order.Count(id => id == LocalId) != 1 || order.Distinct().Count() != order.Count || order.Any(id => !permitted.Contains(id)))
            throw new ArgumentException("每组须包含主机且电脑不重复，最多 7 台已配对从机。");
        var previous = _store.State.Groups[group];
        _store.State.Groups[group] = order.ToArray();
        try { _store.SaveState(); } catch { _store.State.Groups[group] = previous; throw; }
        if (group == ActiveGroup && Enabled) await PublishLayoutAsync(order);
        else Changed?.Invoke();
    }
    public async Task SelectGroupAsync(int group)
    {
        EnsureHostGroups();
        if (group < 0 || group >= DeviceGroups.Count || group == ActiveGroup || _groupSwitching || _switching || _settingsApplying) return;
        if (Enabled && InputNeutral?.Invoke() != true) { DragNotice("请先松开鼠标按键和键盘，再切换分组。"); return; }
        var session = _networkStop;
        _groupSwitching = true;
        _automaticHold = true;
        long generation = RouteGeneration, revision = _authorityRevision;
        bool Current() => ReferenceEquals(session, _networkStop) && generation == RouteGeneration && revision == _authorityRevision;
        bool resume = false;
        try
        {
            CancelDrag?.Invoke();
            if (Enabled && _peers.TryGetValue(CurrentTarget, out var previous) && Sharing)
            {
                // Retire the sender first; the old receiver confirms key/button release.
                lock (InputGate) { RouteGeneration++; NotifyRouteChanged(); ReleaseInput?.Invoke(); }
                generation = RouteGeneration; revision = _authorityRevision;
                previous.ReleaseAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await previous.Channel.SendAsync("release", new { Epoch = _epoch }, session!.Token);
                if (!await previous.ReleaseAck.Task.WaitAsync(TimeSpan.FromSeconds(2), session.Token)) throw new IOException("原分组尚未释放控制。");
            }
            if (!Current()) return;
            if (Enabled && InputNeutral?.Invoke() != true) throw new InvalidOperationException("切换时按键状态改变。");
            Suspend("正在切换分组", inform: false);
            generation = RouteGeneration; revision = _authorityRevision;
            _store.State.ActiveGroup = group; _store.SaveState();
            if (Enabled)
            {
                var publication = PublishLayoutAsync(ActiveOrder);
                generation = RouteGeneration; revision = _authorityRevision;
                await publication;
            }
            else Changed?.Invoke();
            resume = Current();
        }
        catch (Exception error) when (Expected(error))
        {
            if (Current())
            {
                Suspend("分组切换未完成 · 输入已返回主机", allowAutomaticResume: true);
                generation = RouteGeneration; revision = _authorityRevision; resume = true;
            }
            Log(FlyingMouseEvent.SwitchFailed, error: error);
        }
        finally
        {
            _groupSwitching = false;
            // A late acknowledgement must not undo emergency recovery or a new session.
            if (resume && Current()) _automaticHold = false;
            NotifyRouteChanged(); Notify();
        }
    }
}
