using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;

namespace NetMonitor.Storage;

/// <summary>
/// SQLite 历史仓储。实现了方案 §6 定稿的 schema，并做了两点工程化补充：
/// ① <c>adapter_catalog</c> 保存 LUID → 网卡名（原 schema 只有数字 LUID，界面没法显示）；
/// ② 所有写入都先在内存按小时累计，每分钟单事务 UPSERT，绝不每秒写盘。
/// <para>
/// 读写各用一条连接 + 各自的锁。WAL 模式下读不阻塞写，UI 查询大范围历史时不会卡住采集线程。
/// </para>
/// </summary>
public sealed class SqliteHistoryStore : IHistorySink, IHistoryReader, IAsyncDisposable
{
    private const long HourSeconds = 3600L;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(1);

    private readonly string _connectionString;
    private readonly ILogger<SqliteHistoryStore> _logger;
    private readonly int _retentionDays;
    private readonly object _writeGate = new();
    private readonly object _readGate = new();
    private SqliteConnection? _writeConnection;

    private readonly Dictionary<(long Hour, string ProcKey), (long Up, long Down)> _processPending = new();
    private readonly Dictionary<(long Hour, ulong Luid), (long Up, long Down)> _adapterPending = new();
    private readonly Dictionary<string, CatalogValue> _catalogPending = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, string> _adapterNames = new();

    private CancellationTokenSource? _cts;
    private Task? _background;
    private bool _disposed;

