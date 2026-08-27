using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;

namespace FastTransfer.Services;

/// <summary>
/// 全局文件系统索引服务（§4.5）：后台并行扫描目录树 → 分批写入 SQLite search_index。
/// 支持 建立/重建（清表全扫）、继续（跳过已完成的根，INSERT-OR-IGNORE 去重续传）、终止（保留已扫数据）。
/// 多根合并、纳入/排除规则可配；供搜索、分析、导出共用同一份索引。
/// 并行策略：每个根下的一级子目录并行扫描（Channel 无需，直接 Parallel.ForEachAsync），
/// 文件元数据经 EnumerationOptions 一次枚举取得，显著快于单线程逐 FileInfo。
/// </summary>
public sealed class SearchIndexService
{
    public static readonly SearchIndexService Current = new();

    public event Action<IndexState>? StateChanged;

    public sealed class IndexState
    {
        public bool Running;
        public bool Completed;
        public long Scanned;
        public long TotalBytes;
        public string? Root;
        public string? LastError;
        public string? Message;
    }

    // 默认跳过常见非用户目录（启发式）
    private static readonly HashSet<string> DefaultSkipDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "System32", "System", "Program Files", "Program Files (x86)",
        "ProgramData", "WinSxS", "Assembly", "Microsoft.NET", "Microsoft",
        "AppData", "Application Data", "Common Files",
        ".git", ".svn", ".hg", "node_modules", "packages", "bower_components", "vendor",
        "bin", "obj", "Debug", "Release", "x64", "x86", "ARM64",
        "$Recycle.Bin", "System Volume Information", "Recovery", "WindowsApps",
        "Boot", "EFI", "MSOCache", "Config.Msi", "Installer",
        "tmp", "temp", "cache", "logs", " CrashDumps"
    };

    private volatile bool _running;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private long _scanned;
    private long _total;
    private string? _root;
    private string? _lastError;

    // 多线程索引优化：ConcurrentQueue + 单消费者
    private readonly ConcurrentQueue<(string Path, long Size, DateTime Modified, string Type, string? Hash)> _indexQueue = new();
    private readonly AutoResetEvent _queueEvent = new(false);
    private Task? _consumerTask;
    private CancellationTokenSource? _consumerCts;
    private volatile bool _consumerDone;

    public bool IsRunning => _running;

    private const string CompletedRootsKey = "IndexCompletedRoots";

    private void SetState(Action<IndexState> mutate)
    {
        var s = new IndexState
        {
            Running = _running,
            Scanned = Interlocked.Read(ref _scanned),
            TotalBytes = Interlocked.Read(ref _total),
            Root = _root,
            LastError = _lastError
        };
        try { mutate(s); } catch { }
        StateChanged?.Invoke(s);
    }

    /// <summary>强行终止当前扫描（保留已入库数据，供"继续"复用）。</summary>
    public void Cancel()
    {
        lock (_gate) { try { _cts?.Cancel(); } catch { } }
    }

    /// <summary>清空计数（供"清空索引"后刷新 UI）。</summary>
    public void ResetProgress()
    {
        Interlocked.Exchange(ref _scanned, 0);
        Interlocked.Exchange(ref _total, 0);
        _root = null;
        _lastError = null;
        SetState(s => { s.Running = false; s.Scanned = 0; s.TotalBytes = 0; s.Message = "已清空"; });
    }

    /// <summary>建立/重建：清空索引 + 清空完成记录 → 全量扫描。</summary>
    public Task RebuildAsync(IEnumerable<string> roots)
    {
        return Task.Run(() =>
        {
            DatabaseService.Current.ClearSearchIndex();
            TrySetSetting(CompletedRootsKey, "");
            _ = ScanRootsAsync(roots);
        });
    }

    /// <summary>继续：跳过已完成的根目录，从剩余根继续扫描（INSERT-OR-IGNORE 去重，不丢失已有进度）。</summary>
    public Task ResumeAsync(IEnumerable<string> roots)
    {
        return Task.Run(() => _ = ScanRootsAsync(roots));
    }

    private async Task ScanRootsAsync(IEnumerable<string> roots)
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            _cts = new CancellationTokenSource();
        }
        _consumerCts = new CancellationTokenSource();
        _consumerDone = false;
        // 清空队列
        while (_indexQueue.TryDequeue(out _)) { }
        // 启动单消费者线程
        _consumerTask = IndexConsumerAsync(_consumerCts.Token);

        Interlocked.Exchange(ref _scanned, 0);
        Interlocked.Exchange(ref _total, 0);
        _root = null;
        _lastError = null;
        AppLog.Info("Search", "开始扫描文件系统索引");
        SetState(s => { s.Running = true; s.Message = "扫描中…"; });

        var done = new HashSet<string>(TrySetting(CompletedRootsKey)?.Split(';', StringSplitOptions.RemoveEmptyEntries)
                                        ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        try
        {
            var pending = roots
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.TrimEnd('\\'))
                .Where(r => Directory.Exists(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(r => !done.Contains(r))
                .ToList();

            foreach (var root in pending)
            {
                Interlocked.Exchange(ref _scanned, DatabaseService.Current.CountIndex());
                _root = root;
                _lastError = null;
                SetState(s => { s.Root = root; s.Message = $"扫描 {root}…"; });
                await ScanRootAsync(root, _cts.Token).ConfigureAwait(false);
                // 整根完成才标记：未被终止则视为"已完成根"，供续传跳过
                _cts.Token.ThrowIfCancellationRequested();
                done.Add(root);
                TrySetSetting(CompletedRootsKey, string.Join(";", done));
            }

            // 通知消费者所有数据已入队
            _consumerDone = true;
            _queueEvent.Set();

            // 等待消费者处理完剩余数据
            if (_consumerTask != null)
                await _consumerTask.ConfigureAwait(false);

            // 全索引就绪后重建全文索引（外部内容表重灌），保证即时搜索命中
            DatabaseService.Current.RebuildFullText();
            AppLog.Info("Search", $"索引扫描完成：{Interlocked.Read(ref _scanned)} 项 / {FileEntry.HumanizeBytes(Interlocked.Read(ref _total))}");
        }
        catch (OperationCanceledException)
        {
            _consumerDone = true;
            _queueEvent.Set();
            _lastError = "扫描已中止（已保存进度，可点「继续」续扫）";
            AppLog.Warn("Search", "索引扫描被终止");
            SetState(s => s.LastError = "扫描已中止，进度已保留，点「继续」续扫");
        }
        catch (Exception ex)
        {
            _consumerDone = true;
            _queueEvent.Set();
            _lastError = ex.Message;
            AppLog.Error("Search", ex, "索引扫描失败");
            SetState(s => s.LastError = ex.Message);
        }
        finally
        {
            lock (_gate) { _running = false; }
            SetState(s => { s.Running = false; s.Completed = true; });
        }
    }

    /// <summary>扫描单个根：根自身文件直接流式扫，其下顶层子目录并行流式递归扫。</summary>
    private async Task ScanRootAsync(string root, CancellationToken ct)
    {
        var include = (TrySetting("IndexIncludeDirs") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
        var exclude = (TrySetting("IndexExcludeDirs") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);

        string[] topSubs;
        try { topSubs = Directory.GetDirectories(root); }
        catch { topSubs = Array.Empty<string>(); }

        ScanDirFiles(root, include, exclude, ct, recursive: false);

        var opts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount),
            CancellationToken = ct
        };
        var candidates = topSubs
            .Where(sub => !Excluded(sub, exclude))
            .Where(sub => Included(sub, include))
            .ToList();
        await Parallel.ForEachAsync(candidates, opts, (sub, inner) =>
        {
            ScanDirFiles(sub, include, exclude, inner, recursive: true);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>
    /// 流式枚举一个目录（可递归整棵子树）并分批入队到 ConcurrentQueue。
    /// 由系统层遍历目录，显著快于逐目录 GetFiles + 逐 FileInfo。
    /// 扫描线程不阻塞 DB 写入，所有写入由单消费者线程处理。
    /// </summary>
    private void ScanDirFiles(string baseDir, string[] include, string[] exclude, CancellationToken ct, bool recursive)
    {
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = recursive,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false
            };
            foreach (var entry in new DirectoryInfo(baseDir).EnumerateFileSystemInfos("*", opts))
            {
                if (ct.IsCancellationRequested) return;
                var path = entry.FullName;
                // 跳过常见非用户目录中的文件
                if (IsInSkippedDir(path)) continue;
                if (Excluded(path, exclude)) continue;
                if (!Included(path, include)) continue;
                if (entry is DirectoryInfo) continue;   // 仅索引文件，目录不入库

                long size = 0; var mod = default(DateTime);
                if (entry is FileInfo fi)
                {
                    try { size = fi.Length; mod = fi.LastWriteTime; } catch { }
                }
                _indexQueue.Enqueue((path, size, mod, "file", null));
                Interlocked.Increment(ref _scanned);
                Interlocked.Add(ref _total, size);
                // 通知消费者有新数据
                _queueEvent.Set();
            }
        }
        catch { /* 目录不可读等：跳过该子树 */ }
    }

    /// <summary>
    /// 单消费者线程：从 ConcurrentQueue 取出数据，批量写入 SQLite。
    /// 避免多个扫描线程同时竞争写锁，大幅减少锁争用。
    /// </summary>
    private Task IndexConsumerAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            const int batchSize = 512;
            var batch = new List<(string Path, long Size, DateTime Modified, string Type, string? Hash)>(batchSize);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // 尽可能多地取出
                    while (_indexQueue.TryDequeue(out var item) && batch.Count < batchSize)
                    {
                        batch.Add(item);
                    }

                    if (batch.Count > 0)
                    {
                        DatabaseService.Current.AddIndexBatch(batch, deviceId: null);
                        SetProgress();
                        batch.Clear();
                    }

                    // 队列为空且生产者已结束 → 退出
                    if (_indexQueue.IsEmpty && _consumerDone)
                        break;

                    // 队列为空但生产者仍在工作 → 等待信号
                    if (_indexQueue.IsEmpty)
                    {
                        // 等待信号（最多 500ms，避免极端情况信号丢失）
                        _queueEvent.WaitOne(500);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Error("Search", ex, "索引消费者线程异常");
            }
            finally
            {
                // 最后一次写入
                while (_indexQueue.TryDequeue(out var item))
                {
                    batch.Add(item);
                    if (batch.Count >= batchSize)
                    {
                        DatabaseService.Current.AddIndexBatch(batch, deviceId: null);
                        batch.Clear();
                    }
                }
                if (batch.Count > 0)
                    DatabaseService.Current.AddIndexBatch(batch, deviceId: null);
            }
        }, ct);
    }

    private void SetProgress()
    {
        // 节流：批量上报，避免每批都广播导致 UI 卡顿
        SetState(s => { s.Scanned = Interlocked.Read(ref _scanned); s.TotalBytes = Interlocked.Read(ref _total); });
    }

    /// <summary>检查路径是否包含在默认跳过的目录中（启发式）。</summary>
    private static bool IsInSkippedDir(string path)
    {
        try
        {
            var parts = path.Split('\\');
            return parts.Any(p => DefaultSkipDirNames.Contains(p));
        }
        catch { return false; }
    }

    private static bool Excluded(string dir, string[] exclude) =>
        exclude.Length > 0 && exclude.Any(e => !string.IsNullOrEmpty(e) && dir.StartsWith(e.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    private static bool Included(string dir, string[] include) =>
        include.Length == 0 || include.Any(i => dir.StartsWith(i.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    private static string? TrySetting(string key)
    {
        try { return DatabaseService.Current.GetSetting(key); }
        catch { return null; }
    }

    private static void TrySetSetting(string key, string value)
    {
        try { DatabaseService.Current.SetSetting(key, value); }
        catch { }
    }
}

/// <summary>搜索索引的转义与查询辅助（保留给搜索页与导出共用）。</summary>
public static class IndexQuery
{
    public const string SqlEscapeLike = "_";
}