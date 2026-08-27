using System.Text;
using System.Text.Json;

namespace FastTransfer.Services;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// 应用日志服务：写入 %LocalAppData%\FastTransfer\Logs\，按天滚动，含时间戳 / 级别 / 分类 / 完整异常链。
/// 线程安全，任何线程可调用。
/// </summary>
public sealed class AppLog
{
    private static readonly object Gate = new();
    private static string? _currentFile;
    private static StreamWriter? _writer;
    private static string _currentDate = "";

    static AppLog() => InitFile();

    private static void InitFile()
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FastTransfer", "Logs");
            Directory.CreateDirectory(dir);

            _currentDate = DateTime.Now.ToString("yyyyMMdd");
            _currentFile = Path.Combine(dir, $"transfer_{_currentDate}.log");
            _writer = new StreamWriter(_currentFile, append: true, Encoding.UTF8)
            {
                AutoFlush = true
            };
        }
        catch { _writer = null; }
    }

    private static void EnsureWriter()
    {
        if (_writer == null) return;
        string today = DateTime.Now.ToString("yyyyMMdd");
        if (today != _currentDate)
        {
            try { _writer.Dispose(); } catch { }
            InitFile();
        }
    }

    public static void Write(LogLevel level, string category, string message)
    {
        lock (Gate)
        {
            EnsureWriter();
            if (_writer == null) return;
            try
            {
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level,-5}] [{category}] {message}";
                _writer.WriteLine(line);
            }
            catch { }
        }
    }

    public static void Error(string category, Exception ex, string context = "")
    {
        if (ex == null) return;
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(context)) sb.Append(context).Append(" → ");
        sb.Append(ex.GetType().Name).Append(": ").Append(ex.Message);

        // 完整异常链
        var cur = ex.InnerException;
        int depth = 0;
        while (cur != null && depth < 10)
        {
            sb.Append("\n  ← ").Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        if (!string.IsNullOrEmpty(ex.StackTrace)) sb.Append("\n  栈: ").Append(ex.StackTrace);

        Write(LogLevel.Error, category, sb.ToString());
    }

    public static void Debug(string c, string m) => Write(LogLevel.Debug, c, m);
    public static void Info(string c, string m) => Write(LogLevel.Info, c, m);
    public static void Warn(string c, string m) => Write(LogLevel.Warn, c, m);
}