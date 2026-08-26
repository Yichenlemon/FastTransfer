using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FastTransfer.Services;

/// <summary>
/// SQLite 持久化服务（单例）。数据库文件位于 %LocalAppData%\FastTransfer\fasttransfer.db。
/// 提供传输历史、自动运行记录、重命名历史、设备目录、应用设置等键值存储与增查方法。
/// 线程安全：每个操作使用短连接的 SqliteConnection，并由静态锁串行化写操作。
/// </summary>
public sealed class DatabaseService
{
    private static readonly object Gate = new();

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTransfer");
    private static readonly string DbFile = Path.Combine(Dir, "fasttransfer.db");

    private static DatabaseService? _instance;
    private static readonly object InitLock = new();

    /// <summary>单例入口，惰性初始化（打开并建库建表）。</summary>
    public static DatabaseService Current
    {
        get
        {
            if (_instance != null) return _instance;
            lock (InitLock)
            {
                _instance ??= new DatabaseService();
            }
            return _instance;
        }
    }

    /// <summary>数据库文件完整路径（供日志/展示）。</summary>
    public static string DatabasePath => DbFile;

    private DatabaseService()
    {
        Directory.CreateDirectory(Dir);
        EnsureCreated();
    }

    // ======================================================================
    // 连接与建库
    // ======================================================================

