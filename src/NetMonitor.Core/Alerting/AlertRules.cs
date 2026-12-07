using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;
using NetMonitor.Core.Options;

namespace NetMonitor.Core.Alerting;

public enum AlertSeverity
{
    Info,
    Warning,
    Critical,
}

/// <summary>一条告警。Id 用于去重与冷却，Detail 直接可展示。</summary>
public sealed record AlertEvent(
    string Id,
    AlertSeverity Severity,
    string Title,
    string Detail,
    DateTimeOffset Utc,
    ProcessKey? Key = null);

/// <summary>规则的输入。规则是纯函数，所有状态都由 <see cref="AlertService"/> 在外部维护。</summary>
public sealed record AlertContext(
    MonitorSnapshot Snapshot,
    AlertOptions Options,
    IReadOnlySet<ProcessKey> KnownProcesses);

public interface IAlertRule
{
    string Id { get; }

    bool Evaluate(in AlertContext context, out AlertEvent? alert);
}

/// <summary>速率阈值：只对单进程合计速率告警，不拿 L1 网卡总量参与。</summary>
public sealed class ThroughputThresholdRule : IAlertRule
{
    public string Id => "throughput";

    public bool Evaluate(in AlertContext context, out AlertEvent? alert)
    {
        alert = null;
        if (!context.Options.Enabled || context.Options.ThroughputThresholdBytesPerSecond <= 0)
        {
            return false;
        }

        foreach (ProcessSnapshot process in context.Snapshot.Processes)
        {
            double rate = process.UploadBytesPerSecond + process.DownloadBytesPerSecond;
            if (rate < context.Options.ThroughputThresholdBytesPerSecond)
            {
                continue;
            }

            alert = new AlertEvent(
                $"{Id}:{process.Key}",
                AlertSeverity.Warning,
                "流量异常偏高",
                $"{process.DisplayName} 当前 {ByteSizeFormatter.FormatRate(rate)}，" +
                $"超过阈值 {ByteSizeFormatter.FormatRate(context.Options.ThroughputThresholdBytesPerSecond)}",
                context.Snapshot.Timestamp,
                process.Key);
            return true;
        }

        return false;
    }
}

/// <summary>新软件首次联网：只对"此前没见过 + 本轮首次联网时间在本次快照内"的进程告警。</summary>
public sealed class NewProcessOnlineRule : IAlertRule
{
    public string Id => "new-process";

    public bool Evaluate(in AlertContext context, out AlertEvent? alert)
    {
        alert = null;
        if (!context.Options.Enabled || !context.Options.NewProcessAlertEnabled)
        {
            return false;
        }

        foreach (ProcessSnapshot process in context.Snapshot.Processes)
        {
            if (context.KnownProcesses.Contains(process.Key)
                || process.FirstOnlineAt is null
                || process.FirstOnlineAt == default)
            {
                continue;
            }

            // 只报"刚刚"首次联网的，避免软件第一次启动时把历史上所有进程都刷一遍。
            if (context.Snapshot.Timestamp - process.FirstOnlineAt.Value > TimeSpan.FromMinutes(2))
            {
                continue;
            }

            alert = new AlertEvent(
                $"{Id}:{process.Key}",
                AlertSeverity.Info,
                "新软件首次联网",
                $"{process.DisplayName} 首次联网，路径：{process.ImagePath ?? "(未获取到)"}",
                context.Snapshot.Timestamp,
                process.Key);
            return true;
        }

        return false;
    }
}

/// <summary>未知进程：拿不到身份/创建时间时提醒，避免"有个东西在联网但我不知道是谁"。</summary>
public sealed class UnknownProcessRule : IAlertRule
{
    public string Id => "unknown-process";

    public bool Evaluate(in AlertContext context, out AlertEvent? alert)
    {
        alert = null;
        if (!context.Options.Enabled || !context.Options.UnknownProcessAlertEnabled)
        {
            return false;
        }

        foreach (ProcessSnapshot process in context.Snapshot.Processes)
        {
            if (!process.LowConfidence && !string.IsNullOrEmpty(process.ImagePath))
            {
                continue;
            }

            alert = new AlertEvent(
                $"{Id}:{process.Key}",
                AlertSeverity.Warning,
                "未知进程产生网络活动",
                $"PID {process.Key.Pid} 无法确认镜像路径或创建时间（可能已退出或为受保护进程），请核实。",
                context.Snapshot.Timestamp,
                process.Key);
            return true;
        }

        return false;
    }
}
