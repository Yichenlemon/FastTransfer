using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace FastTransfer.Services;

/// <summary>一条日志记录（同时用于 Serilog 落盘与应用内日志查看器）。</summary>
public sealed class LogRecord
{
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string Level { get; set; } = "Info";
    public string Source { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string StackId { get; set; } = string.Empty;
}

/// <summary>
/// 统一日志（§3.5）：Serilog 落盘 + 进程内环形缓冲（供应用内查看器）+ 可选落库回调。
/// </summary>
public static class AppLog
{
    private static Serilog.Core.Logger? _logger;
    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<LogRecord> Ring = new();
    private const int RingCapacity = 2000;

    /// <summary>进程内日志查看器订阅此集合读取最近记录。</summary>
    public static event Action<LogRecord>? Recorded;

    /// <summary>由数据库服务注册，把日志异步写入 logs 表（可选）。</summary>
    public static Func<LogRecord, CancellationToken, System.Threading.Tasks.Task>? SinkToDb { get; set; }

    /// <summary>初始化 Serilog。必须在启动早期调用一次。</summary>
    public static void Init()
    {
        if (_logger != null) return;
        lock (Gate)
        {
            if (_logger != null) return;
            _logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .Enrich.FromLogContext()
                .WriteTo.File(
                    path: Path.Combine(AppPaths.LogDir, "app-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 30,
                    shared: true,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Source} {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
            Log.Logger = _logger;
        }
    }

    public static void Verbose(string src, string msg) => Write(LogEventLevel.Verbose, src, msg, null);
    public static void Debug(string src, string msg) => Write(LogEventLevel.Debug, src, msg, null);
    public static void Info(string src, string msg) => Write(LogEventLevel.Information, src, msg, null);
    public static void Warn(string src, string msg) => Write(LogEventLevel.Warning, src, msg, null);
    public static void Error(string src, string msg) => Write(LogEventLevel.Error, src, msg, null);
    public static void Error(string src, Exception ex, string msg) => Write(LogEventLevel.Error, src, msg, ex);

    private static void Write(LogEventLevel level, string src, string msg, Exception? ex)
    {
        var record = new LogRecord
        {
            CreatedAt = DateTime.Now,
            Level = level.ToString(),
            Source = src,
            Message = ex == null ? msg : $"{msg} | {ex}"
        };

        // 内存环形缓冲 + 事件通知（UI 查看器）
        Ring.Enqueue(record);
        while (Ring.Count > RingCapacity) Ring.TryDequeue(out _);
        try { Recorded?.Invoke(record); } catch { /* 订阅者异常不影响日志 */ }

        var logger = _logger;
        if (logger != null)
        {
            try
            {
                switch (level)
                {
                    case LogEventLevel.Verbose: logger.Verbose("[{Source}] {Msg}", src, msg); break;
                    case LogEventLevel.Debug: logger.Debug("[{Source}] {Msg}", src, msg); break;
                    case LogEventLevel.Information: logger.Information("[{Source}] {Msg}", src, msg); break;
                    case LogEventLevel.Warning: logger.Warning("[{Source}] {Msg}", src, msg); break;
                    case LogEventLevel.Error:
                        if (ex != null) logger.Error(ex, "[{Source}] {Msg}", src, msg);
                        else logger.Error("[{Source}] {Msg}", src, msg);
                        break;
                }
            }
            catch { /* I/O 失败不致命 */ }
        }

        // 异步落库回调
        var sink = SinkToDb;
        if (sink != null && level >= LogEventLevel.Information)
        {
            try
            {
                _ = sink(record, CancellationToken.None);
            }
            catch { /* 忽略 */ }
        }
    }

    /// <summary>当前进程内日志快照（最近到最早）。</summary>
    public static IReadOnlyList<LogRecord> Snapshot()
    {
        var list = new List<LogRecord>(Ring.Count);
        list.AddRange(Ring);
        return list;
    }

    /// <summary>把某一路径视为可安全导出的日志文本。</summary>
    public static string LatestLogFile()
    {
        var dir = new DirectoryInfo(AppPaths.LogDir);
        var latest = Array.FindAll(dir.GetFiles("app-*.log"), f => f.Length > 0);
        Array.Sort(latest, (a, b) => b.LastWriteTime.CompareTo(a.LastWriteTime));
        return latest.Length > 0 ? latest[0].FullName : string.Empty;
    }
}