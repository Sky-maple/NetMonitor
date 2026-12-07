namespace NetMonitor.Core.Options;

/// <summary>告警阈值配置。全部可在设置页调整，规则本身保持无状态。</summary>
public sealed class AlertOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>单进程上下行合计速率超过该值（字节/秒）时触发。默认 10 MB/s。</summary>
    public long ThroughputThresholdBytesPerSecond { get; set; } = 10L * 1024 * 1024;

    public bool NewProcessAlertEnabled { get; set; } = true;

    public bool UnknownProcessAlertEnabled { get; set; } = true;

    /// <summary>同一进程同类告警的最小间隔，避免每秒刷屏。</summary>
    public int CooldownSeconds { get; set; } = 120;
}
