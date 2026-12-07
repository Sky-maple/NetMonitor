using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;
using NetMonitor.Storage;
using Xunit;

namespace NetMonitor.Core.Tests;

public sealed class SqliteHistoryStoreTests : IDisposable
{
    private readonly string _databasePath;
    private readonly SqliteHistoryStore _store;
    private static readonly DateTimeOffset Hour = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    public SqliteHistoryStoreTests()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"netmonitor-test-{Guid.NewGuid():N}.db");
        _store = new SqliteHistoryStore(_databasePath, NullLogger<SqliteHistoryStore>.Instance, 90);
    }

    public void Dispose()
    {
        _store.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // 连接池会保留到底层 sqlite3 句柄，测试结束前必须清池才能删临时库。
        SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }

    [Fact]
    public void Flush_Persists_Process_And_Adapter_Hours()
    {
        ProcessKey key = new(4242, 638700000000000000L);
        var tick = new ProcessTrafficTick(key, 1000, 2000, Hour);
        var row = Row(key, "chrome.exe", "Google Chrome");

        _store.Record(Hour, new[] { tick }, new[] { row }, new[] { new AdapterHourSample(7, "以太网", 500, 900) });
        _store.Flush();

        HistoryBucket total = _store.GetTotal(Hour, Hour.AddHours(1));
        Assert.Equal(1000, total.UpBytes);
        Assert.Equal(2000, total.DownBytes);

        IReadOnlyList<HistoryBucket> buckets = _store.GetBuckets(
            Hour,
            Hour.AddHours(1),
            HistoryGranularity.Hour,
            TimeSpan.Zero);
        Assert.Single(buckets);
        Assert.Equal(1000, buckets[0].UpBytes);

        IReadOnlyList<HistoryBucket> adapter = _store.GetAdapterSeries(
            Hour,
            Hour.AddHours(1),
            7,
            HistoryGranularity.Day,
            TimeSpan.Zero);
        Assert.Single(adapter);
        Assert.Equal(500, adapter[0].UpBytes);
        Assert.Equal(900, adapter[0].DownBytes);
    }

    [Fact]
    public void Two_Record_Calls_In_Same_Hour_Accumulate()
    {
        ProcessKey key = new(4242, 638700000000000000L);
        var row = Row(key, "curl.exe", "curl");

        _store.Record(Hour, new[] { new ProcessTrafficTick(key, 10, 20, Hour) }, new[] { row }, Array.Empty<AdapterHourSample>());
        _store.Record(Hour.AddMinutes(1), new[] { new ProcessTrafficTick(key, 5, 7, Hour) }, new[] { row }, Array.Empty<AdapterHourSample>());
        _store.Flush();

        HistoryBucket total = _store.GetTotal(Hour, Hour.AddHours(1));
        Assert.Equal(15, total.UpBytes);
        Assert.Equal(27, total.DownBytes);
    }

    [Fact]
    public void Ranking_Uses_Catalog_DisplayName_And_Is_Sorted_By_Total()
    {
        ProcessKey small = new(1, 100);
        ProcessKey large = new(2, 200);

        _store.Record(
            Hour,
            new[]
            {
                new ProcessTrafficTick(small, 10, 10, Hour),
                new ProcessTrafficTick(large, 500, 500, Hour),
            },
            new[] { Row(small, "a.exe", "Small App"), Row(large, "b.exe", "Large App") },
            Array.Empty<AdapterHourSample>());
        _store.Flush();

        IReadOnlyList<HistoryRankRow> ranking = _store.GetRanking(Hour, Hour.AddHours(1));
        Assert.Equal(2, ranking.Count);
        Assert.Equal("Large App", ranking[0].DisplayName);
        Assert.Equal(1000, ranking[0].TotalBytes);
        Assert.Equal("Small App", ranking[1].DisplayName);
    }

    [Fact]
    public void Empty_Flush_Is_NoOp_And_Query_Returns_Zero()
    {
        _store.Flush();

        HistoryBucket total = _store.GetTotal(Hour, Hour.AddHours(1));
        Assert.Equal(0, total.UpBytes);
        Assert.Equal(0, total.DownBytes);
        Assert.Empty(_store.GetRanking(Hour, Hour.AddHours(1)));
    }

    private static ProcessSnapshot Row(ProcessKey key, string name, string displayName)
        => new(
            key,
            name,
            @"C:\tools\" + name,
            displayName,
            Hour.AddMinutes(-1),
            Hour,
            0,
            0,
            0,
            0,
            0,
            false,
            false);
}
