using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FastTransfer.Models;

namespace FastTransfer.Services;

/// <summary>传输操作的聚合统计（跨线程，原子计数器）。</summary>
public sealed class TransferStats
{
    private long _totalBytes;
    private long _copiedBytes;
    private int _totalItems;
    private int _doneItems;
    private int _failedItems;
    private int _skippedItems;

    // 实时速度估算（UI 定时采样调用 ComputeSpeed）
    private long _lastSampleBytes;
    private long _lastSampleTick;
    private double _currentSpeed;   // 字节/秒
    private double _peakSpeed;      // 历史峰值 字节/秒
    private readonly object _speedLock = new();

    public bool IsRunning;
    public bool IsCancelled;
    public DateTime StartTime = DateTime.UtcNow;
    public DateTime EndTime = DateTime.UtcNow;
    public string? CurrentFileName;
    public string? LastError;

    public long TotalBytes { get => Interlocked.Read(ref _totalBytes); set => Interlocked.Exchange(ref _totalBytes, value); }
    public long CopiedBytes { get => Interlocked.Read(ref _copiedBytes); }
    public void AddBytes(long n) => Interlocked.Add(ref _copiedBytes, n);

    public int TotalItems { get => Volatile.Read(ref _totalItems); set => Interlocked.Exchange(ref _totalItems, value); }
    public int DoneItems { get => Volatile.Read(ref _doneItems); }
    public int FailedItems { get => Volatile.Read(ref _failedItems); }
    public int SkippedItems { get => Volatile.Read(ref _skippedItems); }
    public void AddDone() => Interlocked.Increment(ref _doneItems);
    public void AddFailed() => Interlocked.Increment(ref _failedItems);
    public void AddSkipped() => Interlocked.Increment(ref _skippedItems);

    public int FinishedItems => DoneItems + FailedItems + SkippedItems;

    /// <summary>当前瞬时速率（字节/秒）。由 UI 定时器周期调用 ComputeSpeed 维护。</summary>
    public double CurrentSpeed => _currentSpeed;

    /// <summary>本次传输的历史峰值速率（字节/秒）。</summary>
    public double PeakSpeed => _peakSpeed;

    public TimeSpan Elapsed => EndTime - StartTime;

    public void Reset()
    {
        _totalBytes = 0; _copiedBytes = 0; _totalItems = 0;
        _doneItems = 0; _failedItems = 0; _skippedItems = 0;
        IsRunning = false; IsCancelled = false;
        LastError = null; CurrentFileName = null;
        _currentSpeed = 0; _peakSpeed = 0;
        _lastSampleBytes = 0; _lastSampleTick = 0;
        StartTime = DateTime.UtcNow;
        EndTime = DateTime.UtcNow;
    }

    /// <summary>基于已拷贝字节数计算瞬时速率并更新峰值。返回当前速率（字节/秒）。UI 定时器调用。</summary>
    public double ComputeSpeed()
    {
        long nowTick = Stopwatch.GetTimestamp();
        long bytes = Interlocked.Read(ref _copiedBytes);
        lock (_speedLock)
        {
            if (_lastSampleTick == 0) { _lastSampleTick = nowTick; _lastSampleBytes = bytes; return 0; }
            long dt = nowTick - _lastSampleTick;
            if (dt < Stopwatch.Frequency / 8) return _currentSpeed; // 采样间隔至少 125ms
            double seconds = dt / (double)Stopwatch.Frequency;
            long db = bytes - _lastSampleBytes;
            _lastSampleTick = nowTick;
            _lastSampleBytes = bytes;
            if (seconds > 0 && db >= 0) _currentSpeed = db / seconds;
            if (_currentSpeed > _peakSpeed) _peakSpeed = _currentSpeed;
            return _currentSpeed;
        }
    }

    /// <summary>传输结束后清零瞬时速率，保留峰值（供完成弹窗展示）。</summary>
    public void MarkIdle()
    {
        _currentSpeed = 0;
    }

    public double Progress
    {
        get
        {
            long total = Interlocked.Read(ref _totalBytes);
            if (total <= 0) return 0;
            return Math.Clamp((double)Interlocked.Read(ref _copiedBytes) / total, 0, 1);
        }
    }
}

/// <summary>传输方向。</summary>
public enum TransferDirection
{
    LocalToLocal,   // 本地 → 本地（盘符间；同盘移动走原生 move）
    LocalToMtp,     // 本地文件 → MTP 设备
    MtpToLocal,     // MTP 设备 → 本地
    MtpToMtp,       // MTP 设备内 复制/移动
    LocalToAdb,     // 本地文件 → ADB 安卓设备
    AdbToLocal,     // ADB 安卓设备 → 本地
    AdbToAdb        // ADB 设备内 复制/移动
}

