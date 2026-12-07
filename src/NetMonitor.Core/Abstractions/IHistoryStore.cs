using NetMonitor.Core.Accounting;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;

namespace NetMonitor.Core.Abstractions;

/// <summary>一次采样里单块网卡的字节增量（L1 口径，与进程层分开存）。</summary>
public readonly record struct AdapterHourSample(
    ulong Luid,
    string Name,
    long UpBytes,
    long DownBytes);

/// <summary>
/// 历史写入端。实现方负责"每秒接增量、每分钟批量落库"，调用方（监控循环）不碰数据库。
/// </summary>
public interface IHistorySink
{
    void Record(
        DateTimeOffset utcNow,
        IReadOnlyList<ProcessTrafficTick> processTicks,
        IReadOnlyList<ProcessSnapshot> processRows,
        IReadOnlyList<AdapterHourSample> adapters);

    /// <summary>把内存中的脏数据立即写库。退出时必须调用。</summary>
    void Flush();
}

public enum HistoryGranularity
{
    Hour,
    Day,
    Week,
    Month,
}

/// <summary>一个时间桶的上下行合计。</summary>
public readonly record struct HistoryBucket(DateTimeOffset StartUtc, long UpBytes, long DownBytes);

/// <summary>排行榜中的一行。</summary>
public sealed record HistoryRankRow(
    string ProcKey,
    string DisplayName,
    string? ImagePath,
    long UpBytes,
    long DownBytes)
{
    public long TotalBytes => UpBytes + DownBytes;

    public string UpText => ByteSizeFormatter.FormatBytes(UpBytes);

    public string DownText => ByteSizeFormatter.FormatBytes(DownBytes);
}

/// <summary>历史读取端。UI 只依赖这个接口，不关心底层是 SQLite 还是别的。</summary>
public interface IHistoryReader
{
    HistoryBucket GetTotal(DateTimeOffset fromUtc, DateTimeOffset toUtc, string? procKey = null);

    IReadOnlyList<HistoryBucket> GetBuckets(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        HistoryGranularity granularity,
        TimeSpan localOffset,
        string? procKey = null);

    IReadOnlyList<HistoryRankRow> GetRanking(DateTimeOffset fromUtc, DateTimeOffset toUtc, int topN = 20);

    IReadOnlyList<HistoryBucket> GetAdapterSeries(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        ulong luid,
        HistoryGranularity granularity,
        TimeSpan localOffset);

    IReadOnlyList<string> GetKnownAdapters();
}
