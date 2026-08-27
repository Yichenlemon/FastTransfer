using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Providers;

namespace FastTransfer.Services;

/// <summary>
/// 可靠传输引擎（§3.2）：输入 TransferTask，输出进度/状态事件。卡死防线四件套：
///  a) 全程异步不阻塞调用方（Task.Run 后台执行）
///  b) 看门狗 Timer——距上次进度超过阈值 → 取消
///  c) 分块循环逐块检查取消（ChunkPump + 各 Provider 流）
///  d) 写 .part + 记录偏移断点续传
/// 另含限速(ThrottleBps)、重试退避(RetryCount)、传输后校验(EnableVerify)、移动(本地快移/跨区复制+删)、
/// 按方向+通道选择 Provider 组合、完成后 AddTransferHistory 落库。多任务经 StartAsync 并存，任务间相互独立。
/// </summary>
public sealed class TransferEngine
{
    public static readonly TransferEngine Current = new();
    public event Action<TransferTask>? ProgressChanged;
    public event Action<TransferTask>? TaskStatusChanged;

    private enum CancelKind { None, Paused, Canceled }
    private sealed class RunCtx
    {
        public CancellationTokenSource Cts = new();
        public volatile CancelKind Kind = CancelKind.None;
        public Task? Run;
    }
    private sealed class SpeedMeter
    {
        private DateTime _last = DateTime.UtcNow;
        private long _lastBytes;
        public double Peak { get; private set; }
        public double Update(long totalBytes)
        {
            var now = DateTime.UtcNow;
            var dt = (now - _last).TotalSeconds;
            if (dt < 0.3) return 0;
            double s = (double)(totalBytes - _lastBytes) / (dt <= 0 ? 1e-9 : dt);
            _last = now; _lastBytes = totalBytes;
            if (s > Peak) Peak = s;
            return s;
        }
    }

    private readonly ConcurrentDictionary<string, RunCtx> _runs = new();
    private readonly ConcurrentDictionary<string, IDisposable> _watchdogs = new();

    /// <summary>启动/继续/重试一个任务。调用方 await 等待其结束。</summary>
    public Task<TransferTask> StartAsync(TransferTask task)
    {
        var ctx = new RunCtx();
        ctx.Run = Task.Run(() => RunAsync(task, ctx));
        _runs[task.Id] = ctx;
        task.Status = TransferStatus.Running;
        task.Error = null;
        task.StartedAt = task.StartedAt == default ? DateTime.Now : task.StartedAt;
        task.LastProgressAt = DateTime.Now;
        OnStatus(task);
        StartWatchdog(task, ctx);
        return ctx.Run.ContinueWith(prev =>
        {
            _runs.TryRemove(task.Id, out _);
            if (_watchdogs.TryRemove(task.Id, out var w)) w.Dispose();
            OnStatus(task);
            return task;
        }, TaskScheduler.Default);
    }

    public void Pause(string taskId)
    {
        if (_runs.TryGetValue(taskId, out var r)) { r.Kind = CancelKind.Paused; r.Cts.Cancel(); }
    }

    public void Cancel(string taskId)
    {
        if (_runs.TryGetValue(taskId, out var r)) { r.Kind = CancelKind.Canceled; r.Cts.Cancel(); }
    }

    public bool IsRunning(string taskId) => _runs.ContainsKey(taskId);

    private void StartWatchdog(TransferTask t, RunCtx ctx)
    {
        var threshold = TimeSpan.FromSeconds(Math.Max(1, AppSettings.Current.WatchdogTimeoutSec));
        var timer = new Timer(_ =>
        {
            if (t.Status != TransferStatus.Running) return;
            if (DateTime.Now - t.LastProgressAt > threshold)
            {
                AppLog.Warn("Transfer", $"看门狗判定任务停滞超过 {threshold.TotalSeconds:0}s，取消 {t.Id}");
                ctx.Cts.Cancel();
            }
        }, null, 1000, 1000);
        _watchdogs[t.Id] = timer;
    }

