using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastTransfer.Models;

namespace FastTransfer.Services;

/// <summary>
/// 应用设置。持久化到 SQLite（app_settings 表，%LocalAppData%\FastTransfer\fasttransfer.db），
/// 同时保留对原 settings.json 的写入以兼容旧逻辑。
/// 对外 API 保持不变，SettingsPage 等调用方照常使用。
/// </summary>
public sealed class AppSettings
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTransfer");
    private static readonly string File = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppSettings Current { get; } = Load();

    // ---- 传输 ----
    public int Parallelism { get; set; } = 4;          // 可移动磁盘并行复制线程数
    public int BufferSizeKb { get; set; } = 1024;      // 传输缓冲区 (KB)
    public OverwriteMode OverwriteMode { get; set; } = OverwriteMode.Rename;
    public VerifyMode VerifyMode { get; set; } = VerifyMode.Size;
    public OperationMode OperationMode { get; set; } = OperationMode.Copy;
    public int MaxRetries { get; set; } = 3;
    public int RetryDelayMs { get; set; } = 800;
    public bool PreserveTimestamps { get; set; } = true;
    /// <summary>断点续传：目标已存在且大小一致则跳过，不做重复拷贝。</summary>
    public bool ResumeBroken { get; set; } = true;
    /// <summary>多设备同时传输时，每个设备分配多少并行线程。</summary>
    public int PerDeviceParallelism { get; set; } = 2;
    /// <summary>多设备同时传输（同时向多个目标设备复制）。</summary>
    public bool EnableMultiDevice { get; set; } = true;

    // ---- 界面 ----
    public bool UseSystemTheme { get; set; } = true;
    public AppTheme Theme { get; set; } = AppTheme.Default;
    /// <summary>UI 形态：false=经典队列式，true=双栏文件管理器。</summary>
    public bool UseFileManager { get; set; } = true;
    /// <summary>本次启动是否已应用过主题。</summary>
    [JsonIgnore]
    public bool ThemeApplied { get; set; }

    // ---- 搜索 ----
    public int SearchMaxResults { get; set; } = 5000;
    public bool SearchIncludeContent { get; set; } = false;
    public int SearchContentMaxSizeKb { get; set; } = 64;

    // ---- 日志 ----
    public string LogLevel { get; set; } = "Info";
    public int LogMaxDays { get; set; } = 30;
    public bool LogAutoCleanup { get; set; } = true;

    // ---- 文件管理 ----
    public bool FileManagerShowHidden { get; set; } = false;
    public bool FileManagerConfirmDelete { get; set; } = true;
    public bool FileManagerShowExtensions { get; set; } = true;
    public bool FileManagerAutoScanDevices { get; set; } = true;

    // ---- 高级 ----
    public bool EnableDragDrop { get; set; } = true;
    public bool ShowTransferCompleteDialog { get; set; } = true;
    public bool AutoCheckUpdate { get; set; } = true;

    // ---- 设备 ----
    /// <summary>adb.exe 路径。留空时自动探测（PATH / %ANDROID_HOME% / 常见 SDK 目录）。</summary>
    public string AdbPath { get; set; } = "";

    /// <summary>启用 WPD/MTP 支持。WPD 厂商驱动在部分设备上存在原生崩溃（0xc0000005）风险，
    /// 纯安卓/苹果用户建议关闭并改用 ADB（设置 → 设备 → adb.exe）。</summary>
    public bool EnableMtp { get; set; } = true;

    // ---- 自动清理 ----
    public int AutoCleanHistoryDays { get; set; } = 90;
    public int AutoCleanLogDays { get; set; } = 30;

    public void Save()
    {
        // 持久化到 SQLite 表（持久层）
        try
        {
            var db = DatabaseService.Current;
            db.UpsertSetting("parallelism", Parallelism.ToString());
            db.UpsertSetting("bufferSizeKb", BufferSizeKb.ToString());
            db.UpsertSetting("overwriteMode", OverwriteMode.ToString());
            db.UpsertSetting("verifyMode", VerifyMode.ToString());
            db.UpsertSetting("operationMode", OperationMode.ToString());
            db.UpsertSetting("maxRetries", MaxRetries.ToString());
            db.UpsertSetting("retryDelayMs", RetryDelayMs.ToString());
            db.UpsertSetting("preserveTimestamps", PreserveTimestamps.ToString());
            db.UpsertSetting("resumeBroken", ResumeBroken.ToString());
            db.UpsertSetting("perDeviceParallelism", PerDeviceParallelism.ToString());
            db.UpsertSetting("enableMultiDevice", EnableMultiDevice.ToString());
            db.UpsertSetting("useSystemTheme", UseSystemTheme.ToString());
            db.UpsertSetting("theme", Theme.ToString());
            db.UpsertSetting("useFileManager", UseFileManager.ToString());
            db.UpsertSetting("searchMaxResults", SearchMaxResults.ToString());
            db.UpsertSetting("searchIncludeContent", SearchIncludeContent.ToString());
            db.UpsertSetting("searchContentMaxSizeKb", SearchContentMaxSizeKb.ToString());
            db.UpsertSetting("logLevel", LogLevel);
            db.UpsertSetting("logMaxDays", LogMaxDays.ToString());
            db.UpsertSetting("logAutoCleanup", LogAutoCleanup.ToString());
            db.UpsertSetting("fileManagerShowHidden", FileManagerShowHidden.ToString());
            db.UpsertSetting("fileManagerConfirmDelete", FileManagerConfirmDelete.ToString());
            db.UpsertSetting("fileManagerShowExtensions", FileManagerShowExtensions.ToString());
            db.UpsertSetting("fileManagerAutoScanDevices", FileManagerAutoScanDevices.ToString());
            db.UpsertSetting("enableDragDrop", EnableDragDrop.ToString());
            db.UpsertSetting("showTransferCompleteDialog", ShowTransferCompleteDialog.ToString());
            db.UpsertSetting("autoCheckUpdate", AutoCheckUpdate.ToString());
            db.UpsertSetting("autoCleanHistoryDays", AutoCleanHistoryDays.ToString());
            db.UpsertSetting("autoCleanLogDays", AutoCleanLogDays.ToString());
            db.UpsertSetting("adbPath", AdbPath);
            db.UpsertSetting("enableMtp", EnableMtp.ToString());
        }
        catch
        {
            // 保存失败不影响运行
        }

        // 兼容：仍写入原 settings.json
        try
        {
            Directory.CreateDirectory(Dir);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch
        {
            // 保存失败不影响运行
        }
    }

    private static AppSettings Load()
    {
        AppSettings s;
        try
        {
            if (System.IO.File.Exists(File))
            {
                var d = JsonSerializer.Deserialize<AppSettings>(System.IO.File.ReadAllText(File), JsonOpts);
                if (d != null) { s = d; }
                else { s = new AppSettings(); }
            }
            else
            {
                s = new AppSettings();
            }
        }
        catch { s = new AppSettings(); }

        // 以数据库为持久层：数据库存在则覆盖默认值（DB 值优先于 JSON 默认值）
        try
        {
            var db = DatabaseService.Current;
            db.EnsureMigrated();
            ApplyDbOverrides(s, db.GetAllSettings());
        }
        catch { /* 数据库不可用时退回内存/JSON 值 */ }

        return s;
    }

    private static void ApplyDbOverrides(AppSettings s, System.Collections.Generic.Dictionary<string, string> map)
    {
        if (map == null || map.Count == 0) return;

        // 需在【迁移完成后】调用：此时 settings.json 中的键已逐项写入 app_settings。
        // 无论来源（迁移或本次保存），表中已存在的值都优先覆盖默认值。
        if (TryInt(map, "parallelism", out var v)) s.Parallelism = v;
        if (TryInt(map, "bufferSizeKb", out v)) s.BufferSizeKb = v;
        if (TryEnum(map, "overwriteMode", out OverwriteMode e1)) s.OverwriteMode = e1;
        if (TryEnum(map, "verifyMode", out VerifyMode e2)) s.VerifyMode = e2;
        if (TryEnum(map, "operationMode", out OperationMode e3)) s.OperationMode = e3;
        if (TryInt(map, "maxRetries", out v)) s.MaxRetries = v;
        if (TryInt(map, "retryDelayMs", out v)) s.RetryDelayMs = v;
        if (TryBool(map, "preserveTimestamps", out var b)) s.PreserveTimestamps = b;
        if (TryBool(map, "resumeBroken", out b)) s.ResumeBroken = b;
        if (TryInt(map, "perDeviceParallelism", out v)) s.PerDeviceParallelism = v;
        if (TryBool(map, "enableMultiDevice", out b)) s.EnableMultiDevice = b;
        if (TryBool(map, "useSystemTheme", out b)) s.UseSystemTheme = b;
        if (TryEnum(map, "theme", out AppTheme t1)) s.Theme = t1;
        if (TryBool(map, "useFileManager", out b)) s.UseFileManager = b;
        if (TryInt(map, "searchMaxResults", out v)) s.SearchMaxResults = v;
        if (TryBool(map, "searchIncludeContent", out b)) s.SearchIncludeContent = b;
        if (TryInt(map, "searchContentMaxSizeKb", out v)) s.SearchContentMaxSizeKb = v;
        if (map.TryGetValue("logLevel", out var lv)) s.LogLevel = lv;
        if (TryInt(map, "logMaxDays", out v)) s.LogMaxDays = v;
        if (TryBool(map, "logAutoCleanup", out b)) s.LogAutoCleanup = b;
        if (TryBool(map, "fileManagerShowHidden", out b)) s.FileManagerShowHidden = b;
        if (TryBool(map, "fileManagerConfirmDelete", out b)) s.FileManagerConfirmDelete = b;
        if (TryBool(map, "fileManagerShowExtensions", out b)) s.FileManagerShowExtensions = b;
        if (TryBool(map, "fileManagerAutoScanDevices", out b)) s.FileManagerAutoScanDevices = b;
        if (TryBool(map, "enableDragDrop", out b)) s.EnableDragDrop = b;
        if (TryBool(map, "showTransferCompleteDialog", out b)) s.ShowTransferCompleteDialog = b;
        if (TryBool(map, "autoCheckUpdate", out b)) s.AutoCheckUpdate = b;
        if (TryInt(map, "autoCleanHistoryDays", out v)) s.AutoCleanHistoryDays = v;
        if (TryInt(map, "autoCleanLogDays", out v)) s.AutoCleanLogDays = v;
        if (map.TryGetValue("adbPath", out var adb)) s.AdbPath = adb;
        if (TryBool(map, "enableMtp", out b)) s.EnableMtp = b;
    }

    private static bool TryInt(System.Collections.Generic.Dictionary<string, string> map, string key, out int val)
    {
        val = 0;
        if (map.TryGetValue(key, out var str) && int.TryParse(str, out val)) return true;
        return false;
    }

    private static bool TryBool(System.Collections.Generic.Dictionary<string, string> map, string key, out bool val)
    {
        val = false;
        if (map.TryGetValue(key, out var str) && bool.TryParse(str, out val)) return true;
        return false;
    }

    private static bool TryEnum<T>(System.Collections.Generic.Dictionary<string, string> map, string key, out T val)
        where T : struct, Enum
    {
        if (map.TryGetValue(key, out var str) &&
            (Enum.TryParse<T>(str, out val) || (int.TryParse(str, out var n) && Enum.TryParse<T>(n.ToString(), out val))))
            return true;
        val = default;
        return false;
    }
}

public enum AppTheme
{
    Default,
    Light,
    Dark
}