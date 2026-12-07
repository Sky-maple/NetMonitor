using System.Collections.ObjectModel;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 主窗口 ViewModel：导航 + 全局状态栏。
/// <para>
/// 它不持有采集器，只订阅快照来显示"采集是否健康"——降级必须显式告诉用户，
/// 而不是让界面上的 0 看起来像"没有流量"。
/// </para>
/// </summary>
public sealed class ShellViewModel : ViewModelBase
{
    private NavItem? _selectedNav;
    private string _statusBarText = "正在启动采集引擎…";
    private bool _isDegraded;

    public ShellViewModel(
        DashboardViewModel dashboard,
        ProcessesViewModel processes,
        ConnectionsViewModel connections,
        HistoryViewModel history,
        NetworkControlViewModel control,
        SettingsViewModel settings,
        ISnapshotSource source)
    {
        NavItems = new ObservableCollection<NavItem>
        {
            new("首页", "\uE80F", dashboard),
            new("软件监控", "\uE71D", processes),
            new("网络连接", "\uE774", connections),
            new("历史统计", "\uE81C", history),
            new("网络管理", "\uE72E", control),
            new("设置", "\uE713", settings),
        };

        _selectedNav = NavItems[0];
        VersionText = "v0.4.0 · 完整功能";
        source.SnapshotReady += OnSnapshotReady;
    }

    public ObservableCollection<NavItem> NavItems { get; }

    public NavItem? SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (SetProperty(ref _selectedNav, value))
            {
                OnPropertyChanged(nameof(CurrentPage));
            }
        }
    }

    public ViewModelBase? CurrentPage => _selectedNav?.Page;

    public string VersionText { get; }

    public string StatusBarText
    {
        get => _statusBarText;
        private set => SetProperty(ref _statusBarText, value);
    }

    public bool IsDegraded
    {
        get => _isDegraded;
        private set => SetProperty(ref _isDegraded, value);
    }

    private void OnSnapshotReady(object? sender, MonitorSnapshot snapshot)
        => OnUiThread(() => Apply(snapshot));

    private void Apply(MonitorSnapshot snapshot)
    {
        if (!snapshot.ProcessLevelAvailable)
        {
            IsDegraded = true;
            StatusBarText = snapshot.DegradedReason ?? "进程级采集不可用";
            return;
        }

        if (snapshot.DroppedEvents > 0)
        {
            IsDegraded = true;
            StatusBarText = $"ETW 丢失 {snapshot.DroppedEvents:N0} 个事件，进程级统计偏低";
            return;
        }

        IsDegraded = false;
        StatusBarText = $"管理员权限 · ETW 采集正常 · 会话 NetMonitor-KernelNetwork · " +
                        $"刷新 {snapshot.Elapsed.TotalMilliseconds:0} ms";
    }
}