    private async Task RunAsync(TransferTask task, RunCtx ctx)
    {
        var ct = ctx.Cts.Token;
        try
        {
            var (srcT, dstT) = ResolveChannels(task);
            var src = ProviderFactory.For(srcT);
            var dst = ProviderFactory.For(dstT);
            task.Provider = $"{srcT}:{dstT}";

            var (sourceIsDir, _) = await src.GetInfoAsync(task.Source, ct).ConfigureAwait(false);
            task.SourceIsDir = sourceIsDir;

            // 先建立目标根目录（目录传输建目录本身；文件传输其父目录由 Provider 兜底）。
            await dst.CreateDirectoryAsync(task.Target, ct).ConfigureAwait(false);

            var items = new List<Item>();
            long total = await CollectAsync(src, dst, task.Source, task.Target, sourceIsDir, ct, items)
                .ConfigureAwait(false);
            task.TotalBytes = total;
            task.FileCount = items.Count;
            OnProgress(task);

            bool move = task.Operation == TransferOperation.Move;

            // 本地⇄本地 移动：快路径（同卷 Move / 异卷由 LocalProvider 回退复制+删除）。
            if (move && src is LocalProvider lp && dst is LocalProvider)
            {
                await lp.MoveAsync(task.Source, task.Target, ct).ConfigureAwait(false);
                task.TransferredBytes = total;
                task.FileCount = items.Count;
                task.Status = TransferStatus.Completed;
                OnProgress(task);
                return;
            }

            var failures = new List<string>();
            long doneBytes = 0;
            var meter = new SpeedMeter();
            var progress = new Progress<TransferProgressMessage>(m =>
                OnChunk(task, meter, m.Bytes));

            foreach (var it in items)
            {
                ct.ThrowIfCancellationRequested();
                int attempt = 0;
                bool ok = false;
                while (!ok)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (it.IsDir)
                        {
                            await dst.CreateDirectoryAsync(it.Tgt, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            long resume = 0;
                            if (task.Operation == TransferOperation.Copy && AppSettings.Current.EnableResume)
                                resume = await dst.GetResumeOffsetAsync(it.Tgt, ct).ConfigureAwait(false);

                            if (resume >= it.Size)
                            {
                                doneBytes += it.Size; task.FileCount++; task.TransferredBytes = doneBytes; OnProgress(task);
                            }
                            else
                            {
                                using Stream srcStream = await src.OpenReadAsync(it.Src, resume, ct).ConfigureAwait(false);
                                await dst.WriteFromStreamAsync(it.Tgt, srcStream, it.Size, progress, ct).ConfigureAwait(false);
                                if (AppSettings.Current.EnableVerify)
                                {
                                    var (_, got) = await dst.GetInfoAsync(it.Tgt, ct).ConfigureAwait(false);
                                    if (got != it.Size)
                                        throw new IOException($"传输后大小校验失败: 期望 {it.Size} 实际 {got} ({it.Src})");
                                }
                                doneBytes += it.Size - resume;
                                task.FileCount++;
                                task.TransferredBytes = doneBytes;
                                task.CurrentFileBytes = 0;
                                task.CurrentFileTotal = 0;
                                OnProgress(task);
                            }
                        }
                        ok = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (attempt < AppSettings.Current.RetryCount)
                    {
                        attempt++;
                        AppLog.Warn("Transfer", $"传输项重试[{attempt}]{it.Src}: {ex.Message}");
                        await Task.Delay(RetryBackoff(attempt), ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{it.Src}: {ex.Message}");
                        break;
                    }
                }
            }

            if (failures.Count > 0)
            {
                task.Status = TransferStatus.Failed;
                task.Error = string.Join("; ", failures.Take(4));
                AppLog.Error("Transfer", $"传输部分失败 {failures.Count} 项");
            }
            else
            {
                // 跨通道移动：复制成功后删除源。
                if (move)
                {
                    try { await src.DeleteAsync(task.Source, sourceIsDir, ct).ConfigureAwait(false); }
                    catch (Exception ex) { AppLog.Warn("Transfer", $"移动后删除源失败: {ex.Message}"); }
                }
                task.Status = TransferStatus.Completed;
            }
        }
        catch (OperationCanceledException)
        {
            var kind = _runs.TryGetValue(task.Id, out var r) ? r.Kind : CancelKind.None;
            task.Status = kind switch
            {
                CancelKind.Paused => TransferStatus.Paused,
                CancelKind.Canceled => TransferStatus.Canceled,
                _ => TransferStatus.Failed
            };
            if (kind == CancelKind.None) task.Error = "看门狗判定传输停滞，已中止。";
        }
        catch (Exception ex)
        {
            task.Status = TransferStatus.Failed;
            task.Error = ex.Message;
            AppLog.Error("Transfer", ex, $"传输失败 {task.Source} → {task.Target}");
        }
        finally
        {
            if (task.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Canceled)
                AddHistory(task);
        }
    }

    private static int RetryBackoff(int attempt)
    {
        int ms = 500 << (attempt - 1); // 500,1000,2000...
        return Math.Min(ms, 10000);
    }

    private static (DeviceTransport Src, DeviceTransport Dst) ResolveChannels(TransferTask t)
    {
        var (s, g) = (DefaultSource(t), DefaultTarget(t));
        if (!string.IsNullOrWhiteSpace(t.Provider) && t.Provider.Contains(':'))
        {
            var p = t.Provider.Split(':');
            if (p.Length >= 2)
            {
                if (Enum.TryParse(p[0], true, out DeviceTransport s0)) s = s0;
                if (Enum.TryParse(p[1], true, out DeviceTransport g0)) g = g0;
            }
        }
        return (s, g);
    }

    private static DeviceTransport DefaultSource(TransferTask t) => t.Direction is TransferDirection.LocalToLocal or TransferDirection.LocalToDevice
        ? DeviceTransport.Local : DeviceTransport.Adb;

    private static DeviceTransport DefaultTarget(TransferTask t) => t.Direction switch
    {
        TransferDirection.LocalToLocal => DeviceTransport.Local,
        TransferDirection.LocalToDevice => DeviceTransport.Adb,
        TransferDirection.DeviceToLocal => DeviceTransport.Local,
        _ => DeviceTransport.Adb
    };

    private readonly struct Item
    {
        public readonly string Src;
        public readonly string Tgt;
        public readonly bool IsDir;
        public readonly long Size;
        public Item(string src, string tgt, bool isDir, long size) { Src = src; Tgt = tgt; IsDir = isDir; Size = size; }
    }

    /// <summary>递归收集待传输条目，返回本子树的字节总数。</summary>
    private async Task<long> CollectAsync(ITransferProvider src, ITransferProvider dst,
        string srcPath, string tgtPath, bool isDir, CancellationToken ct,
        List<Item> items)
    {
        ct.ThrowIfCancellationRequested();
        if (!isDir)
        {
            var (_, size) = await src.GetInfoAsync(srcPath, ct).ConfigureAwait(false);
            items.Add(new Item(srcPath, tgtPath, false, size));
            return size;
        }

        await dst.CreateDirectoryAsync(tgtPath, ct).ConfigureAwait(false);
        long total = 0;
        var entries = await src.ListDirectoryAsync(srcPath, ct).ConfigureAwait(false);
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            var childSrc = JoinSrc(srcPath, e.Name);
            var childTgt = JoinTgt(tgtPath, e.Name);
            if (e.IsDirectory)
            {
                items.Add(new Item(childSrc, childTgt, true, 0));
                total += await CollectAsync(src, dst, childSrc, childTgt, true, ct, items).ConfigureAwait(false);
            }
            else
            {
                total += e.SizeBytes;
                items.Add(new Item(childSrc, childTgt, false, e.SizeBytes));
            }
        }
        return total;
    }

