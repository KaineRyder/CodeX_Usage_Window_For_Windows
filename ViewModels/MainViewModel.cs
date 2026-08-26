using System.ComponentModel;
using System.Runtime.CompilerServices;
using CodeXUsageFloat.Models;

namespace CodeXUsageFloat.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private UsageSnapshot _snapshot = UsageSnapshot.Empty("等待同步");
    private string _statusMessage = "正在等待 CodeX CLI…";

    public UsageSnapshot Snapshot { get => _snapshot; private set { _snapshot = value; OnPropertyChanged(); } }
    public string StatusMessage { get => _statusMessage; set { _statusMessage = value; OnPropertyChanged(); } }
    public bool IsSettingsOpen { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Apply(UsageSnapshot snapshot)
    {
        Snapshot = snapshot;
        StatusMessage = snapshot.Warning ?? $"已连接 · {snapshot.UpdatedAt.LocalDateTime:MM/dd HH:mm} 更新";
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
