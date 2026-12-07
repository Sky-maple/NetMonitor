namespace NetMonitor.Core.Models;

/// <summary>单块网卡的本轮采样结果（含速率）。</summary>
public sealed record AdapterSnapshot(
    ulong Luid,
    uint Index,
    string Name,
    string Description,
    int IfType,
    bool IsUp,
    ulong LinkSpeed,
    double UploadBytesPerSecond,
    double DownloadBytesPerSecond,
    bool IsIncluded);

/// <summary>单个进程实例的本轮采样结果（含速率）。</summary>
public sealed record ProcessSnapshot(
    ProcessKey Key,
    string Name,
    string? ImagePath,
    string? Description,
    DateTimeOffset? StartTime,
    DateTimeOffset? FirstOnlineAt,
    long UploadBytes,
    long DownloadBytes,
    double UploadBytesPerSecond,
    double DownloadBytesPerSecond,
    int ConnectionCount,
    bool IsSystem,
    bool LowConfidence)
{
    /// <summary>与数据源无关的展示名：优先文件描述，其次进程名。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Description) ? Name : Description;
}

/// <summary>
/// 一次刷新周期的完整、不可变快照。
/// <para>
/// 采集线程与 UI 之间只传这个对象：UI 拿不到任何可变状态，
/// 也就不需要加锁、不会读到半更新的数据，更不会在 UI 线程上阻塞采集。
/// </para>
/// </summary>
public sealed record MonitorSnapshot
{
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>距离上一轮的实际间隔，用于把字节差换算成速率。</summary>
    public required TimeSpan Elapsed { get; init; }

    /// <summary>全部"计入统计"的网卡合计上传速率（字节/秒）。</summary>
    public required double UploadBytesPerSecond { get; init; }

    public required double DownloadBytesPerSecond { get; init; }

    /// <summary>今日累计（网卡层口径），应用启动后开始计算；跨零点自动归零。</summary>
    public required long UploadBytesToday { get; init; }

    public required long DownloadBytesToday { get; init; }

    /// <summary>连接条数（TCP + UDP，IPv4 + IPv6）。</summary>
    public required int ConnectionCount { get; init; }

    /// <summary>
    /// 连接详情（L3 五元组 + ETW 匹配出的<b>估算</b>字节数）。
    /// 非 required 是为了兼容只关心总量与进程层的一阶段调用方。
    /// </summary>
    public IReadOnlyList<ConnectionSnapshot> Connections { get; init; } = Array.Empty<ConnectionSnapshot>();

    /// <summary>本轮流量最大的网卡名，作为"当前活动网卡"。</summary>
    public string? ActiveAdapterName { get; init; }

    public required IReadOnlyList<AdapterSnapshot> Adapters { get; init; }

    public required IReadOnlyList<ProcessSnapshot> Processes { get; init; }

    /// <summary>进程级采集是否可用（false 表示 ETW 未启动，UI 必须提示而不是显示 0）。</summary>
    public required bool ProcessLevelAvailable { get; init; }

    public string? DegradedReason { get; init; }

    /// <summary>ETW 会话丢失的事件数（缓冲区溢出）。非 0 表示进程层统计偏低。</summary>
    public long DroppedEvents { get; init; }
}
