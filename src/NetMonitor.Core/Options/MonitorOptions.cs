namespace NetMonitor.Core.Options;

/// <summary>监控循环的可调参数。全部有默认值，设置页后续绑定到这里。</summary>
public sealed class MonitorOptions
{
    /// <summary>主刷新频率。需求规定 1 秒。</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 连接表采样间隔。GetExtendedTcpTable 全量枚举在几千连接时约 2~5ms，
    /// 没必要每秒做，2 秒足够反映"当前连接数"。
    /// </summary>
    public TimeSpan ConnectionSampleInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>进程枚举间隔。</summary>
    public TimeSpan ProcessScanInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>已退出进程条目的清理间隔。</summary>
    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 是否把虚拟/隧道网卡（VPN、TUN、vEthernet、VMware…）也计入总量。
    /// <para>
    /// 默认 false：它们与承载它们的物理网卡统计的是同一批字节，都算就是双计。
    /// 判断逻辑见 <see cref="Models.AdapterPolicy"/>。
    /// </para>
    /// </summary>
    public bool IncludeVirtualAdapters { get; set; }

    /// <summary>只统计指定名字的网卡（null = 全部计入）。</summary>
    public string? PinnedAdapterName { get; set; }

    /// <summary>实时曲线的点数（1Hz 下 60 点 = 最近 1 分钟）。</summary>
    public int ChartPointCount { get; set; } = 60;

    /// <summary>历史数据保留天数，每天 03:00 清理一次。</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>开机启动（由设置页通过任务计划程序实现，这里只保存用户选择）。</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>最小化/关闭窗口时隐藏到系统托盘，监控继续在后台运行。</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>
    /// 使用 Windows Service 采集，UI 只连命名管道。需要先安装并启动 NetMonitor 服务。
    /// 改动后需重启 UI 才生效。
    /// </summary>
    public bool UseBackgroundService { get; set; }

}