/// <summary>传输任务中的一个条目：描述一个“源 → 目标”映射。</summary>
public sealed class TransferJobItem
{
    /// <summary>设备 ID（方向涉及 MTP/ADB 设备时必填）。</summary>
    public string? DeviceId;
    // 本地源
    public string? SourceLocal;       // 本地源绝对路径
    public string? SourceMtpObjectId; // MTP 源对象 ID
    public string? SourceAdbPath;     // ADB 源绝对路径（如 /storage/emulated/0/DCIM/a.jpg）
    public long Size;
    // 目标
    public string? TargetLocal;       // 本地目标绝对路径（文件）
    public string? TargetMtpParent;   // MTP 目标父目录对象 ID（MTP 设备内）或相对根路径（本机→MTP）
    public string? TargetAdbParent;   // ADB 目标父目录绝对路径（本机→ADB / ADB 设备内）
    public string TargetName = "";    // 目标文件名
    public bool IsFolder;
}

/// <summary>
/// 统一传输引擎：支持本地↔本地、本地↔MTP、MTP 设备内、本地↔ADB、ADB 设备内，
/// 多方向、并行批量、可选 SHA256 校验、Move(复制后删源)、
/// 暂停/继续、断点续传(已存在且大小一致则跳过)、失败重试、完整日志。
/// </summary>
public sealed class CopyEngine
{
    private readonly AppSettings _settings;
    private readonly TransferStats _stats;
    private readonly ManualResetEventSlim _pauseGate = new(true);
    private const string LogCat = "Engine";

    public CopyEngine(AppSettings settings, TransferStats stats)
    {
        _settings = settings;
        _stats = stats;
    }

    /// <summary>暂停（所有运行中的工作循环在下一次检查时停下）。非阻塞。</summary>
    public void RequestPause() => _pauseGate.Reset();

    /// <summary>继续。</summary>
    public void RequestResume() => _pauseGate.Set();

    public bool IsPaused => !_pauseGate.IsSet;

    /// <summary>取消暂停门内的等待，配合取消使用。</summary>
    public void ClearPauseOnCancel() => _pauseGate.Set();

    private void WaitIfPaused(CancellationToken ct)
    {
        // 用精准等待：若暂停则阻塞至继续或取消
        if (_pauseGate.IsSet) return;
        _pauseGate.Wait(ct);
    }

