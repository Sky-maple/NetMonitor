using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NetMonitor.Core.Abstractions;

namespace NetMonitor.Storage;

/// <summary>联网控制规则与审计日志的 SQLite 存储。与历史数据同一个库文件。</summary>
public sealed class SqliteControlStore : IControlRuleStore
{
    private readonly string _connectionString;
    private readonly object _gate = new();

    public SqliteControlStore(string databasePath, ILogger<SqliteControlStore> logger)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        };

        _connectionString = builder.ToString();
        Logger = logger;

        using SqliteConnection connection = Open();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS control_rules (
                app_path     TEXT PRIMARY KEY,
                display_name TEXT NOT NULL,
                mode         TEXT NOT NULL,
                limit_bps    INTEGER NOT NULL DEFAULT 0,
                created_utc  INTEGER NOT NULL,
                reason       TEXT,
                enforced     INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS control_audit (
                id       INTEGER PRIMARY KEY AUTOINCREMENT,
                app_path TEXT NOT NULL,
                action   TEXT NOT NULL,
                detail   TEXT NOT NULL,
                utc      INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_audit_utc ON control_audit(utc);
            """;
        cmd.ExecuteNonQuery();

        // v0.5.0 → v0.6：上下行独立限速 + 方向节流状态。
        // SQLite 的 ADD COLUMN 不支持 IF NOT EXISTS，先查 pragma 再决定，
        // 这样旧库打开时自动升级，新库不会重复加列。
        EnsureColumn(connection, "control_rules", "up_limit_bps", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "control_rules", "down_limit_bps", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "control_rules", "out_throttled", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "control_rules", "in_throttled", "INTEGER NOT NULL DEFAULT 0");
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        using SqliteCommand check = connection.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $name;";
        check.Parameters.AddWithValue("$name", column);
        if (Convert.ToInt64(check.ExecuteScalar()) > 0)
        {
            return;
        }

        using SqliteCommand alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    private ILogger<SqliteControlStore> Logger { get; }

    public IReadOnlyList<ControlRule> Load()
    {
        var result = new List<ControlRule>();

        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT app_path, display_name, mode, limit_bps, created_utc, reason, enforced,
                       up_limit_bps, down_limit_bps, out_throttled, in_throttled
                FROM control_rules ORDER BY created_utc DESC;
                """;
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new ControlRule(
                    reader.GetString(0),
                    reader.GetString(1),
                    Enum.TryParse<ControlMode>(reader.GetString(2), out ControlMode mode) ? mode : ControlMode.Unrestricted,
                    reader.GetInt64(3),
                    DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt64(6) != 0,
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9) != 0,
                    reader.GetInt64(10) != 0));
            }
        }

        return result;
    }

    public void Save(ControlRule rule)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            SaveCore(connection, rule, transaction);
            transaction.Commit();
        }
    }

    /// <summary>批量保存：所有规则在一个事务里，中途失败全部回滚。</summary>
    public int SaveBatch(IReadOnlyList<ControlRule> rules)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            foreach (ControlRule rule in rules)
            {
                SaveCore(connection, rule, transaction);
            }

            transaction.Commit();
            return rules.Count;
        }
    }

    private static void SaveCore(SqliteConnection connection, ControlRule rule, SqliteTransaction transaction)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO control_rules
                (app_path, display_name, mode, limit_bps, created_utc, reason, enforced,
                 up_limit_bps, down_limit_bps, out_throttled, in_throttled)
            VALUES ($path, $name, $mode, $limit, $created, $reason, $enforced,
                    $up, $down, $out, $in)
            ON CONFLICT(app_path) DO UPDATE SET
                display_name = excluded.display_name,
                mode = excluded.mode,
                limit_bps = excluded.limit_bps,
                reason = excluded.reason,
                enforced = excluded.enforced,
                up_limit_bps = excluded.up_limit_bps,
                down_limit_bps = excluded.down_limit_bps,
                out_throttled = excluded.out_throttled,
                in_throttled = excluded.in_throttled;
            """;
        cmd.Parameters.AddWithValue("$path", rule.AppPath);
        cmd.Parameters.AddWithValue("$name", rule.DisplayName);
        cmd.Parameters.AddWithValue("$mode", rule.Mode.ToString());
        cmd.Parameters.AddWithValue("$limit", rule.LimitBytesPerSecond);
        cmd.Parameters.AddWithValue("$created", rule.CreatedUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$reason", (object?)rule.Reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$enforced", rule.Enforced ? 1 : 0);
        cmd.Parameters.AddWithValue("$up", rule.UploadBytesPerSecond);
        cmd.Parameters.AddWithValue("$down", rule.DownloadBytesPerSecond);
        cmd.Parameters.AddWithValue("$out", rule.OutboundThrottled ? 1 : 0);
        cmd.Parameters.AddWithValue("$in", rule.InboundThrottled ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public void Delete(string appPath)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM control_rules WHERE app_path = $path;";
            cmd.Parameters.AddWithValue("$path", appPath);
            cmd.ExecuteNonQuery();
        }
    }

    public void AppendAudit(string appPath, string action, string detail, DateTimeOffset utc)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO control_audit (app_path, action, detail, utc)
                VALUES ($path, $action, $detail, $utc);
                """;
            cmd.Parameters.AddWithValue("$path", appPath);
            cmd.Parameters.AddWithValue("$action", action);
            cmd.Parameters.AddWithValue("$detail", detail);
            cmd.Parameters.AddWithValue("$utc", utc.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }

        Logger.LogInformation("联网控制审计：{Action} {AppPath} - {Detail}", action, appPath, detail);
    }

    public IReadOnlyList<string> GetAudit(int take)
    {
        var result = new List<string>();

        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT utc, app_path, action, detail FROM control_audit
                ORDER BY utc DESC, id DESC LIMIT $take;
                """;
            cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 500));
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                DateTimeOffset utc = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)).ToLocalTime();
                result.Add($"{utc:MM-dd HH:mm:ss}  {reader.GetString(2)}  {reader.GetString(1)}  {reader.GetString(3)}");
            }
        }

        return result;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