    private static SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={DbFile}");
        conn.Open();
        return conn;
    }

    private static void EnsureCreated()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS app_settings (
                key   TEXT PRIMARY KEY,
                value TEXT
            );
            CREATE TABLE IF NOT EXISTS transfers (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                direction     TEXT,
                device        TEXT,
                started_at    TEXT,
                finished_at   TEXT,
                total_items   INTEGER,
                done_items    INTEGER,
                failed_items  INTEGER,
                skipped_items INTEGER,
                total_bytes   INTEGER,
                copied_bytes  INTEGER,
                peak_speed    INTEGER,
                cancelled     INTEGER,
                error         TEXT
            );
            CREATE TABLE IF NOT EXISTS history_items (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                transfer_id INTEGER,
                source      TEXT,
                target      TEXT,
                size        INTEGER,
                status      TEXT,
                error       TEXT
            );
            CREATE TABLE IF NOT EXISTS automation_runs (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                sop_name    TEXT,
                input       TEXT,
                started_at  TEXT,
                finished_at TEXT,
                error       TEXT,
                report      TEXT
            );
            CREATE TABLE IF NOT EXISTS rename_history (
                id       INTEGER PRIMARY KEY AUTOINCREMENT,
                path     TEXT,
                old_name TEXT,
                new_name TEXT,
                at       TEXT
            );
            CREATE TABLE IF NOT EXISTS device_catalog (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                device_id TEXT,
                path      TEXT,
                name      TEXT,
                size      INTEGER,
                modified  TEXT,
                is_folder INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_history_items_transfer ON history_items(transfer_id);
            CREATE INDEX IF NOT EXISTS idx_rename_history_at ON rename_history(at);";
        cmd.ExecuteNonQuery();
    }

    // ======================================================================
    // 迁移
    // ======================================================================

    /// <summary>
    /// 启动迁移：把旧 automations.json（整份原始 JSON 写入 automation_runs）和旧
    /// AppSettings settings.json（逐项写入 app_settings）导入数据库，并以 migration_done
    /// 标志位保证只执行一次。旧文件保留不删除。
    /// </summary>
    public void EnsureMigrated()
    {
        lock (Gate)
        {
            string? migrationDone;
            using (var c = Open()) migrationDone = GetSettingCore(c, "migration_done");
            if (migrationDone != null) return;

            // 迁移旧 automations.json
            string autoFile = Path.Combine(Dir, "automations.json");
            if (File.Exists(autoFile))
            {
                try
                {
                    string json = File.ReadAllText(autoFile, Encoding.UTF8);
                    RecordAutomationRun("_migration:automations.json", null, null, null, null, json);
                }
                catch { }
            }

            // 迁移旧 AppSettings settings.json
            string settingsFile = Path.Combine(Dir, "settings.json");
            if (File.Exists(settingsFile))
            {
                try
                {
                    var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        File.ReadAllText(settingsFile, Encoding.UTF8));
                    if (doc != null)
                    {
                        foreach (var kv in doc)
                        {
                            string val = kv.Value.ValueKind switch
                            {
                                JsonValueKind.String => kv.Value.GetString() ?? "",
                                _ => kv.Value.ToString()
                            };
                            UpsertSettingIn(Open(), kv.Key, val);
                        }
                    }
                }
                catch { }
            }

            SetFlag("migration_done", "1");
            AppLog.Info("Database", "迁移完成：旧 JSON 已写入 fasttransfer.db");
        }
    }

    private void SetFlag(string key, string value) => SetSetting(key, value);

    private static void SetSetting(string key, string value)
    {
        // connection is disposed by UpsertSettingIn
        UpsertSettingIn(Open(), key, value);
    }

    // ======================================================================
    // 应用设置（app_settings 表）
    // ======================================================================

    /// <summary>写/更新单个设置键值（新值覆盖旧值）。</summary>
    public void UpsertSetting(string key, string? value)
    {
        lock (Gate)
        {
            // connection is disposed by UpsertSettingIn
            UpsertSettingIn(Open(), key, value);
        }
    }

    /// <summary>读取单个设置值，不存在返回 null。</summary>
    public string? GetSetting(string key)
    {
        lock (Gate)
        {
            return GetSettingCore(Open(), key);
        }
    }

    /// <summary>读取全部设置键值。</summary>
    public Dictionary<string, string> GetAllSettings()
    {
        var map = new Dictionary<string, string>();
        lock (Gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM app_settings;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) map[r.GetString(0)] = r.IsDBNull(1) ? "" : r.GetString(1);
        }
        return map;
    }

    private static void UpsertSettingIn(SqliteConnection conn, string key, string? value)
    {
        using (conn)
        using (var tx = conn.BeginTransaction())
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO app_settings (key, value) VALUES ($k, $v)
                                ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", (object?)value ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    private static string? GetSettingCore(SqliteConnection conn, string key)
    {
        using (conn)
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM app_settings WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
            var r = cmd.ExecuteScalar();
            return r as string;
        }
    }

    // ======================================================================
    // 传输历史（transfers）
    // ======================================================================

    /// <summary>新起一次传输并返回其自增 id；随后可用 FinishTransfer/AddHistoryItem 补全。</summary>
    public long BeginTransfer(
        string? direction, string? device, string? startedAt,
        int totalItems = 0, int doneItems = 0, int failedItems = 0,
        int skippedItems = 0, long totalBytes = 0, long copiedBytes = 0,
        int peakSpeed = 0, bool cancelled = false, string? error = null)
    {
        lock (Gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            long id;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO transfers
                    (direction, device, started_at, finished_at, total_items, done_items,
                     failed_items, skipped_items, total_bytes, copied_bytes, peak_speed,
                     cancelled, error)
                    VALUES ($d, $dev, $s, $f, $ti, $di, $fi, $si, $tb, $cb, $ps, $c, $e);
                    SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValue("$d", (object?)direction ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$dev", (object?)device ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$s", (object?)startedAt ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$f", DBNull.Value);
                cmd.Parameters.AddWithValue("$ti", totalItems);
                cmd.Parameters.AddWithValue("$di", doneItems);
                cmd.Parameters.AddWithValue("$fi", failedItems);
                cmd.Parameters.AddWithValue("$si", skippedItems);
                cmd.Parameters.AddWithValue("$tb", totalBytes);
                cmd.Parameters.AddWithValue("$cb", copiedBytes);
                cmd.Parameters.AddWithValue("$ps", peakSpeed);
                cmd.Parameters.AddWithValue("$c", cancelled ? 1 : 0);
                cmd.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
                id = (long)cmd.ExecuteScalar()!;
            }
            tx.Commit();
            return id;
        }
    }

    /// <summary>更新既有传输的完成状态。</summary>
    public void FinishTransfer(
        long transferId, string? finishedAt, int doneItems = 0, int failedItems = 0,
        int skippedItems = 0, long copiedBytes = 0, int peakSpeed = 0,
        bool cancelled = false, string? error = null)
    {
        lock (Gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"UPDATE transfers SET finished_at=$f, done_items=$di, failed_items=$fi,
                skipped_items=$si, copied_bytes=$cb, peak_speed=$ps, cancelled=$c, error=$e
                WHERE id=$id;";
            cmd.Parameters.AddWithValue("$f", (object?)finishedAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$di", doneItems);
            cmd.Parameters.AddWithValue("$fi", failedItems);
            cmd.Parameters.AddWithValue("$si", skippedItems);
            cmd.Parameters.AddWithValue("$cb", copiedBytes);
            cmd.Parameters.AddWithValue("$ps", peakSpeed);
            cmd.Parameters.AddWithValue("$c", cancelled ? 1 : 0);
            cmd.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", transferId);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    /// <summary>写入一条传输明细（关联某次 transfer_id）。</summary>
    public void AddHistoryItem(long transferId, string? source, string? target, long size, string? status, string? error)
    {
        lock (Gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO history_items (transfer_id, source, target, size, status, error)
                VALUES ($t, $s, $t2, $sz, $st, $e);";
            cmd.Parameters.AddWithValue("$t", transferId);
            cmd.Parameters.AddWithValue("$s", (object?)source ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$t2", (object?)target ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sz", size);
            cmd.Parameters.AddWithValue("$st", (object?)status ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    // ======================================================================
    // 自动化运行记录（automation_runs）
    // ======================================================================

    /// <summary>记录一次自动化运行摘要（report 可存原始 JSON）。</summary>
    public void RecordAutomationRun(
        string? sopName, string? input, string? startedAt, string? finishedAt,
        string? error = null, string? report = null)
    {
        lock (Gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO automation_runs (sop_name, input, started_at, finished_at, error, report)
                VALUES ($n, $i, $s, $f, $e, $r);";
            cmd.Parameters.AddWithValue("$n", (object?)sopName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$i", (object?)input ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$s", (object?)startedAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$f", (object?)finishedAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$r", (object?)report ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    // ======================================================================
    // 重命名历史（rename_history）
    // ======================================================================

    public void RecordRenameAsync(string? path, string? oldName, string? newName, string? at)
    {
        lock (Gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO rename_history (path, old_name, new_name, at) VALUES ($p, $o, $n, $at);";
            cmd.Parameters.AddWithValue("$p", (object?)path ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$o", (object?)oldName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$n", (object?)newName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$at", (object?)at ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    // ======================================================================
    // 设备目录缓存（device_catalog）
    // ======================================================================

    public void UpsertDeviceEntry(
        string deviceId, string path, string? name, long size, string? modified, bool isFolder)
    {
        lock (Gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO device_catalog (device_id, path, name, size, modified, is_folder)
                    VALUES ($d, $p, $n, $sz, $m, $f)
                    ON CONFLICT(id) DO UPDATE SET size=excluded.size, modified=excluded.modified,
                        name=excluded.name, is_folder=excluded.is_folder;";
                cmd.Parameters.AddWithValue("$d", deviceId);
                cmd.Parameters.AddWithValue("$p", path);
                cmd.Parameters.AddWithValue("$n", (object?)name ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$sz", size);
                cmd.Parameters.AddWithValue("$m", (object?)modified ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$f", isFolder ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // ======================================================================
    // 便捷查询
    // ======================================================================

    /// <summary>最近 N 条传输记录。</summary>
    public List<TransferRecord> GetRecentTransfers(int limit = 50)
    {
        var list = new List<TransferRecord>();
        lock (Gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT id, direction, device, started_at, finished_at, total_items,
                done_items, failed_items, skipped_items, total_bytes, copied_bytes, peak_speed,
                cancelled, error FROM transfers ORDER BY id DESC LIMIT $n;";
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new TransferRecord
                {
                    Id = r.GetInt64(0),
                    Direction = r.IsDBNull(1) ? null : r.GetString(1),
                    Device = r.IsDBNull(2) ? null : r.GetString(2),
                    StartedAt = r.IsDBNull(3) ? null : r.GetString(3),
                    FinishedAt = r.IsDBNull(4) ? null : r.GetString(4),
                    TotalItems = r.GetInt32(5),
                    DoneItems = r.GetInt32(6),
                    FailedItems = r.GetInt32(7),
                    SkippedItems = r.GetInt32(8),
                    TotalBytes = r.GetInt64(9),
                    CopiedBytes = r.GetInt64(10),
                    PeakSpeed = r.GetInt32(11),
                    Cancelled = r.GetInt32(12) != 0,
                    Error = r.IsDBNull(13) ? null : r.GetString(13)
                });
            }
        }
        return list;
    }
}

/// <summary>单条传输记录的简况封装（供查询返回）。</summary>
public sealed class TransferRecord
{
    public long Id { get; set; }
    public string? Direction { get; set; }
    public string? Device { get; set; }
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public int TotalItems { get; set; }
    public int DoneItems { get; set; }
    public int FailedItems { get; set; }
    public int SkippedItems { get; set; }
    public long TotalBytes { get; set; }
    public long CopiedBytes { get; set; }
    public int PeakSpeed { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
}