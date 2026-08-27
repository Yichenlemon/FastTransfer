using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FastTransfer.Models;
using Microsoft.Data.Sqlite;

namespace FastTransfer.Services;

/// <summary>
/// 右键菜单配置化（设计文档功能）：菜单项状态持久化到 SQLite context_menu 表。
/// 首次启动播种默认命令；之后用户可在设置页开关/排序，服务保证每次重读最新配置并按 Sort 排序。
/// </summary>
public sealed class MenuConfigService
{
    public static readonly MenuConfigService Current = new();
    private readonly object _lock = new();
    private readonly string _connString;

    private MenuConfigService()
    {
        _connString = new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.DbFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    /// <summary>启动时主动播种所有组别（幂等），保证菜单配置在首个右键/设置页打开前就已落库。
    /// 惰性播种依赖首次交互，不够稳健；改为应用启动后调用一次。
    /// 同时执行数据迁移：修复旧版粘贴图标 E16F → E77F。</summary>
    public void EnsureSeeded()
    {
        lock (_lock)
        {
            try { SeedIfEmpty("pane"); SeedIfEmpty("device"); MigratePasteIcon(); }
            catch (Exception ex) { AppLog.Warn("MenuConfig", $"启动播种右键菜单失败: {ex.Message}"); }
        }
    }

    /// <summary>修复旧版数据库中的粘贴图标（E16F 已弃用 → E77F）。</summary>
    private void MigratePasteIcon()
    {
        try
        {
            using var conn = new SqliteConnection(_connString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE context_menu SET Icon='\uE77F' WHERE Icon='\uE16F';";
            int n = cmd.ExecuteNonQuery();
            if (n > 0) AppLog.Info("MenuConfig", $"迁移了 {n} 个旧版粘贴图标 (E16F→E77F)");
        }
        catch (Exception ex) { AppLog.Warn("MenuConfig", $"粘贴图标迁移失败: {ex.Message}"); }
    }

    /// <summary>读取某组别下启用的菜单配置，按 Sort 升序。首次(空表)自动播种。</summary>
    public IReadOnlyList<MenuCommandConfig> Load(string group)
    {
        lock (_lock)
        {
            SeedIfEmpty(group);
            var rows = new List<MenuCommandConfig>();
            using var conn = new SqliteConnection(_connString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Label, Icon, Command, Enabled, Sort, Kind FROM context_menu WHERE [Group]=$g ORDER BY Sort, Id;";
            cmd.Parameters.AddWithValue("$g", group);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add(new MenuCommandConfig
                {
                    Id = r.GetString(0), Group = group,
                    Label = r.IsDBNull(1) ? "" : r.GetString(1),
                    Icon = r.IsDBNull(2) ? "" : r.GetString(2),
                    Command = r.IsDBNull(3) ? "" : r.GetString(3),
                    Enabled = !r.IsDBNull(4) && r.GetInt64(4) != 0,
                    Sort = (int)(r.IsDBNull(5) ? 0 : r.GetInt64(5)),
                    Kind = r.IsDBNull(6) ? "item" : r.GetString(6)
                });
            return rows;
        }
    }

    /// <summary>切换某项的启用状态。</summary>
    public void SetEnabled(string id, bool enabled)
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE context_menu SET Enabled=$e WHERE Id=$id;";
            cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>持久化整组排序与启停（设置页保存，重写整个组最简单）。</summary>
    public void SaveGroup(string group, IEnumerable<MenuCommandConfig> items)
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connString);
            conn.Open();
            using (var tx = conn.BeginTransaction())
            {
                using (var del = conn.CreateCommand())
                {
                    del.CommandText = "DELETE FROM context_menu WHERE [Group]=$g;";
                    del.Parameters.AddWithValue("$g", group);
                    del.Transaction = tx;
                    del.ExecuteNonQuery();
                }
                int sort = 0;
                foreach (var it in items)
                {
                    using var ins = conn.CreateCommand();
                    ins.CommandText = "INSERT INTO context_menu(Id,[Group],Label,Icon,Command,Enabled,Sort,Kind) VALUES($id,$g,$l,$ic,$c,$e,$s,$k);";
                    ins.Parameters.AddWithValue("$id", it.Id);
                    ins.Parameters.AddWithValue("$g", group);
                    ins.Parameters.AddWithValue("$l", it.Label);
                    ins.Parameters.AddWithValue("$ic", it.Icon);
                    ins.Parameters.AddWithValue("$c", it.Command);
                    ins.Parameters.AddWithValue("$e", it.Enabled ? 1 : 0);
                    ins.Parameters.AddWithValue("$s", sort++);
                    ins.Parameters.AddWithValue("$k", it.Kind);
                    ins.Transaction = tx;
                    ins.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
    }

    /// <summary>仅在表内该组记录数为 0 时播种默认菜单（幂等，不覆盖用户改动）。</summary>
    private void SeedIfEmpty(string group)
    {
        using var conn = new SqliteConnection(_connString);
        conn.Open();
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM context_menu WHERE [Group]=$g;";
        check.Parameters.AddWithValue("$g", group);
        var cnt = Convert.ToInt64(check.ExecuteScalar());
        if (cnt > 0) return;

        if (group == "pane")
        {
            SaveGroupCore(conn, group, new[]
            {
                C("pane.open", "打开", "\uE8A5", "open"),
                C("pane.open_system", "在系统中打开", "\uE774", "open_system"),
                Sep("pane._s1"),
                C("pane.copy", "复制", "\uE8C8", "copy"),
                C("pane.cut", "剪切", "\uE8C6", "cut"),
                C("pane.paste", "粘贴", "\uE77F", "paste"),
                C("pane.delete", "删除", "\uE74D", "delete"),
                Sep("pane._s2"),
                C("pane.send_other", "发送到另一栏", "\uE8C8", "send_other"),
                C("pane.compress", "压缩为 ZIP", "\uE8B7", "compress"),
                C("pane.extract", "解压到当前目录", "\uE8B7", "extract"),
                C("pane.workflow_src", "设为工作流源目录", "\uE70F", "set_workflow_source"),
                Sep("pane._s3"),
                C("pane.rename", "重命名", "\uE70F", "rename"),
                C("pane.new_folder", "新建文件夹", "\uE8B7", "new_folder"),
                C("pane.new_file", "新建文本文档", "\uE8B7", "new_file"),
                C("pane.bookmark", "设为书签", "\uE8A4", "bookmark"),
                Sep("pane._s4"),
                C("pane.copy_path", "复制路径", "\uE8C8", "copy_path"),
                C("pane.copy_name", "复制文件名", "\uE8C8", "copy_name"),
                C("pane.open_new_tab", "在新标签页中打开", "\uE8A5", "open_new_tab"),
                Sep("pane._s4b"),
                C("pane.refresh", "刷新", "\uE72C", "refresh"),
                Sep("pane._s5"),
                Toggleable("pane.outexport", "导出", "\uE74C", ""),
                C("pane.properties", "属性", "\uE946", "properties"),
            });
        }
        else if (group == "device")
        {
            SaveGroupCore(conn, group, new[]
            {
                C("dev.open", "打开", "\uE8A5", "open"),
                C("dev.open_system", "下载并在系统中打开", "\uE774", "open_system"),
                C("dev.send_other", "发送到另一栏", "\uE8C8", "send_other"),
                Sep("dev._s1"),
                C("dev.copy", "复制", "\uE8C8", "copy"),
                C("dev.paste", "粘贴到此处", "\uE77F", "paste"),
                C("dev.delete", "删除", "\uE74D", "delete"),
                Sep("dev._s2"),
                C("dev.new_folder", "新建文件夹", "\uE8B7", "new_folder"),
                C("dev.rename", "重命名", "\uE70F", "rename"),
                C("dev.refresh", "刷新", "\uE72C", "refresh"),
            });
        }
    }

    private static void SaveGroupCore(SqliteConnection conn, string group, IEnumerable<MenuCommandConfig> items)
    {
        int sort = 0;
        foreach (var it in items)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO context_menu(Id,[Group],Label,Icon,Command,Enabled,Sort,Kind) VALUES($id,$g,$l,$ic,$c,$e,$s,$k);";
            ins.Parameters.AddWithValue("$id", it.Id);
            ins.Parameters.AddWithValue("$g", group);
            ins.Parameters.AddWithValue("$l", it.Label);
            ins.Parameters.AddWithValue("$ic", it.Icon);
            ins.Parameters.AddWithValue("$c", it.Command);
            ins.Parameters.AddWithValue("$e", it.Enabled ? 1 : 0);
            ins.Parameters.AddWithValue("$s", sort++);
            ins.Parameters.AddWithValue("$k", it.Kind);
            ins.ExecuteNonQuery();
        }
    }

    private static MenuCommandConfig C(string id, string label, string icon, string cmd)
        => new() { Id = id, Group = "pane", Label = label, Icon = icon, Command = cmd, Enabled = true, Kind = "item" };

    private static MenuCommandConfig Sep(string id)
        => new() { Id = id, Group = "pane", Enabled = true, Kind = "separator" };

    private static MenuCommandConfig Toggleable(string id, string label, string icon, string cmd)
        => new() { Id = id, Group = "pane", Label = label, Icon = icon, Command = cmd, Enabled = true, Kind = "submenu" };
}