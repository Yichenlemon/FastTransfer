using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using Microsoft.Data.Sqlite;

namespace FastTransfer.Services;

/// <summary>
/// 统一数据层（§3.4）：单库多表。所有传输/工作流/索引/日志/配置落于此。
/// 线程安全：每次操作开独立连接 + 全局写锁串行，规避 Sqlite 连接非线程安全。
/// </summary>
public sealed class DatabaseService
{
    public static readonly DatabaseService Current = new();
    private readonly object _lock = new();
    private readonly string _connString;
    private volatile bool _fts;   // FTS5 全索引是否可用（创建失败则退回 LIKE）

    private DatabaseService()
    {
        _connString = new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.DbFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false
        }.ToString();
    }

    /// <summary>建库建表。启动时调用一次（幂等）。</summary>
    public void Init()
    {
        UsingPerConnection(c =>
        {
            Exec(c, "PRAGMA journal_mode = WAL;");
            Exec(c, @"
CREATE TABLE IF NOT EXISTS settings(
  Key  TEXT PRIMARY KEY,
  Value TEXT,
  Type  TEXT);
CREATE TABLE IF NOT EXISTS devices(
  Id TEXT PRIMARY KEY,
  Serial TEXT UNIQUE NOT NULL,
  Transport TEXT NOT NULL,
  Alias TEXT,
  IsAuthorized INTEGER NOT NULL DEFAULT 1,
  Meta TEXT);
CREATE TABLE IF NOT EXISTS transfer_history(
  Id TEXT PRIMARY KEY,
  DeviceId TEXT,
  Source TEXT,
  Target TEXT,
  Status TEXT,
  Bytes INTEGER NOT NULL DEFAULT 0,
  Count INTEGER NOT NULL DEFAULT 0,
  StartedAt TEXT,
  DurationMs INTEGER NOT NULL DEFAULT 0,
  WorkflowId TEXT,
  FOREIGN KEY(DeviceId) REFERENCES devices(Id),
  FOREIGN KEY(WorkflowId) REFERENCES workflows(Id));
CREATE TABLE IF NOT EXISTS workflows(
  Id TEXT PRIMARY KEY,
  Name TEXT NOT NULL,
  Trigger TEXT,
  Nodes TEXT,
  Version INTEGER NOT NULL DEFAULT 1,
  State TEXT,
  Tags TEXT);
CREATE TABLE IF NOT EXISTS workflow_runs(
  Id TEXT PRIMARY KEY,
  WorkflowId TEXT,
  StartedAt TEXT,
  Status TEXT,
  Report TEXT,
  Log TEXT,
  FOREIGN KEY(WorkflowId) REFERENCES workflows(Id));
CREATE TABLE IF NOT EXISTS search_index(
  Id INTEGER PRIMARY KEY AUTOINCREMENT,
  DeviceId TEXT,
  Path TEXT,
  Name TEXT,
  Size INTEGER NOT NULL DEFAULT 0,
  Modified TEXT,
  Type TEXT,
  Hash TEXT,
  FOREIGN KEY(DeviceId) REFERENCES devices(Id));
CREATE TABLE IF NOT EXISTS bookmarks(
  Id TEXT PRIMARY KEY,
  Path TEXT,
  Name TEXT,
  OrderBy INTEGER NOT NULL DEFAULT 0,
  DeviceId TEXT,
  FOREIGN KEY(DeviceId) REFERENCES devices(Id));
CREATE TABLE IF NOT EXISTS recent(
  Id TEXT PRIMARY KEY,
  Path TEXT,
  OpenedAt TEXT,
  DeviceId TEXT,
  FOREIGN KEY(DeviceId) REFERENCES devices(Id));
CREATE TABLE IF NOT EXISTS context_menu(
  Id TEXT PRIMARY KEY,
  [Group] TEXT NOT NULL DEFAULT 'pane',
  Label TEXT,
  Icon TEXT,
  Command TEXT,
  Enabled INTEGER NOT NULL DEFAULT 1,
  Sort INTEGER NOT NULL DEFAULT 0,
  Kind TEXT NOT NULL DEFAULT 'item');
CREATE TABLE IF NOT EXISTS logs(
  Id INTEGER PRIMARY KEY AUTOINCREMENT,
  Level TEXT,
  Message TEXT,
  Source TEXT,
  CreatedAt TEXT,
  StackId TEXT);");
        });

        // 搜索索引唯一约束：既避免重复入库，又为"续传/继续扫描"提供幂等去重依据。
        // 若历史数据含重复导致索引创建失败，则先清空再建（一次性迁移）。
        UsingPerConnection(c =>
        {
            try { Exec(c, "CREATE UNIQUE INDEX IF NOT EXISTS idx_search_path ON search_index(Path);"); }
            catch
            {
                Exec(c, "DELETE FROM search_index;");
                Exec(c, "CREATE UNIQUE INDEX IF NOT EXISTS idx_search_path ON search_index(Path);");
            }
        });

        // 覆盖索引：让大小/时间过滤 + 排序更快（搜索与分析共用）。
        UsingPerConnection(c =>
        {
            try
            {
                Exec(c, "CREATE INDEX IF NOT EXISTS idx_search_modified ON search_index(Modified);");
                Exec(c, "CREATE INDEX IF NOT EXISTS idx_search_size ON search_index(Size);");
                Exec(c, "CREATE INDEX IF NOT EXISTS idx_search_type ON search_index(Type);");
            }
            catch { /* 索引创建失败不影响主流程 */ }
        });

        // 迁移：老库无 Name 列 → 补列并回填（以路径最后一段为名）。
        UsingPerConnection(c =>
        {
            try
            {
                Exec(c, "ALTER TABLE search_index ADD COLUMN Name TEXT;");
                Exec(c, "UPDATE search_index SET Name = CASE WHEN instr(Name, '\\')>0 THEN substr(Name, instr(Name,'\\')+1) END WHERE Name IS NULL;");
                // 回填（substr 按最后一个反斜杠）
                Exec(c, "UPDATE search_index SET Name = substr(Path, instr(Path, '\\') + 1) WHERE Name IS NULL OR Name='';");
            }
            catch { /* 列已存在则忽略 */ }
        });

        // FTS5 全文本索引：即时搜索的"轮子"。外部内容表 + 触发器保持与 search_index 同步；
        // 创建失败（非常见）则 _fts=false，查询自动退回 LIKE 全扫描。
        _fts = false;
        UsingPerConnection(c =>
        {
            try
            {
                Exec(c, "CREATE VIRTUAL TABLE IF NOT EXISTS search_fts USING fts5(Name, Path, content='search_index', content_rowid='Id');");
                Exec(c, "CREATE TRIGGER IF NOT EXISTS search_ai AFTER INSERT ON search_index BEGIN INSERT INTO search_fts(rowid, Name, Path) VALUES(new.Id, new.Name, new.Path); END;");
                Exec(c, "CREATE TRIGGER IF NOT EXISTS search_ad AFTER DELETE ON search_index BEGIN INSERT INTO search_fts(search_fts, rowid, Name, Path) VALUES('delete', old.Id, old.Name, old.Path); END;");
                Exec(c, "CREATE TRIGGER IF NOT EXISTS search_au AFTER UPDATE ON search_index BEGIN INSERT INTO search_fts(search_fts, rowid, Name, Path) VALUES('delete', old.Id, old.Name, old.Path); INSERT INTO search_fts(rowid, Name, Path) VALUES(new.Id, new.Name, new.Path); END;");
                _fts = true;
            }
            catch { _fts = false; }
        });

        // 日志落库
        AppLog.SinkToDb = (rec, ct) => Task.Run(() =>
        {
            try { AppendLog(rec); } catch { /* 日志写入失败不影响主流程 */ }
        }, ct);
    }

    #region 通用执行

    private void UsingPerConnection(Action<SqliteConnection> action)
    {
        using var conn = new SqliteConnection(_connString);
        try { conn.Open(); action(conn); }
        catch (Exception ex) { AppLog.Error("Database", ex, "数据库操作失败"); throw; }
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteScalar();
    }

    #endregion

    #region settings（配置即数据）

    public string? GetSetting(string key)
    {
        return UsingRead(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Value FROM settings WHERE Key=$k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        });
    }

    public void SetSetting(string key, string? value)
    {
        lock (_lock)
        {
            UsingPerConnection(c =>
            {
                Exec(c, "INSERT INTO settings(Key,Value,Type) VALUES($k,$v,'string') ON CONFLICT(Key) DO UPDATE SET Value=$v", ("$k", key), ("$v", value));
            });
        }
    }

    public IEnumerable<(string Key, string Value)> AllSettings()
    {
        return UsingRead(c =>
        {
            var list = new List<(string, string)>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Key, Value FROM settings ORDER BY Key";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetValue(1) as string ?? string.Empty));
            return list;
        });
    }

    #endregion

    #region devices

    public void UpsertDevice(Device d)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, @"
