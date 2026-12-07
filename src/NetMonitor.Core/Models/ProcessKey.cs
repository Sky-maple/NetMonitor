namespace NetMonitor.Core.Models;

/// <summary>
/// 进程的唯一身份。
/// <para>
/// 为什么不是单纯的 PID：Windows 的 PID 会被回收复用。若只按 PID 聚合流量，
/// A.exe 退出后 PID 被 B.exe 复用，B 的流量会记到 A 头上，历史统计直接错乱。
/// </para>
/// <para>
/// <see cref="CreationTimeUtcTicks"/> 取 GetProcessTimes 返回的创建时间（UTC FILETIME ticks），
/// 在同一次开机内唯一且单调，因此 (PID, 创建时间) 足以唯一标识一个"进程实例"。
/// 值为 0 表示受保护进程/已退出进程拿不到创建时间，属于低置信度条目。
/// </para>
/// </summary>
public readonly record struct ProcessKey(int Pid, long CreationTimeUtcTicks)
{
    /// <summary>创建时间不可得时的退化身份。</summary>
    public static ProcessKey FromPidOnly(int pid) => new(pid, 0L);

    /// <summary>低置信度：只知道 PID，可能与复用后的新进程混在一起。</summary>
    public bool IsLowConfidence => CreationTimeUtcTicks == 0L;

    public override string ToString() =>
        CreationTimeUtcTicks == 0L ? $"{Pid}:?" : $"{Pid}:{CreationTimeUtcTicks}";
}