    // ======================================================================
    // 入口：自动根据方向路由
    // ======================================================================
    public async Task RunAsync(IReadOnlyList<TransferJobItem> jobs, TransferDirection direction,
        CancellationToken ct)
    {
        _stats.Reset();
        _stats.TotalItems = jobs.Count;
        _stats.TotalBytes = jobs.Sum(j => j.Size);
        _stats.IsRunning = true;
        _stats.StartTime = DateTime.UtcNow;
        _stats.IsCancelled = false;

        AppLog.Info(LogCat, $"启动传输：{jobs.Count} 项，{DeviceInfo.FormatBytes(_stats.TotalBytes)}，方向={direction}");
        var sw = Stopwatch.StartNew();
        try
        {
            switch (direction)
            {
                case TransferDirection.LocalToMtp:
                    await RunLocalToMtpAsync(jobs, ct).ConfigureAwait(false);
                    break;
                case TransferDirection.MtpToLocal:
                    await RunMtpToLocalAsync(jobs, ct).ConfigureAwait(false);
                    break;
                case TransferDirection.MtpToMtp:
                    await RunMtpToMtpAsync(jobs, ct).ConfigureAwait(false);
                    break;
                case TransferDirection.LocalToAdb:
                    await RunLocalToAdbAsync(jobs, ct).ConfigureAwait(false);
                    break;
                case TransferDirection.AdbToLocal:
                    await RunAdbToLocalAsync(jobs, ct).ConfigureAwait(false);
                    break;
                case TransferDirection.AdbToAdb:
                    await RunAdbToAdbAsync(jobs, ct).ConfigureAwait(false);
                    break;
                default:
                    await RunLocalToLocalAsync(jobs, ct).ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            _stats.IsCancelled = true;
            _stats.LastError = "用户取消";
            MarkRemainingSkipped(jobs);
            AppLog.Info(LogCat, "传输被用户取消。");
        }
        catch (Exception ex)
        {
            _stats.IsCancelled = true;
            _stats.LastError = ex.Message;
            MarkRemainingSkipped(jobs);
            AppLog.Error(LogCat, ex, "传输引擎整体异常");
        }
        finally
        {
            _stats.IsRunning = false;
            _stats.EndTime = DateTime.UtcNow;
            _stats.MarkIdle();   // 瞬时速率清零，保留峰值
            _pauseGate.Set();
            sw.Stop();
            AppLog.Info(LogCat,
                $"传输结束：{_stats.DoneItems} 成功 / {_stats.FailedItems} 失败 / {_stats.SkippedItems} 跳过，" +
                $"{DeviceInfo.FormatBytes(_stats.CopiedBytes)}，耗时 {sw.Elapsed.TotalSeconds:0.0}s，" +
                $"峰值 {DeviceInfo.FormatBytes((long)_stats.PeakSpeed)}/s");

            // 自动记录传输历史到数据库
            try
            {
                var db = DatabaseService.Current;
                long tid = db.BeginTransfer(
                    direction: direction.ToString(),
                    device: null,
                    startedAt: _stats.StartTime.ToString("O"),
                    totalItems: _stats.TotalItems,
                    doneItems: _stats.DoneItems,
                    failedItems: _stats.FailedItems,
                    skippedItems: _stats.SkippedItems,
                    totalBytes: _stats.TotalBytes,
                    copiedBytes: _stats.CopiedBytes,
                    peakSpeed: (int)_stats.PeakSpeed,
                    cancelled: _stats.IsCancelled,
                    error: _stats.LastError);
                db.FinishTransfer(tid,
                    finishedAt: _stats.EndTime.ToString("O"),
                    doneItems: _stats.DoneItems,
                    failedItems: _stats.FailedItems,
                    skippedItems: _stats.SkippedItems,
                    copiedBytes: _stats.CopiedBytes,
                    peakSpeed: (int)_stats.PeakSpeed,
                    cancelled: _stats.IsCancelled,
                    error: _stats.LastError);
            }
            catch (Exception dbEx)
            {
                AppLog.Warn(LogCat, $"记录传输历史失败：{dbEx.Message}");
            }
        }
    }

    private void MarkRemainingSkipped(IReadOnlyList<TransferJobItem> jobs)
    {
        // 未完成的文件不做状态翻转（UI 自由基础条目显示），仅记录日志
        AppLog.Warn(LogCat, $"仍有 {_stats.TotalItems - _stats.FinishedItems} 项未完成。");
    }

    // ======================================================================
    // 本地 → 本地
    // ======================================================================
    private async Task RunLocalToLocalAsync(IReadOnlyList<TransferJobItem> jobs, CancellationToken ct)
    {
        int parallelism = Math.Max(1, _settings.Parallelism);

        await Parallel.ForEachAsync(jobs,
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
            async (job, token) =>
            {
                if (token.IsCancellationRequested) return;
                WaitIfPaused(token);
                try
                {
                    await TransferLocalToLocalOneAsync(job, token).ConfigureAwait(false);
                    _stats.AddDone();
                }
                catch (OperationCanceledException) { _stats.AddFailed(); }
                catch (Exception ex)
                {
                    _stats.AddFailed();
                    job.FailOut(ex);
                }
            });
    }

    private async Task TransferLocalToLocalOneAsync(TransferJobItem job, CancellationToken ct)
    {
        string src = job.SourceLocal!;
        string dst = job.TargetLocal!;
        Debug.Assert(!string.IsNullOrEmpty(src) && !string.IsNullOrEmpty(dst));

        string dstDir = Path.GetDirectoryName(dst)!;

        // 移动 + 同盘 → 直接用原生 Move（原子且零拷贝）
        bool nativeMove = _settings.OperationMode == OperationMode.Move &&
                          string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(dst),
                              StringComparison.OrdinalIgnoreCase);

        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(dstDir);

        if (nativeMove)
        {
            if (File.Exists(dst))
            {
                switch (_settings.OverwriteMode)
                {
                    case OverwriteMode.Skip:
                        _stats.AddSkipped();
                        AppLog.Debug(LogCat, $"跳过已存在：{dst}");
                        return;
                    case OverwriteMode.Rename:
                        dst = UniqueLocalPath(dst);
                        break;
                    case OverwriteMode.Overwrite:
                        File.Delete(dst);
                        break;
                }
            }
            File.Move(src, dst);
            AppLog.Debug(LogCat, $"原生移动 {src} → {dst}");
            return;
        }

        // 复制（或跨盘移动）：目标盘可能是 FAT32/exFAT，先做文件名兼容清理
        if (!nativeMove) dst = SanitizeLocalTarget(dst);
        await CopyLocalFileWithResumeAsync(src, dst, ct).ConfigureAwait(false);

        if (_settings.VerifyMode != VerifyMode.None)
        {
            bool ok = await VerifyAsync(src, dst, ct).ConfigureAwait(false);
            if (!ok) throw new IOException("校验失败：文件内容不一致");
        }

        if (_settings.PreserveTimestamps)
        {
            try
            {
                var fi = new FileInfo(src);
                File.SetLastWriteTime(dst, fi.LastWriteTime);
                File.SetCreationTime(dst, fi.CreationTime);
            }
            catch { }
        }

        // 移动 → 复制成功后删除源
        if (_settings.OperationMode == OperationMode.Move)
        {
            try { File.Delete(src); }
            catch (Exception ex) { AppLog.Warn(LogCat, $"删除源失败 {src}：{ex.Message}"); }
        }
    }

    /// <summary>带断点续传的本地复制：目标已存在且大小一致则跳过（视为已完成）。</summary>
    private async Task CopyLocalFileWithResumeAsync(string src, string dst, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 断点续传：已存在且大小一致 → 直接跳过
        if (File.Exists(dst) && new FileInfo(dst).Length == new FileInfo(src).Length)
        {
            AppLog.Debug(LogCat, $"续传跳过（大小一致）：{dst}");
            return;
        }

        WaitIfPaused(ct);
        int bufferSize = Math.Max(64, _settings.BufferSizeKb) * 1024;
        var buffer = new byte[bufferSize];
        long srcLen = new FileInfo(src).Length;

        using var srcStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        using var dstStream = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);

