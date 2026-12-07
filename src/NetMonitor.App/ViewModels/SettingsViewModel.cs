using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using NetMonitor.App.Services;
using NetMonitor.Core.Options;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 设置页：只保存用户选择，不直接控制采集器生命周期。
/// <para>
/// 刷新间隔、保留期等改动在下次启动后完整生效——正在运行的 PeriodicTimer 不会中途改周期，
/// 这一点必须在界面上说明，避免用户以为改了立刻生效。
/// </para>
/// </summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private const string AboutTextContent = """
        三层数据模型（三条铁律）
        1. L1 网卡层：GetIfTable2 / MIB_IF_ROW2，NDIS 累计字节，含协议头、重传，且过滤层接口会重复计数。
        2. L2 进程层：ETW Microsoft-Windows-Kernel-Network，socket API 字节，不含协议头与重传。
        3. L3 连接层：GetExtendedTcpTable / UdpTable，只有五元组和状态，Windows 没有按连接的字节计数器。
        三层不能相加，也不能互相换算；连接页的字节数是用 ETW 五元组匹配后的估算值。

        PID 不是身份：(PID, 进程创建时间 FILETIME ticks) 才是。三层防御：缓存命中、Kernel-Process 生命周期事件、周期重校验。
        历史口径：traffic_hourly 是唯一事实表，每分钟批量 UPSERT，默认保留 90 天。
        联网控制：Windows Firewall 真实规则；限速为 1 秒窗口节流，非平滑整形，平滑限速需 WFP callout 内核驱动。

        数据全部保存在本机 %LOCALAPPDATA%\NetMonitor\，不需要账号，不上传任何统计。
        """;

    private readonly MonitorOptions _monitor;
    private readonly AlertOptions _alerts;
    private readonly IStartupService _startup;
    private readonly IConfirmationService _confirmation;

    private string _statusText = string.Empty;
    private bool _startWithWindows;
    private double _thresholdMbps;

    public SettingsViewModel(
        MonitorOptions monitor,
        AlertOptions alerts,
        IStartupService startup,
        IConfirmationService confirmation)
    {
        _monitor = monitor;
        _alerts = alerts;
        _startup = startup;
        _confirmation = confirmation;

        TickIntervalSeconds = monitor.TickInterval.TotalSeconds;
        RetentionDays = monitor.RetentionDays;
        IncludeVirtualAdapters = monitor.IncludeVirtualAdapters;
        MinimizeToTray = monitor.MinimizeToTray;
        UseBackgroundService = monitor.UseBackgroundService;
        ThresholdMbps = alerts.ThroughputThresholdBytesPerSecond / 1024d / 1024d;
        AlertsEnabled = alerts.Enabled;
        NewProcessAlertEnabled = alerts.NewProcessAlertEnabled;
        UnknownProcessAlertEnabled = alerts.UnknownProcessAlertEnabled;
        _startWithWindows = startup.IsEnabled;

        SaveCommand = new RelayCommand(Save);
        ToggleStartupCommand = new RelayCommand(ToggleStartup);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        StatusText = "设置保存在内存配置中；采集周期等参数在下次启动时完整生效。";
    }

    private readonly string _aboutText = AboutTextContent;

    public string AboutText => _aboutText;

    public double TickIntervalSeconds { get; set; }

    public int RetentionDays { get; set; }

    public bool IncludeVirtualAdapters { get; set; }

    public bool MinimizeToTray { get; set; }

    public bool UseBackgroundService { get; set; }

    public bool AlertsEnabled { get; set; }

    public bool NewProcessAlertEnabled { get; set; }

    public bool UnknownProcessAlertEnabled { get; set; }

    public double ThresholdMbps
    {
        get => _thresholdMbps;
        set => SetProperty(ref _thresholdMbps, Math.Clamp(value, 0.1d, 10240d));
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetProperty(ref _startWithWindows, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public RelayCommand SaveCommand { get; }

    public RelayCommand ToggleStartupCommand { get; }

    public RelayCommand OpenDataFolderCommand { get; }

    private void Save()
    {
        _monitor.TickInterval = TimeSpan.FromSeconds(Math.Clamp(TickIntervalSeconds, 0.5d, 10d));
        _monitor.RetentionDays = Math.Clamp(RetentionDays, 1, 3650);
        _monitor.IncludeVirtualAdapters = IncludeVirtualAdapters;
        _monitor.MinimizeToTray = MinimizeToTray;
        _monitor.UseBackgroundService = UseBackgroundService;
        _alerts.Enabled = AlertsEnabled;
        _alerts.NewProcessAlertEnabled = NewProcessAlertEnabled;
        _alerts.UnknownProcessAlertEnabled = UnknownProcessAlertEnabled;
        _alerts.ThroughputThresholdBytesPerSecond = (long)(ThresholdMbps * 1024d * 1024d);

        StatusText = "已保存。刷新间隔与虚拟网卡口径在下次启动后完整生效；告警阈值与保留期已立即生效。";
    }

    private void ToggleStartup()
    {
        bool enable = !_startWithWindows;
        string action = enable ? "启用" : "关闭";

        if (!_confirmation.Confirm(
                "确认开机启动设置",
                $"将{action} NetMonitor 的开机启动任务（任务计划程序，最高权限）。是否继续？",
                dangerous: false))
        {
            StatusText = "已取消。";
            return;
        }

        try
        {
            if (enable)
            {
                _startup.Enable();
            }
            else
            {
                _startup.Disable();
            }

            _startWithWindows = enable;
            OnPropertyChanged(nameof(StartWithWindows));
            StatusText = $"已{action}开机启动。";
        }
        catch (Exception ex)
        {
            StatusText = $"{action}开机启动失败：" + ex.Message;
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppPaths.Root) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText = "打开数据目录失败：" + ex.Message;
        }
    }
}