    private static string JoinSrc(string parent, string name)
        => parent.EndsWith('/') || parent.EndsWith('\\') ? parent + name : parent + System.IO.Path.DirectorySeparatorChar + name;

    private static string JoinTgt(string parent, string name)
        => parent.EndsWith('/') || parent.EndsWith('\\') ? parent + name : parent + System.IO.Path.DirectorySeparatorChar + name;

    private void OnChunk(TransferTask t, SpeedMeter meter, long bytes)
    {
        t.TransferredBytes += bytes;
        t.CurrentFileBytes += bytes;
        t.LastProgressAt = DateTime.Now;
        t.SpeedBps = meter.Update(t.TransferredBytes);
        t.PeakSpeedBps = Math.Max(t.PeakSpeedBps, t.SpeedBps);
        ProgressChanged?.Invoke(t);
    }

    private void OnProgress(TransferTask t)
    {
        t.LastProgressAt = DateTime.Now;
        ProgressChanged?.Invoke(t);
    }

    private void OnStatus(TransferTask t) => TaskStatusChanged?.Invoke(t);

    private void AddHistory(TransferTask t)
    {
        try
        {
            var dur = (long)((DateTime.Now - t.StartedAt).TotalMilliseconds);
            var status = t.Status.ToString();
            DatabaseService.Current.AddTransferHistory(
                deviceId: t.Provider ?? string.Empty,
                source: t.Source, target: t.Target,
                status: status, bytes: t.TransferredBytes, count: t.FileCount,
                startedAt: t.StartedAt, durationMs: dur, workflowId: null);
        }
        catch (Exception ex) { AppLog.Error("Transfer", ex, "写入传输历史失败"); }
    }
}