        long remaining = srcStream.Length;
        var lastCopied = 0L;
        var lastTick = Stopwatch.GetTimestamp();

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            WaitIfPaused(ct);

            int n = await srcStream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
            if (n <= 0) break;
            await dstStream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);

            _stats.AddBytes(n);
            remaining -= n;

            var now = Stopwatch.GetTimestamp();
            if (now - lastTick >= Stopwatch.Frequency / 3)
            {
                double dt = (now - lastTick) / (double)Stopwatch.Frequency;
                if (dt > 0) { /* 速度在 UI 层汇总 */ }
                lastCopied += n;
                lastTick = now;
            }
        }

        await dstStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string UniqueLocalPath(string dst)
    {
        string dir = Path.GetDirectoryName(dst)!;
        string name = Path.GetFileNameWithoutExtension(dst);
        string ext = Path.GetExtension(dst);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>把本地目标完整路径的每一段目录 + 文件名做跨文件系统安全化。</summary>
    private static string SanitizeLocalTarget(string fullPath)
    {
        try
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            string rel = fullPath[root.Length..];
            string cleaned = PathCompat.SanitizePath(rel).Replace('/', Path.DirectorySeparatorChar);
            string result = Path.Combine(root, cleaned);
            // 保持绝对路径特性
            if (Path.IsPathRooted(fullPath) && !Path.IsPathRooted(result))
                result = Path.GetPathRoot(fullPath) + result;
            return result;
        }
        catch
        {
            return fullPath;
        }
    }

    // ======================================================================
    // 本地 → MTP（多设备并发：按设备分组，各设备独立 COM 会话）
    // ======================================================================
    private async Task RunLocalToMtpAsync(IReadOnlyList<TransferJobItem> jobs, CancellationToken ct)
    {
        // 多设备：每个设备一个独立 Task（各自在自己的线程/COM 单元打开会话）
        var groups = jobs.GroupBy(j => string.IsNullOrEmpty(j.DeviceId) ? "" : j.DeviceId);

        var tasks = groups
            .Select(grp => Task.Run(() => RunLocalToMtpDeviceAsync(grp.ToList(), grp.Key, ct), ct))
            .ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void RunLocalToMtpDeviceAsync(List<TransferJobItem> jobs, string deviceId, CancellationToken ct)
    {
        using var session = new MtpSession(deviceId);
        try
        {
            session.Open();
        }
        catch (Exception ex)
        {
            MarkAllFailed(jobs, $"无法连接设备 {deviceId}：{ex.Message}");
            AppLog.Error(LogCat, ex, "打开 MTP 设备失败");
            return;
        }

        var dirMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [""] = session.RootObjectId };
        int bufferSize = Math.Max(64, _settings.BufferSizeKb) * 1024;

        foreach (var job in jobs)
        {
            if (ct.IsCancellationRequested) return;
            WaitIfPaused(ct);

            try
            {
                // 跨文件系统 / 跨编码：清理目标相对路径与文件名，保证 MTP(FAT/exFAT) 兼容
                string relPath = PathCompat.SanitizePath(job.TargetMtpParent ?? "");
                string parentId = EnsureDirChain(session, dirMap, relPath);
                string name = PathCompat.Sanitize(job.TargetName);

                // 覆盖策略
                string? existing = session.FindChild(parentId, name);
                if (existing != null)
                {
                    switch (_settings.OverwriteMode)
                    {
                        case OverwriteMode.Skip:
                            _stats.AddSkipped();
                            continue;
                        case OverwriteMode.Rename:
                            name = UniqueMtpName(session, parentId, PathCompat.Sanitize(job.TargetName));
                            break;
                        case OverwriteMode.Overwrite:
                            // 断点续传：对象已存在且大小一致 → 视为完成
                            var sz = session.GetObjectSize(existing);
                            if (_settings.ResumeBroken && sz >= 0 && sz == job.Size)
                            {
                                _stats.AddSkipped();
                                AppLog.Debug(LogCat, $"续传跳过（大小一致）：{name}");
                                continue;
                            }
                            session.TryDeleteObject(existing);
                            break;
                    }
                }

                WriteMtpFileWithRetry(session, job, parentId, name, bufferSize, ct);
                _stats.AddDone();

                // 移动 → 成功后删除本地源
                if (_settings.OperationMode == OperationMode.Move)
                {
                    try { File.Delete(job.SourceLocal!); } catch (Exception ex) { AppLog.Warn(LogCat, $"删除源失败：{ex.Message}"); }
                }
            }
            catch (OperationCanceledException)
            {
                _stats.AddFailed();
                AppLog.Debug(LogCat, $"取消：{job.TargetName}");
            }
            catch (Exception ex)
            {
                _stats.AddFailed();
                _stats.LastError = ex.Message;
                AppLog.Error(LogCat, ex, $"本地→MTP 失败：{job.SourceLocal} → {job.TargetName}");
            }
        }
    }

    private void WriteMtpFileWithRetry(MtpSession session, TransferJobItem job, string parentId, string name,
        int bufferSize, CancellationToken ct)
    {
        _stats.CurrentFileName = job.TargetName;
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            WaitIfPaused(ct);
            try
            {
                session.WriteFile(parentId, name, job.Size, job.SourceLocal!, bufferSize,
                    n => _stats.AddBytes(n), ct);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                attempt++;
                AppLog.Warn(LogCat, $"写入 {name} 失败(第{attempt}次)：{ex.Message}");
                if (attempt > _settings.MaxRetries)
                {
                    AppLog.Error(LogCat, ex, $"重试耗尽：{name}");
                    throw;
                }
                // 清理半成品后重试
                try { session.TryDeleteObject(session.FindChild(parentId, name) ?? ""); } catch { }
                Thread.Sleep(_settings.RetryDelayMs);
            }
        }
    }

    // ======================================================================
    // MTP → 本地（多设备并发：按设备分组，各设备独立 COM 会话）
    // ======================================================================
    private async Task RunMtpToLocalAsync(IReadOnlyList<TransferJobItem> jobs, CancellationToken ct)
    {
        var groups = jobs.GroupBy(j => string.IsNullOrEmpty(j.DeviceId) ? "" : j.DeviceId);
        var tasks = groups
            .Select(grp => Task.Run(() => RunMtpToLocalDeviceAsync(grp.ToList(), grp.Key, ct), ct))
            .ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void RunMtpToLocalDeviceAsync(List<TransferJobItem> jobs, string deviceId, CancellationToken ct)
    {
        using var session = new MtpSession(deviceId);
        try
        {
            session.Open();
        }
        catch (Exception ex)
        {
            MarkAllFailed(jobs, $"无法连接设备 {deviceId}：{ex.Message}");
            AppLog.Error(LogCat, ex, "打开 MTP 设备失败");
            return;
        }

        int bufferSize = Math.Max(64, _settings.BufferSizeKb) * 1024;

        foreach (var job in jobs)
        {
            if (ct.IsCancellationRequested) return;
            WaitIfPaused(ct);
            try
            {
                _stats.CurrentFileName = job.TargetName;
                // 本地目标路径各段清理，防止源文件名含非法字符/尾空格/保留名
                string dst = SanitizeLocalTarget(job.TargetLocal!);
                string dstDir = Path.GetDirectoryName(dst)!;
                if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

                // 断点续传：目标已存在且大小一致
                if (_settings.ResumeBroken && File.Exists(dst) &&
                    new FileInfo(dst).Length == job.Size)
                {
                    _stats.AddSkipped();
                    AppLog.Debug(LogCat, $"续传跳过（大小一致）：{dst}");
                    continue;
                }

                int attempt = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    WaitIfPaused(ct);
                    try
                    {
                        session.ReadFile(job.SourceMtpObjectId!, job.Size, dst, bufferSize,
                            n => _stats.AddBytes(n), ct);
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        attempt++;
                        AppLog.Warn(LogCat, $"读取 {job.TargetName} 失败(第{attempt}次)：{ex.Message}");
                        if (attempt > _settings.MaxRetries)
                        {
                            AppLog.Error(LogCat, ex, $"重试耗尽：{job.TargetName}");
                            throw;
                        }
                        try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                        Thread.Sleep(_settings.RetryDelayMs);
                    }
                }

                // 真实性校验：设备→本机 完成后本地文件必须存在且大小一致，
                // 防止某些设备流被提前截断或目标未落盘仍被当作成功。
                if (job.Size > 0 && (!File.Exists(dst) || new FileInfo(dst).Length != job.Size))
                {
                    throw new IOException($"校验失败：{job.TargetName} 读取后大小不符（期望 {job.Size}）");
                }

                // 移动 → 成功后删除设备对象
                if (_settings.OperationMode == OperationMode.Move)
                {
                    try { session.TryDeleteObject(job.SourceMtpObjectId!); }
                    catch (Exception ex) { AppLog.Warn(LogCat, $"删除设备对象失败：{ex.Message}"); }
                }

                _stats.AddDone();
            }
            catch (OperationCanceledException) { _stats.AddFailed(); }
            catch (Exception ex)
            {
                _stats.AddFailed();
                _stats.LastError = ex.Message;
                AppLog.Error(LogCat, ex, $"MTP→本地 失败：{job.SourceMtpObjectId} → {job.TargetLocal}");
            }
        }
    }

    // ======================================================================
    // MTP → MTP（设备内复制/移动）
    // ======================================================================
    private async Task RunMtpToMtpAsync(IReadOnlyList<TransferJobItem> jobs, CancellationToken ct)
    {
        string deviceId = ResolveJobsDevice(jobs);
        await Task.Run(() =>
        {
            using var session = new MtpSession(deviceId);
            try
            {
                session.Open();
            }
            catch (Exception ex)
            {
                MarkAllFailed(jobs, $"无法连接设备：{ex.Message}");
                AppLog.Error(LogCat, ex, "打开 MTP 设备失败");
                return;
            }

            var groups = jobs.Where(j => !string.IsNullOrEmpty(j.SourceMtpObjectId))
                             .GroupBy(j => j.TargetMtpParent ?? "");
            foreach (var grp in groups)
            {
                if (ct.IsCancellationRequested) return;
                WaitIfPaused(ct);
                try
                {
                    string destParent = session.EnsureFolderById(grp.Key);
                    if (_settings.OperationMode == OperationMode.Move)
                        session.MoveObjects(grp.Select(j => j.SourceMtpObjectId!).ToList(), destParent);
                    else
                        session.CopyObjects(grp.Select(j => j.SourceMtpObjectId!).ToList(), destParent);

                    foreach (var j in grp) _stats.AddDone();
                    AppLog.Info(LogCat, $"设备内操作成功：{grp.Count()} 项 → {grp.Key}");
                }
                catch (Exception ex)
                {
                    foreach (var j in grp) _stats.AddFailed();
                    _stats.LastError = ex.Message;
                    AppLog.Error(LogCat, ex, $"MTP 设备内操作失败");
                }
            }
        }, ct);
    }

    // ======================================================================
    // 本地 → ADB（多设备并发，每设备独立串行 push）
    // ======================================================================
    private async Task RunLocalToAdbAsync(IReadOnlyList<TransferJobItem> jobs, CancellationToken ct)
    {
        var groups = jobs.GroupBy(j => string.IsNullOrEmpty(j.DeviceId) ? "" : j.DeviceId);
        var tasks = groups
            .Select(grp => Task.Run(() => RunLocalToAdbDeviceAsync(grp.ToList(), grp.Key, ct), ct))
            .ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task RunLocalToAdbDeviceAsync(List<TransferJobItem> jobs, string deviceId, CancellationToken ct)
    {
        // 预热：先验证设备连通性（单会话，避免并行任务全部失败）
        try
        {
            using var probe = new AdbSession(deviceId);
            probe.Open();
        }
        catch (Exception ex)
        {
            MarkAllFailed(jobs, $"无法连接 ADB 设备 {deviceId}：{ex.Message}");
            AppLog.Error(LogCat, ex, "打开 ADB 设备失败");
            return;
        }

        int parallelism = Math.Max(1, _settings.Parallelism);
        // 每个并行任务独立 ADB 会话（adb shell/push 都是独立进程，会话间互不干扰）
        await Parallel.ForEachAsync(jobs,
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
            async (job, token) =>
            {
                if (token.IsCancellationRequested) return;
                using var adb = new AdbSession(deviceId);
                try { adb.Open(); }
                catch (Exception ex)
                {
                    _stats.AddFailed();
                    AppLog.Error(LogCat, ex, $"并行任务打开 ADB 失败：{job.TargetName}");
                    return;
                }

                WaitIfPaused(ct);
                try
                {
                    _stats.CurrentFileName = job.TargetName;

                    string parent = AdbCombine(job.TargetAdbParent ?? "");
                    adb.EnsureDir(parent);
                    string target = AdbJoin(parent, SafeAdbName(job.TargetName));

                    if (adb.Exists(target))
                    {
                        switch (_settings.OverwriteMode)
                        {
                            case OverwriteMode.Skip:
                                _stats.AddSkipped();
                                return;
                            case OverwriteMode.Rename:
                                target = UniqueAdbName(adb, parent, SafeAdbName(job.TargetName));
                                break;
                            case OverwriteMode.Overwrite:
                                if (_settings.ResumeBroken && adb.GetFileSize(target) == job.Size)
                                {
                                    _stats.AddSkipped();
                                    AppLog.Debug(LogCat, $"adbd 续传跳过（大小一致）：{target}");
                                    return;
                                }
                                adb.DeleteItem(target);
                                break;
                        }
                    }

                    PushAdbFileWithRetry(adb, job, target, ct);

                    if (job.Size > 0 && adb.GetFileSize(target) != job.Size)
                        throw new IOException($"校验失败：{job.TargetName} push 后大小不符（期望 {job.Size}）");

                    _stats.AddDone();

                    if (_settings.OperationMode == OperationMode.Move)
                    {
                        try { File.Delete(job.SourceLocal!); }
                        catch (Exception ex) { AppLog.Warn(LogCat, $"删除源失败：{ex.Message}"); }
                    }
                }
                catch (OperationCanceledException)
                {
                    _stats.AddFailed();
                    AppLog.Debug(LogCat, $"取消：{job.TargetName}");
                }
                catch (Exception ex)
                {
                    _stats.AddFailed();
                    _stats.LastError = ex.Message;
                    AppLog.Error(LogCat, ex, $"本地→ADB 失败：{job.SourceLocal} → {job.TargetName}");
                }
                await Task.CompletedTask;
            }).ConfigureAwait(false);
    }

    private void PushAdbFileWithRetry(AdbSession adb, TransferJobItem job, string target, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            WaitIfPaused(ct);
            try
            {
                adb.Push(job.SourceLocal!, target, job.Size, n => _stats.AddBytes(n), ct);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                attempt++;
                AppLog.Warn(LogCat, $"push {job.TargetName} 失败(第{attempt}次)：{ex.Message}");
                if (attempt > _settings.MaxRetries)
                {
                    AppLog.Error(LogCat, ex, $"重试耗尽：{job.TargetName}");
                    throw;
                }
                // 清理设备上半成品后重试
                try { adb.DeleteItem(target); } catch { }
                Thread.Sleep(_settings.RetryDelayMs);
            }
        }
    }

    // ======================================================================
    // ADB → 本地（多设备并发）
    // ======================================================================
    private async Task RunAdbToLocalAsync(IReadOnlyList<TransferJobItem> jobs, CancellationToken ct)
    {
        var groups = jobs.GroupBy(j => string.IsNullOrEmpty(j.DeviceId) ? "" : j.DeviceId);
        var tasks = groups
            .Select(grp => Task.Run(() => RunAdbToLocalDeviceAsync(grp.ToList(), grp.Key, ct), ct))
            .ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void RunAdbToLocalDeviceAsync(List<TransferJobItem> jobs, string deviceId, CancellationToken ct)
    {
        using var adb = new AdbSession(deviceId);
        try { adb.Open(); }
        catch (Exception ex)
        {
            MarkAllFailed(jobs, $"无法连接 ADB 设备 {deviceId}：{ex.Message}");
            AppLog.Error(LogCat, ex, "打开 ADB 设备失败");
            return;
        }

        foreach (var job in jobs)
        {
            if (ct.IsCancellationRequested) return;
            WaitIfPaused(ct);
            try
            {
                _stats.CurrentFileName = job.TargetName;
                string dst = SanitizeLocalTarget(job.TargetLocal!);
                string dstDir = Path.GetDirectoryName(dst)!;
                if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

                if (string.IsNullOrEmpty(job.SourceAdbPath)) throw new IOException("ADB 源路径为空");

                // 断点续传：本地已存在且大小一致
                if (_settings.ResumeBroken && File.Exists(dst) && new FileInfo(dst).Length == job.Size)
                {
                    _stats.AddSkipped();
                    AppLog.Debug(LogCat, $"续传跳过（大小一致）：{dst}");
                    continue;
                }

                PullAdbFileWithRetry(adb, job, dst, ct);

                // 真实性校验
                if (job.Size > 0 && (!File.Exists(dst) || new FileInfo(dst).Length != job.Size))
                    throw new IOException($"校验失败：{job.TargetName} pull 后大小不符（期望 {job.Size}）");

                _stats.AddDone();

                // 移动 → 成功后删除设备源
                if (_settings.OperationMode == OperationMode.Move)
                {
                    try { adb.DeleteItem(job.SourceAdbPath); }
                    catch (Exception ex) { AppLog.Warn(LogCat, $"删除设备源失败：{ex.Message}"); }
                }
            }
            catch (OperationCanceledException) { _stats.AddFailed(); }
            catch (Exception ex)
            {
                _stats.AddFailed();
                _stats.LastError = ex.Message;
                AppLog.Error(LogCat, ex, $"ADB→本地 失败：{job.SourceAdbPath} → {job.TargetLocal}");
            }
        }
    }

    private void PullAdbFileWithRetry(AdbSession adb, TransferJobItem job, string dst, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            WaitIfPaused(ct);
            try
            {
                adb.Pull(job.SourceAdbPath!, dst, job.Size, n => _stats.AddBytes(n), ct);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                attempt++;
                AppLog.Warn(LogCat, $"pull {job.TargetName} 失败(第{attempt}次)：{ex.Message}");
                if (attempt > _settings.MaxRetries)
                {
                    AppLog.Error(LogCat, ex, $"重试耗尽：{job.TargetName}");
                    throw;
                }
                try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                Thread.Sleep(_settings.RetryDelayMs);
            }
        }
    }

    // ======================================================================
    // ADB 设备内 复制/移动
    // ======================================================================
    private async Task RunAdbToAdbAsync(IReadOnlyList<TransferJobItem> jobs, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            string deviceId = ResolveJobsDevice(jobs);
            using var adb = new AdbSession(deviceId);
            try { adb.Open(); }
            catch (Exception ex)
            {
                MarkAllFailed(jobs, $"无法连接 ADB 设备：{ex.Message}");
                AppLog.Error(LogCat, ex, "打开 ADB 设备失败");
                return;
            }

            foreach (var job in jobs)
            {
                if (ct.IsCancellationRequested) return;
                WaitIfPaused(ct);
                try
                {
                    if (string.IsNullOrEmpty(job.SourceAdbPath)) continue;
                    string parent = AdbCombine(job.TargetAdbParent ?? "");
                    adb.EnsureDir(parent);
                    string dst = AdbJoin(parent, SafeAdbName(job.TargetName));

                    // 覆盖策略
                    if (adb.Exists(dst) && dst != job.SourceAdbPath)
                    {
                        switch (_settings.OverwriteMode)
                        {
                            case OverwriteMode.Skip:
                                _stats.AddSkipped();
                                continue;
                            case OverwriteMode.Rename:
                                dst = UniqueAdbName(adb, parent, SafeAdbName(job.TargetName));
                                break;
                            case OverwriteMode.Overwrite:
                                adb.DeleteItem(dst);
                                break;
                        }
                    }

                    if (dst == job.SourceAdbPath)
                    {
                        _stats.AddSkipped(); // 源==目标（目录内同名）→ 跳过
                        continue;
                    }

                    if (_settings.OperationMode == OperationMode.Move)
                        adb.MoveItem(job.SourceAdbPath, parent);
                    else
                        adb.CopyItem(job.SourceAdbPath, dst);

                    _stats.AddDone();
                    AppLog.Debug(LogCat, $"设备内操作成功：{job.SourceAdbPath} → {dst}");
                }
                catch (Exception ex)
                {
                    _stats.AddFailed();
                    _stats.LastError = ex.Message;
                    AppLog.Error(LogCat, ex, $"ADB 设备内操作失败：{job.SourceAdbPath}");
                }
            }
        }, ct);
    }

    private static string AdbCombine(string parent)
    {
        if (string.IsNullOrWhiteSpace(parent)) return "";
        return parent.Replace('\\', '/');
    }

    private static string AdbJoin(string parent, string name)
    {
        if (string.IsNullOrEmpty(parent)) return "/" + name.TrimStart('/');
        return parent.TrimEnd('/') + "/" + name.TrimStart('/');
    }

    /// <summary>ADB/Linux 文件名清理：仅去除路径分隔与 NUL，保留全 Unicode。</summary>
    private static string SafeAdbName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "未命名";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c == '/' || c == '\\' || c == '\0') sb.Append('_');
            else sb.Append(c);
        }
        return sb.Length == 0 ? "未命名" : sb.ToString();
    }

    private static string UniqueAdbName(AdbSession adb, string parent, string fileName)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = $"{name} ({i}){ext}";
            if (!adb.Exists(AdbJoin(parent, candidate))) return candidate;
        }
        return fileName;
    }

    // ======================================================================
    // 辅助
    // ======================================================================
    private static string ResolveJobsDevice(IReadOnlyList<TransferJobItem> jobs)
    {
        for (int i = 0; i < jobs.Count; i++)
            if (!string.IsNullOrEmpty(jobs[i].DeviceId)) return jobs[i].DeviceId!;
        return "";
    }

    private void MarkAllFailed(IReadOnlyList<TransferJobItem> jobs, string reason)
    {
        foreach (var j in jobs) { _stats.AddFailed(); }
        _stats.LastError = reason;
    }

    private static string EnsureDirChain(MtpSession session, Dictionary<string, string> dirMap, string dir)
    {
        dir = dir.Replace('\\', '/').Trim('/');
        if (dirMap.TryGetValue(dir, out var cached)) return cached;
        string parentDir = Path.GetDirectoryName(dir.Replace('/', Path.DirectorySeparatorChar)) ?? "";
        parentDir = parentDir.Replace('\\', '/').Trim('/');
        string parentId = EnsureDirChain(session, dirMap, parentDir);
        string seg = Path.GetFileName(dir) ?? dir;
        string id = session.EnsureFolder(parentId, seg);
        dirMap[dir] = id;
        return id;
    }

    private static string UniqueMtpName(MtpSession session, string parentId, string fileName)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; ; i++)
        {
            string candidate = $"{name} ({i}){ext}";
            if (session.FindChild(parentId, candidate) == null) return candidate;
        }
    }

    private async Task<bool> VerifyAsync(string src, string dst, CancellationToken ct)
    {
        try
        {
            switch (_settings.VerifyMode)
            {
                case VerifyMode.None: return true;
                case VerifyMode.Size: return new FileInfo(src).Length == new FileInfo(dst).Length;
                case VerifyMode.Sha256:
                    using (var sha = SHA256.Create())
                    {
                        byte[] h1, h2;
                        await using (var s1 = File.OpenRead(src)) h1 = await sha.ComputeHashAsync(s1, ct).ConfigureAwait(false);
                        await using (var s2 = File.OpenRead(dst)) h2 = await sha.ComputeHashAsync(s2, ct).ConfigureAwait(false);
                        return CryptographicOperations.FixedTimeEquals(h1, h2);
                    }
                default: return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }
}

/// <summary>对 job 的错误落日志的扩展方法。</summary>
public static class TransferJobExtensions
{
    public static void FailOut(this TransferJobItem job, Exception ex)
        => AppLog.Error("Engine", ex, $"传输失败：{job.SourceLocal ?? job.SourceMtpObjectId} → {job.TargetName}");
}