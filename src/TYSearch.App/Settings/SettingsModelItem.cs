using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TYSearch.App.Settings;

internal sealed class SettingsModelItem : INotifyPropertyChanged
{
    public string Id { get; }
    public string Name { get; }
    private string _status = "状态待检测";
    private double _progress;
    private bool _isBusy;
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
    }
    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
