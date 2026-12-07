using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;
using NetMonitor.Storage;
using Xunit;

namespace NetMonitor.Core.Tests;

public sealed class ControlStoreTests : IDisposable
{
    private readonly string _databasePath;
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    public ControlStoreTests()
        => _databasePath = Path.Combine(Path.GetTempPath(), $"netmonitor-ctrl-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }

    [Fact]
    public void SaveBatch_持久化上下行限额与方向状态()
    {
        var store = new SqliteControlStore(_databasePath, NullLogger<SqliteControlStore>.Instance);
        var rules = new[]
        {
            new ControlRule(@"C:\a.exe", "A", ControlMode.Throttled, 0, T0, "批量", false,
                256 * 1024, 5 * 1024 * 1024, true, false),
            new ControlRule(@"C:\b.exe", "B", ControlMode.Blocked, 0, T0, "批量", true),
        };

        int saved = store.SaveBatch(rules);
        IReadOnlyList<ControlRule> loaded = store.Load();

        Assert.Equal(2, saved);
        Assert.Equal(2, loaded.Count);
        ControlRule a = loaded.Single(r => r.AppPath == @"C:\a.exe");
        Assert.Equal(256 * 1024, a.UploadBytesPerSecond);
        Assert.Equal(5 * 1024 * 1024, a.DownloadBytesPerSecond);
        Assert.True(a.OutboundThrottled);
        Assert.False(a.InboundThrottled);
        Assert.Equal("批量", a.Reason);
    }

    [Fact]
    public void Open_旧库自动补列_不丢已有规则()
    {
        // 模拟 v0.5 旧表：只有原始 7 列
        using (SqliteConnection connection = new($"Data Source={_databasePath}"))
        {
            connection.Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE control_rules (
                    app_path TEXT PRIMARY KEY, display_name TEXT NOT NULL,
                    mode TEXT NOT NULL, limit_bps INTEGER NOT NULL DEFAULT 0,
                    created_utc INTEGER NOT NULL, reason TEXT,
                    enforced INTEGER NOT NULL DEFAULT 1);
                CREATE TABLE control_audit (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, app_path TEXT NOT NULL,
                    action TEXT NOT NULL, detail TEXT NOT NULL, utc INTEGER NOT NULL);
                INSERT INTO control_rules VALUES ('C:\old.exe', 'Old', 'Blocked', 0, 1765080000, 'legacy', 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new SqliteControlStore(_databasePath, NullLogger<SqliteControlStore>.Instance);
        IReadOnlyList<ControlRule> loaded = store.Load();

        ControlRule old = Assert.Single(loaded);
        Assert.Equal(@"C:\old.exe", old.AppPath);
        Assert.Equal(ControlMode.Blocked, old.Mode);
        Assert.Equal(0, old.UploadBytesPerSecond); // 新列有默认值
        Assert.False(old.InboundThrottled);

        // 升级后能正常写入新字段
        store.Save(old with { UploadBytesPerSecond = 1024, InboundThrottled = true });
        Assert.Equal(1024, Assert.Single(store.Load()).UploadBytesPerSecond);
    }
}