INSERT INTO devices(Id,Serial,Transport,Alias,IsAuthorized,Meta) VALUES($id,$serial,$transport,$alias,$auth,$meta)
ON CONFLICT(Serial) DO UPDATE SET Transport=$transport, Alias=$alias, IsAuthorized=$auth, Meta=$meta",
                ("$id", d.Id), ("$serial", d.Serial), ("$transport", d.Transport.ToString()),
                ("$alias", d.Alias), ("$auth", d.IsAuthorized ? 1 : 0), ("$meta", null)));
        }
    }

    public Dictionary<string, (string Transport, string Alias, bool Authorized)> LoadDeviceOverrides()
    {
        return UsingRead(c =>
        {
            var map = new Dictionary<string, (string, string, bool)>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Serial, Transport, Alias, IsAuthorized FROM devices";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                map[r.GetString(0)] = (r.GetString(1), r.IsDBNull(2) ? string.Empty : r.GetString(2), r.GetInt32(3) != 0);
            return map;
        });
    }

    #endregion

    #region transfer_history

    public void AddTransferHistory(string deviceId, string source, string target, string status,
        long bytes, long count, DateTime startedAt, long durationMs, string? workflowId)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, @"
INSERT INTO transfer_history(Id,DeviceId,Source,Target,Status,Bytes,Count,StartedAt,DurationMs,WorkflowId)
VALUES($id,$dev,$src,$tgt,$st,$bytes,$cnt,$start,$dur,$wf)",
                ("$id", Guid.NewGuid().ToString()), ("$dev", deviceId), ("$src", source), ("$tgt", target),
                ("$st", status), ("$bytes", bytes), ("$cnt", count), ("$start", startedAt.ToString("O")),
                ("$dur", durationMs), ("$wf", workflowId)));
        }
    }

    public List<(string Id, string Source, string Target, string Status, long Bytes, long Count, DateTime StartedAt, long DurationMs, string? DeviceId)> QueryTransferHistory(int limit = 200)
    {
        return UsingRead(c =>
        {
            var list = new List<(string, string, string, string, long, long, DateTime, long, string?)>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Id,Source,Target,Status,Bytes,Count,StartedAt,DurationMs,DeviceId FROM transfer_history ORDER BY StartedAt DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add((
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetInt64(4), r.GetInt64(5),
                    DateTime.TryParse(r.GetValue(6) as string, out var dt) ? dt : DateTime.MinValue,
                    r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8)));
            }
            return list;
        });
    }

    #endregion

    #region workflows / runs

    public void SaveWorkflow(Workflow w)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, @"
