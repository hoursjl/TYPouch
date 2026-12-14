using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TYPouch.App.Settings;

internal sealed class SettingsModelItem : INotifyPropertyChanged
{
    public string Id { get; }
    public string Name { get; }
    private string _status = "状态待检测";
    private double _progress;
    private bool _isBusy;
    private bool _availabilityKnown;
    private bool _installed;
    private bool _repair;
    public bool IsInstalled => _installed;
    public bool CanAct => _availabilityKnown && !IsBusy;
    public string ActionLabel => !_availabilityKnown ? "检测中…" : _installed ? "在线更新" : _repair ? "在线修复" : "在线安装";
    public string Status { get => _status; private set { _status = value; Changed(); } }
    public double Progress { get => _progress; private set { _progress = value; Changed(); } }
    public bool IsBusy { get => _isBusy; private set { _isBusy = value; Changed(); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    public SettingsModelItem(string id, string name) { Id = id; Name = name; }
    public void Update(string status, double? progress, bool isBusy)
    {
        Status = status;
        Progress = progress is { } value && double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0;
        IsBusy = isBusy;
        Changed(nameof(CanAct));
    }
    // Availability comes from validation, never from localized progress text.
    public void SetAvailability(bool installed, bool repair)
    {
        _availabilityKnown = true;
        _installed = installed;
        _repair = repair;
        Changed(nameof(IsInstalled));
        Changed(nameof(CanAct));
        Changed(nameof(ActionLabel));
    }
    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