    public SqliteHistoryStore(
        string databasePath,
        ILogger<SqliteHistoryStore> logger,
        int retentionDays = 90)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("数据库路径不能为空", nameof(databasePath));
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 10,
        };

        _connectionString = builder.ToString();
        _logger = logger;
        _retentionDays = Math.Max(1, retentionDays);

        _writeConnection = CreateConnection();
        EnsureSchema(_writeConnection);
        LoadAdapterNames(_writeConnection);
    }

    public string DatabasePath => _connectionString;

    /// <summary>启动每分钟落库 + 每日 03:00 清理的后台循环。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_background is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        _background = Task.Run(() => RunAsync(token), CancellationToken.None);
        _logger.LogInformation("历史落库已启动：每分钟批量写入，保留 {Days} 天", _retentionDays);
    }

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        DateOnly? lastCleanup = null;

        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                Flush();

                DateTimeOffset localNow = DateTimeOffset.Now;
                DateOnly today = DateOnly.FromDateTime(localNow.DateTime);
                if (localNow.Hour == 3 && lastCleanup != today)
                {
                    Cleanup();
                    lastCleanup = today;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "后台落库失败，下一分钟重试");
            }
        }
    }

    /// <summary>停止后台循环并做最后一次落库。</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts = _cts;
        Task? background = _background;
        _cts = null;
        _background = null;

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (background is not null)
        {
            try
            {
                await background.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
        }

        cts?.Dispose();

        try
        {
            Flush();
            Cleanup();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "退出时落库/清理失败");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);

        lock (_writeGate)
        {
            _writeConnection?.Dispose();
            _writeConnection = null;
        }
    }

    // ------------------------------------------------------------- 写入

    public void Record(
        DateTimeOffset utcNow,
        IReadOnlyList<ProcessTrafficTick> processTicks,
        IReadOnlyList<ProcessSnapshot> processRows,
        IReadOnlyList<AdapterHourSample> adapters)
    {
        if (_disposed)
        {
            return;
        }

        long hour = utcNow.ToUnixTimeSeconds() / HourSeconds * HourSeconds;

        var rowsByKey = new Dictionary<string, ProcessSnapshot>(processRows.Count, StringComparer.Ordinal);
        foreach (ProcessSnapshot row in processRows)
        {
            rowsByKey[row.Key.ToString()] = row;
        }

        lock (_writeGate)
        {
            foreach (ProcessTrafficTick tick in processTicks)
            {
                if (tick.UploadBytes <= 0 && tick.DownloadBytes <= 0)
                {
                    continue;
                }

                string key = tick.Key.ToString();
                var k = (hour, key);
                _processPending.TryGetValue(k, out (long Up, long Down) current);
                _processPending[k] = (
                    current.Up + Math.Max(0, tick.UploadBytes),
                    current.Down + Math.Max(0, tick.DownloadBytes));

                if (rowsByKey.TryGetValue(key, out ProcessSnapshot? row))
                {
                    RegisterCatalog(key, row, tick.FirstOnlineAt, utcNow);
                }
            }

            foreach (AdapterHourSample adapter in adapters)
            {
                if (adapter.UpBytes <= 0 && adapter.DownBytes <= 0)
                {
                    continue;
                }

                var k = (hour, adapter.Luid);
                _adapterPending.TryGetValue(k, out (long Up, long Down) current);
                _adapterPending[k] = (
                    current.Up + Math.Max(0, adapter.UpBytes),
                    current.Down + Math.Max(0, adapter.DownBytes));

                if (!string.IsNullOrEmpty(adapter.Name))
                {
                    _adapterNames[adapter.Luid] = adapter.Name;
                }
            }
        }
    }

    /// <summary>调用方必须持有 <see cref="_writeGate"/>。</summary>
    private void RegisterCatalog(string key, ProcessSnapshot row, DateTimeOffset firstOnline, DateTimeOffset now)
    {
        if (_catalogPending.TryGetValue(key, out CatalogValue? existing))
        {
            if (existing.FirstOnline is null && firstOnline != default)
            {
                existing.FirstOnline = firstOnline.ToUnixTimeSeconds();
            }

            return;
        }

        _catalogPending[key] = new CatalogValue
        {
            Pid = row.Key.Pid,
            ImagePath = row.ImagePath,
            DisplayName = row.DisplayName,
            FirstSeenUtc = now.ToUnixTimeSeconds(),
            FirstOnline = firstOnline == default ? (long?)null : firstOnline.ToUnixTimeSeconds(),
            IsSystem = row.IsSystem,
        };
    }

    public void Flush()
    {
        Dictionary<(long Hour, string Key), (long Up, long Down)> processes;
        Dictionary<(long Hour, ulong Luid), (long Up, long Down)> adapters;
        Dictionary<string, CatalogValue> catalog;
        Dictionary<ulong, string> adapterNames;

        lock (_writeGate)
        {
            if (_processPending.Count == 0 && _adapterPending.Count == 0 && _catalogPending.Count == 0)
            {
                return;
            }

            processes = new Dictionary<(long, string), (long, long)>(_processPending);
            adapters = new Dictionary<(long, ulong), (long, long)>(_adapterPending);
            catalog = new Dictionary<string, CatalogValue>(_catalogPending, StringComparer.Ordinal);
            adapterNames = new Dictionary<ulong, string>(_adapterNames);
            _processPending.Clear();
            _adapterPending.Clear();
            _catalogPending.Clear();
        }

        try
        {
            using SqliteConnection connection = CreateConnection();
            connection.Open();
            using SqliteTransaction tx = connection.BeginTransaction();

            using (SqliteCommand cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO process_catalog
                        (proc_key, pid, image_path, display_name, first_seen_utc, first_online_utc, is_system)
                    VALUES
                        ($key, $pid, $path, $name, $first, $online, $system)
                    ON CONFLICT(proc_key) DO UPDATE SET
                        display_name = excluded.display_name,
                        first_online_utc = COALESCE(process_catalog.first_online_utc, excluded.first_online_utc);
                    """;
                SqliteParameter key = cmd.Parameters.Add("$key", SqliteType.Text);
                SqliteParameter pid = cmd.Parameters.Add("$pid", SqliteType.Integer);
                SqliteParameter path = cmd.Parameters.Add("$path", SqliteType.Text);
                SqliteParameter name = cmd.Parameters.Add("$name", SqliteType.Text);
                SqliteParameter first = cmd.Parameters.Add("$first", SqliteType.Integer);
                SqliteParameter online = cmd.Parameters.Add("$online", SqliteType.Integer);
                SqliteParameter system = cmd.Parameters.Add("$system", SqliteType.Integer);

                foreach ((string keyText, CatalogValue value) in catalog)
                {
                    key.Value = keyText;
                    pid.Value = value.Pid;
                    path.Value = (object?)value.ImagePath ?? DBNull.Value;
                    name.Value = value.DisplayName;
                    first.Value = value.FirstSeenUtc;
                    online.Value = (object?)value.FirstOnline ?? DBNull.Value;
                    system.Value = value.IsSystem ? 1 : 0;
                    cmd.ExecuteNonQuery();
                }
            }

            using (SqliteCommand cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO traffic_hourly (hour_utc, proc_key, up_bytes, down_bytes)
                    VALUES ($hour, $key, $up, $down)
                    ON CONFLICT(hour_utc, proc_key) DO UPDATE SET
                        up_bytes = traffic_hourly.up_bytes + excluded.up_bytes,
                        down_bytes = traffic_hourly.down_bytes + excluded.down_bytes;
                    """;
                SqliteParameter hour = cmd.Parameters.Add("$hour", SqliteType.Integer);
                SqliteParameter key = cmd.Parameters.Add("$key", SqliteType.Text);
                SqliteParameter up = cmd.Parameters.Add("$up", SqliteType.Integer);
                SqliteParameter down = cmd.Parameters.Add("$down", SqliteType.Integer);

                foreach (((long hourValue, string keyText), (long upValue, long downValue)) in processes)
                {
                    hour.Value = hourValue;
                    key.Value = keyText;
                    up.Value = upValue;
                    down.Value = downValue;
                    cmd.ExecuteNonQuery();
                }
            }

            using (SqliteCommand cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO adapter_hourly (hour_utc, adapter_luid, up_bytes, down_bytes)
                    VALUES ($hour, $luid, $up, $down)
                    ON CONFLICT(hour_utc, adapter_luid) DO UPDATE SET
                        up_bytes = adapter_hourly.up_bytes + excluded.up_bytes,
                        down_bytes = adapter_hourly.down_bytes + excluded.down_bytes;
                    """;
                SqliteParameter hour = cmd.Parameters.Add("$hour", SqliteType.Integer);
                SqliteParameter luid = cmd.Parameters.Add("$luid", SqliteType.Integer);
                SqliteParameter up = cmd.Parameters.Add("$up", SqliteType.Integer);
                SqliteParameter down = cmd.Parameters.Add("$down", SqliteType.Integer);

                foreach (((long hourValue, ulong luidValue), (long upValue, long downValue)) in adapters)
                {
                    hour.Value = hourValue;
                    luid.Value = (long)luidValue;
                    up.Value = upValue;
                    down.Value = downValue;
                    cmd.ExecuteNonQuery();
                }
            }

            using (SqliteCommand cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO adapter_catalog (adapter_luid, name, last_seen_utc)
                    VALUES ($luid, $name, $seen)
                    ON CONFLICT(adapter_luid) DO UPDATE SET
                        name = excluded.name,
                        last_seen_utc = excluded.last_seen_utc;
                    """;
                SqliteParameter luid = cmd.Parameters.Add("$luid", SqliteType.Integer);
                SqliteParameter name = cmd.Parameters.Add("$name", SqliteType.Text);
                SqliteParameter seen = cmd.Parameters.Add("$seen", SqliteType.Integer);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                foreach ((ulong luidValue, string adapterName) in adapterNames)
                {
                    luid.Value = (long)luidValue;
                    name.Value = adapterName;
                    seen.Value = now;
                    cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
            _logger.LogDebug(
                "历史批量写入完成：进程 {Proc} 行 / 网卡 {Adapter} 行 / 档案 {Catalog} 行",
                processes.Count,
                adapters.Count,
                catalog.Count);
        }
        catch (Exception ex)
        {
            // 写失败不能让这一分钟的数据凭空消失：把增量并回待写集合，下一轮重试。
            lock (_writeGate)
            {
                MergeBack(_processPending, processes);
                MergeBack(_adapterPending, adapters);
                foreach ((string k, CatalogValue v) in catalog)
                {
                    _catalogPending.TryAdd(k, v);
                }

                foreach ((ulong k, string v) in adapterNames)
                {
                    _adapterNames[k] = v;
                }
            }

            _logger.LogError(ex, "历史批量写入失败，已回滚到内存等待重试");
            throw;
        }
    }

    private static void MergeBack<TKey>(
        Dictionary<TKey, (long Up, long Down)> target,
        Dictionary<TKey, (long Up, long Down)> source) where TKey : notnull
    {
        foreach ((TKey key, (long up, long down)) in source)
        {
            target.TryGetValue(key, out (long Up, long Down) current);
            target[key] = (current.Up + up, current.Down + down);
        }
    }

    public int Cleanup()
    {
        long cutoff = DateTimeOffset.UtcNow.AddDays(-_retentionDays).ToUnixTimeSeconds();

        lock (_writeGate)
        {
            using SqliteConnection connection = CreateConnection();
            connection.Open();

            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM traffic_hourly WHERE hour_utc < $cutoff;"
                              + " DELETE FROM adapter_hourly WHERE hour_utc < $cutoff;"
                              + " PRAGMA incremental_vacuum;";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            int removed = cmd.ExecuteNonQuery();

            if (removed > 0)
            {
                _logger.LogInformation("历史清理完成，删除 {Count} 个旧行（保留 {Days} 天）", removed, _retentionDays);
            }

            return removed;
        }
    }

    // ------------------------------------------------------------- 读取

    public HistoryBucket GetTotal(DateTimeOffset fromUtc, DateTimeOffset toUtc, string? procKey = null)
    {
        using SqliteConnection connection = OpenRead();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(up_bytes), 0), COALESCE(SUM(down_bytes), 0)
            FROM traffic_hourly
            WHERE hour_utc >= $from AND hour_utc < $to
            """ + (procKey is null ? string.Empty : " AND proc_key = $key");
        cmd.Parameters.AddWithValue("$from", fromUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$to", toUtc.ToUnixTimeSeconds());
        if (procKey is not null)
        {
            cmd.Parameters.AddWithValue("$key", procKey);
        }

        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read()
            ? new HistoryBucket(fromUtc, reader.GetInt64(0), reader.GetInt64(1))
            : new HistoryBucket(fromUtc, 0, 0);
    }

    public IReadOnlyList<HistoryBucket> GetBuckets(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        HistoryGranularity granularity,
        TimeSpan localOffset,
        string? procKey = null)
        => QueryBuckets(
            """
            SELECT ((hour_utc + $offset) / $span) * $span - $offset AS bucket,
                   SUM(up_bytes) AS up, SUM(down_bytes) AS down
            FROM traffic_hourly
            WHERE hour_utc >= $from AND hour_utc < $to
            """,
            fromUtc,
            toUtc,
            granularity,
            localOffset,
            procKey);

    public IReadOnlyList<HistoryBucket> GetAdapterSeries(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        ulong luid,
        HistoryGranularity granularity,
        TimeSpan localOffset)
        => QueryBuckets(
            """
            SELECT ((hour_utc + $offset) / $span) * $span - $offset AS bucket,
                   SUM(up_bytes) AS up, SUM(down_bytes) AS down
            FROM adapter_hourly
            WHERE hour_utc >= $from AND hour_utc < $to AND adapter_luid = $luid
            """,
            fromUtc,
            toUtc,
            granularity,
            localOffset,
            null,
            luid);

    private List<HistoryBucket> QueryBuckets(
        string sql,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        HistoryGranularity granularity,
        TimeSpan localOffset,
        string? procKey,
        ulong? luid = null)
    {
        long span = GranularitySeconds(granularity);
        long offset = (long)localOffset.TotalSeconds;

        // 把本地时间对齐到整点/零点/周一零点。用桶起点反推 UTC，避免跨时区偏移一天。
        long fromLocal = fromUtc.ToUnixTimeSeconds() + offset;
        long toLocal = toUtc.ToUnixTimeSeconds() + offset;
        long alignedFrom = fromLocal / span * span - offset;
        long alignedTo = (toLocal / span + 1) * span - offset;

        var result = new List<HistoryBucket>();
        lock (_readGate)
        {
            using SqliteConnection connection = CreateConnection();
            connection.Open();

            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = sql + " GROUP BY bucket ORDER BY bucket;";
            cmd.Parameters.AddWithValue("$from", alignedFrom);
            cmd.Parameters.AddWithValue("$to", alignedTo);
            cmd.Parameters.AddWithValue("$span", span);
            cmd.Parameters.AddWithValue("$offset", offset);
            if (procKey is not null)
            {
                cmd.Parameters.AddWithValue("$key", procKey);
            }

            if (luid is not null)
            {
                cmd.Parameters.AddWithValue("$luid", (long)luid.Value);
            }

            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new HistoryBucket(
                    DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)),
                    reader.GetInt64(1),
                    reader.GetInt64(2)));
            }
        }

        return result;
    }

    public IReadOnlyList<HistoryRankRow> GetRanking(DateTimeOffset fromUtc, DateTimeOffset toUtc, int topN = 20)
    {
        var result = new List<HistoryRankRow>();

        lock (_readGate)
        {
            using SqliteConnection connection = CreateConnection();
            connection.Open();

            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT h.proc_key, COALESCE(c.display_name, h.proc_key) AS display_name,
                       c.image_path, SUM(h.up_bytes) AS up, SUM(h.down_bytes) AS down
                FROM traffic_hourly h
                LEFT JOIN process_catalog c ON c.proc_key = h.proc_key
                WHERE h.hour_utc >= $from AND h.hour_utc < $to
                GROUP BY h.proc_key
                ORDER BY (up + down) DESC
                LIMIT $top;
                """;
            cmd.Parameters.AddWithValue("$from", fromUtc.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$to", toUtc.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$top", Math.Clamp(topN, 1, 200));

            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new HistoryRankRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4)));
            }
        }

        return result;
    }

    public IReadOnlyList<string> GetKnownAdapters()
    {
        var result = new List<string>();

        lock (_readGate)
        {
            using SqliteConnection connection = CreateConnection();
            connection.Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT name FROM adapter_catalog ORDER BY name;";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(reader.GetString(0));
            }
        }

        return result;
    }

    /// <summary>按网卡名反查 LUID，供 UI 下拉框使用。</summary>
    public bool TryGetLuid(string name, out ulong luid)
    {
        lock (_readGate)
        {
            using SqliteConnection connection = CreateConnection();
            connection.Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT adapter_luid FROM adapter_catalog WHERE name = $name LIMIT 1;";
            cmd.Parameters.AddWithValue("$name", name);
            object? value = cmd.ExecuteScalar();
            if (value is not null)
            {
                luid = unchecked((ulong)Convert.ToInt64(value));
                return true;
            }
        }

        luid = 0;
        return false;
    }

    // ------------------------------------------------------------- 基础设施

    private SqliteConnection OpenRead()
    {
        var connection = CreateConnection();
        connection.Open();
        return connection;
    }

    private SqliteConnection CreateConnection() => new(_connectionString);

    private static long GranularitySeconds(HistoryGranularity granularity) => granularity switch
    {
        HistoryGranularity.Hour => 3600L,
        HistoryGranularity.Day => 86400L,
        HistoryGranularity.Week => 604800L,
        HistoryGranularity.Month => 2592000L,
        _ => 3600L,
    };

    private static void EnsureSchema(SqliteConnection connection)
    {
        connection.Open();

        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA auto_vacuum = INCREMENTAL;
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA temp_store = MEMORY;

            CREATE TABLE IF NOT EXISTS process_catalog (
                proc_key        TEXT PRIMARY KEY,
                pid             INTEGER NOT NULL,
                image_path      TEXT,
                display_name    TEXT NOT NULL,
                first_seen_utc  INTEGER NOT NULL,
                first_online_utc INTEGER,
                is_system       INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS traffic_hourly (
                hour_utc   INTEGER NOT NULL,
                proc_key   TEXT NOT NULL,
                up_bytes   INTEGER NOT NULL DEFAULT 0,
                down_bytes INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (hour_utc, proc_key)
            ) WITHOUT ROWID;

            CREATE INDEX IF NOT EXISTS idx_hourly_proc ON traffic_hourly(proc_key, hour_utc);
            CREATE INDEX IF NOT EXISTS idx_hourly_hour ON traffic_hourly(hour_utc);

            CREATE TABLE IF NOT EXISTS adapter_hourly (
                hour_utc     INTEGER NOT NULL,
                adapter_luid INTEGER NOT NULL,
                up_bytes     INTEGER NOT NULL,
                down_bytes   INTEGER NOT NULL,
                PRIMARY KEY (hour_utc, adapter_luid)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS adapter_catalog (
                adapter_luid  INTEGER PRIMARY KEY,
                name          TEXT NOT NULL,
                last_seen_utc INTEGER NOT NULL
            );

            CREATE VIEW IF NOT EXISTS traffic_daily AS
            SELECT (hour_utc / 86400) * 86400 AS day_utc, proc_key,
                   SUM(up_bytes) AS up_bytes, SUM(down_bytes) AS down_bytes
            FROM traffic_hourly GROUP BY 1, 2;
            """;
        cmd.ExecuteNonQuery();
    }

    private void LoadAdapterNames(SqliteConnection connection)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT adapter_luid, name FROM adapter_catalog;";
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            _adapterNames[unchecked((ulong)reader.GetInt64(0))] = reader.GetString(1);
        }
    }

    private sealed class CatalogValue
    {
        public required int Pid { get; init; }

        public required string DisplayName { get; init; }

        public string? ImagePath { get; init; }

        public required long FirstSeenUtc { get; init; }

        public long? FirstOnline { get; set; }

        public bool IsSystem { get; init; }
    }
}