INSERT INTO workflows(Id,Name,Trigger,Nodes,Version,State,Tags) VALUES($id,$name,$trig,$nodes,$ver,$state,$tags)
ON CONFLICT(Id) DO UPDATE SET Name=$name, Trigger=$trig, Nodes=$nodes, Version=$ver, State=$state, Tags=$tags",
                ("$id", w.Id), ("$name", w.Name), ("$trig", TriggerJson(w.Trigger)),
                ("$nodes", Workflow.Serialize(w)), ("$ver", w.Version), ("$state", w.State), ("$tags", null)));
        }
    }

    public List<Workflow> LoadWorkflows()
    {
        return UsingRead(c =>
        {
            var list = new List<Workflow>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Id,Name,Trigger,Nodes,Version,State FROM workflows ORDER BY Name";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var w = Workflow.Deserialize(r.GetString(3));
                if (w != null)
                {
                    w.Id = r.GetString(0);
                    w.Name = r.GetString(1);
                    w.Version = r.GetInt32(4);
                    w.State = r.GetString(5);
                    list.Add(w);
                }
            }
            return list;
        });
    }

    public void DeleteWorkflow(string id)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, "DELETE FROM workflows WHERE Id=$id", ("$id", id)));
        }
    }

    public void AddWorkflowRun(string workflowId, DateTime startedAt, string status, string report, string log)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, @"
