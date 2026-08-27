using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FastTransfer.Services;

public enum AppTheme { Light, Dark, System }

/// <summary>
/// 统一设置（配置即数据，§5 / §3.4）：后台读写 SQLite settings 表；前台暴露强类型属性与变更通知。
/// </summary>
public sealed class AppSettings : INotifyPropertyChanged
{
    public static readonly AppSettings Current = new();
    private readonly Dictionary<string, string> _cache = new();
    private bool _loaded;

    public event PropertyChangedEventHandler? PropertyChanged;

    #region 读取/写入

    private void EnsureLoaded()
    {
        if (_loaded) return;
        foreach (var (k, v) in DatabaseService.Current.AllSettings())
            _cache[k] = v;
        _loaded = true;
    }

    private string Get(string key, string def)
    {
        EnsureLoaded();
        return _cache.TryGetValue(key, out var v) && v != null ? v : def;
    }

    private bool GetBool(string key, bool def) => bool.TryParse(Get(key, def.ToString()), out var b) ? b : def;
    private int GetInt(string key, int def) => int.TryParse(Get(key, def.ToString()), out var i) ? i : def;
    private double GetDouble(string key, double def) => double.TryParse(Get(key, def.ToString()), out var d) ? d : def;

    private void Set(string key, string value, [CallerMemberName] string? prop = null)
    {
        EnsureLoaded();
        var old = _cache.TryGetValue(key, out var v) ? v : null;
        if (old == value) return;
        _cache[key] = value;
        DatabaseService.Current.SetSetting(key, value);
        if (prop != null) OnPropertyChanged(prop);
    }

    #endregion

    #region 外观与交互

    public bool UseSystemTheme { get => GetBool("ui.useSystemTheme", true); set { Set("ui.useSystemTheme", value.ToString()); OnPropertyChanged(nameof(Theme)); } }
    public AppTheme Theme
    {
        get
        {
            if (UseSystemTheme) return AppTheme.System;
            var t = Get("ui.theme", "System");
            return Enum.TryParse<AppTheme>(t, out var e) ? e : AppTheme.System;
        }
        set { Set("ui.theme", value.ToString()); }
    }
    public bool ReduceMotion { get => GetBool("ui.reduceMotion", false); set { Set("ui.reduceMotion", value.ToString()); } }
    public double FontScale { get => GetDouble("ui.fontScale", 1.0); set { Set("ui.fontScale", value.ToString()); } }

    #endregion

    #region 传输

    public string DefaultOperation { get => Get("transfer.defaultOp", "Copy"); set { Set("transfer.defaultOp", value); } }
    public string ConflictPolicy { get => Get("transfer.conflict", "Ask"); set { Set("transfer.conflict", value); } }
    public int ChunkSizeKb { get => GetInt("transfer.chunkKb", 512); set { Set("transfer.chunkKb", value.ToString()); } }
    public int MaxConcurrency { get => GetInt("transfer.concurrency", 4); set { Set("transfer.concurrency", value.ToString()); } }
    public bool EnableResume { get => GetBool("transfer.resume", true); set { Set("transfer.resume", value.ToString()); } }
    public bool EnableVerify { get => GetBool("transfer.verify", true); set { Set("transfer.verify", value.ToString()); } }
    public int WatchdogTimeoutSec { get => GetInt("transfer.watchdogSec", 30); set { Set("transfer.watchdogSec", value.ToString()); } }
    public int RetryCount { get => GetInt("transfer.retry", 3); set { Set("transfer.retry", value.ToString()); } }
    public long ThrottleBps { get => GetInt("transfer.throttleBps", 0); set { Set("transfer.throttleBps", value.ToString()); } }
    public string AdbPath { get => Get("adb.path", "adb"); set { Set("adb.path", value); } }
    public int AdbProcessTimeoutSec { get => GetInt("adb.procTimeoutSec", 300); set { Set("adb.procTimeoutSec", value.ToString()); } }
    public bool AdbUseTarStream { get => GetBool("adb.tarStream", true); set { Set("adb.tarStream", value.ToString()); } }
    public string AdbTarCompression { get => Get("adb.tarCompression", "none"); set { Set("adb.tarCompression", value); } }
    public int AdbWirelessPort { get => GetInt("adb.wirelessPort", 5555); set { Set("adb.wirelessPort", value.ToString()); } }

    #endregion

    #region MTP

    public bool EnableMtp { get => GetBool("mtp.enable", true); set { Set("mtp.enable", value.ToString()); } }
    public int MtpEnumTimeoutMs { get => GetInt("mtp.enumTimeoutMs", 15000); set { Set("mtp.enumTimeoutMs", value.ToString()); } }

    #endregion

    #region 首页形态

    public bool UseFileManagerHome { get => GetBool("ui.homeFileManager", false); set { Set("ui.homeFileManager", value.ToString()); } }

    #endregion

    #region 动作

    public bool PlaySound { get => GetBool("ui.sound", true); set { Set("ui.sound", value.ToString()); } }
    public bool LogToDb { get => GetBool("logs.toDb", true); set { Set("logs.toDb", value.ToString()); } }
    public string LogLevel { get => Get("logs.level", "Information"); set { Set("logs.level", value); } }

    #endregion

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>清空内存缓存，下次读取重新加载（用于"还原默认"）。</summary>
    public void ClearCache()
    {
        _cache.Clear();
        _loaded = false;
    }
}