INSERT INTO workflow_runs(Id,WorkflowId,StartedAt,Status,Report,Log) VALUES($id,$wf,$start,$st,$rep,$log)",
                ("$id", Guid.NewGuid().ToString()), ("$wf", workflowId), ("$start", startedAt.ToString("O")),
                ("$st", status), ("$rep", report), ("$log", log)));
        }
    }

    private static string TriggerJson(Trigger t) => System.Text.Json.JsonSerializer.Serialize(t);

    #endregion

    #region search_index（文件系统索引，供搜索/分析/导出）

    public void ClearSearchIndex()
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, "DELETE FROM search_index;"));
        }
    }

    /// <summary>事务式批量写入，避免逐条提交拖慢索引。</summary>
    public void AddIndexBatch(IEnumerable<(string Path, long Size, DateTime Modified, string Type, string? Hash)> items, string? deviceId)
    {
        lock (_lock)
        {
            UsingPerConnection(c =>
            {
                using var tx = c.BeginTransaction();
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO search_index(DeviceId,Path,Name,Size,Modified,Type,Hash) VALUES($dev,$p,$n,$s,$m,$t,$h)";
                foreach (var (path, size, modified, type, hash) in items)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$dev", deviceId ?? (object)DBNull.Value);
                    cmd.Parameters.AddWithValue("$p", path);
                    cmd.Parameters.AddWithValue("$n", NameOf(path));
                    cmd.Parameters.AddWithValue("$s", size);
                    cmd.Parameters.AddWithValue("$m", modified.ToString("O"));
                    cmd.Parameters.AddWithValue("$t", type);
                    cmd.Parameters.AddWithValue("$h", hash ?? (object)DBNull.Value);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            });
        }
    }

    /// <summary>路径末段作为搜索名（与扫描正确性一致）。</summary>
    private static string NameOf(string path)
    {
        try { return System.IO.Path.GetFileName(path.TrimEnd('\\')); }
        catch { return path; }
    }

    /// <summary>重建 FTS5 索引（外部内容表重灌）。扫描结束后调用一次，保持与 search_index 一致。</summary>
    public void RebuildFullText()
    {
        lock (_lock)
        {
            if (!_fts) return;
            UsingPerConnection(c =>
            {
                try { Exec(c, "INSERT INTO search_fts(search_fts) VALUES('rebuild');"); }
                catch { /* 容错：查询层已自动退回 LIKE */ }
            });
        }
    }

    public long CountIndex()
    {
        return UsingRead(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM search_index";
            return Convert.ToInt64(cmd.ExecuteScalar());
        });
    }

    public List<(string Path, long Size, DateTime Modified, string Type, string? Hash)> QueryIndex(
        string? nameFilter = null, long minSize = 0, DateTime minTime = default, string? typeFilter = null, int limit = 5000, string? deviceId = null)
    {
        return UsingRead(c =>
        {
            var list = new List<(string, long, DateTime, string, string?)>();
            var sb = new System.Text.StringBuilder("SELECT s.Path, s.Size, s.Modified, s.Type, s.Hash FROM search_index s");
            bool where = false;
            string q = nameFilter?.Trim() ?? "";
            // 仅当查询是"不含通配/空格的干净词"时才走 FTS（快）；否则退回 LIKE 子串（正确，支持 * 通配）。
            bool useFts = _fts && !string.IsNullOrWhiteSpace(q)
                && !q.Contains('*') && !q.Contains('%') && !q.Contains(' ') && !q.Contains('　');
            bool useLike = !useFts && !string.IsNullOrWhiteSpace(q);

            if (useFts)
            {
                sb.Append(" JOIN search_fts ON search_fts.rowid = s.Id WHERE search_fts MATCH $m");
                where = true;
            }
            else if (useLike)
            {
                sb.Append(" WHERE s.Name LIKE $f ESCAPE '\\'");
                where = true;
            }

            if (minSize > 0)
            {
                sb.Append(where ? " AND" : " WHERE");
                sb.Append(" s.Size >= $sz");
                where = true;
            }
            if (minTime != default)
            {
                sb.Append(where ? " AND" : " WHERE");
                sb.Append(" s.Modified >= $mt");
                where = true;
            }
            if (!string.IsNullOrWhiteSpace(typeFilter) && typeFilter != "all")
            {
                sb.Append(where ? " AND" : " WHERE");
                sb.Append(" s.Type = $ty");
                where = true;
            }
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                sb.Append(where ? " AND" : " WHERE");
                sb.Append(" s.DeviceId = $dev");
                where = true;
            }
            sb.Append(useFts ? " ORDER BY bm25(search_fts) LIMIT $limit" : " ORDER BY s.Modified DESC LIMIT $limit");

            using var cmd = c.CreateCommand();
            cmd.CommandText = sb.ToString();
            cmd.Parameters.AddWithValue("$limit", limit);
            if (useFts) cmd.Parameters.AddWithValue("$m", FtsTerm(nameFilter!));
            if (useLike) cmd.Parameters.AddWithValue("$f", LikePattern(q));
            if (minSize > 0) cmd.Parameters.AddWithValue("$sz", minSize);
            if (minTime != default) cmd.Parameters.AddWithValue("$mt", minTime.ToString("O"));
            if (!string.IsNullOrWhiteSpace(typeFilter) && typeFilter != "all") cmd.Parameters.AddWithValue("$ty", typeFilter);
            if (!string.IsNullOrWhiteSpace(deviceId)) cmd.Parameters.AddWithValue("$dev", deviceId);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add((
                    r.GetString(0), r.GetInt64(1),
                    DateTime.TryParse(r.GetValue(2) as string, out var dt) ? dt : DateTime.MinValue,
                    r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
            }
            return list;
        });
    }

    /// <summary>把用户输入包成安全的 FTS5 MATCH 短语（引号转义），超长截断防滥用。</summary>
    private static string FtsTerm(string raw)
    {
        var s = raw.Length > 255 ? raw[..255] : raw;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>LIKE 通配符转义。</summary>
    private static string EscapeLike(string raw)
        => raw.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>把用户输入转成 LIKE 子串模式：普通字符原样，* → % 通配，%、_、\ 转义。</summary>
    private static string LikePattern(string raw)
    {
        var sb = new System.Text.StringBuilder("%");
        foreach (char ch in raw)
        {
            switch (ch)
            {
                case '*': sb.Append('%'); break;
                case '%': sb.Append("\\%"); break;
                case '_': sb.Append("\\_"); break;
                case '\\': sb.Append("\\\\"); break;
                default: sb.Append(ch); break;
            }
        }
        sb.Append('%');
        return sb.ToString();
    }

    #endregion

    #region bookmarks / recent

    public void AddBookmark(string path, string name, string? deviceId)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, @"
INSERT INTO bookmarks(Id,Path,Name,OrderBy,DeviceId) VALUES($id,$p,$n,$o,$dev)
ON CONFLICT(Id) DO NOTHING",
                ("$id", Guid.NewGuid().ToString()), ("$p", path), ("$n", name), ("$o", 0), ("$dev", deviceId)));
        }
    }

    public void RemoveBookmark(string path)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, "DELETE FROM bookmarks WHERE Path=$p", ("$p", path)));
        }
    }

    public List<(string Path, string Name)> GetBookmarks()
    {
        return UsingRead(c =>
        {
            var list = new List<(string, string)>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Path,Name FROM bookmarks ORDER BY OrderBy, Name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
            return list;
        });
    }

    public void TouchRecent(string path, string? deviceId)
    {
        lock (_lock)
        {
            UsingPerConnection(c => Exec(c, @"
INSERT INTO recent(Id,Path,OpenedAt,DeviceId) VALUES($id,$p,$t,$dev)
ON CONFLICT(Id) DO UPDATE SET OpenedAt=$t",
                ("$id", Guid.NewGuid().ToString()), ("$p", path), ("$t", DateTime.Now.ToString("O")), ("$dev", deviceId)));
        }
    }

    public List<(string Path, DateTime OpenedAt)> GetRecent(int limit = 20)
    {
        return UsingRead(c =>
        {
            var list = new List<(string, DateTime)>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Path,OpenedAt FROM recent ORDER BY OpenedAt DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add((r.GetString(0),
                    DateTime.TryParse(r.GetValue(1) as string, out var dt) ? dt : DateTime.MinValue));
            }
            return list;
        });
    }

    #endregion

    #region logs

    public void AppendLog(LogRecord rec)
    {
        lock (_lock)
        {
            try
            {
                UsingPerConnection(c => Exec(c, @"
INSERT INTO logs(Level,Message,Source,CreatedAt,StackId) VALUES($lvl,$msg,$src,$t,$sid)",
                    ("$lvl", rec.Level), ("$msg", rec.Message), ("$src", rec.Source),
                    ("$t", rec.CreatedAt.ToString("O")), ("$sid", rec.StackId)));
            }
            catch { /* logs 表写入失败静默，避免循环 */ }
        }
    }

    public List<(DateTime CreatedAt, string Level, string Source, string Message)> QueryLogs(int limit = 500)
    {
        return UsingRead(c =>
        {
            var list = new List<(DateTime, string, string, string)>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT CreatedAt,Level,Source,Message FROM logs ORDER BY Id DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add((
                    DateTime.TryParse(r.GetValue(0) as string, out var dt) ? dt : DateTime.MinValue,
                    r.GetString(1), r.GetString(2), r.GetString(3)));
            }
            return list;
        });
    }

    #endregion

    private T UsingRead<T>(Func<SqliteConnection, T> f)
    {
        T result = default!;
        UsingPerConnection(c => result = f(c));
        return result;
    }
}