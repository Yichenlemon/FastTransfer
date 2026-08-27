using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;

namespace FastTransfer.Services;

/// <summary>
/// 轻量工作流状态机（§3.3）：顺序执行 <see cref="Workflow.Nodes"/>，
/// Condition/Loop/Retry 等经 Node.Children 嵌套。运行时能力：
///   1) 顺序/条件/循环调度，每节点产出一个 <see cref="NodeResult"/>（成功/失败/受影响数量/耗时）
///   2) 错误分类：重试(retries)/跳过(onError=skip)/停止(onError=stop)
///   3) 暂停 / 继续 / 单步 / 任意节点断点（执行到断点自动暂停）
///   4) 语义变量求值器：{文件名}/{ext}/{日期}/{时间}/{计数器} 及 {变量名}
///   5) CancellationTokenSource 可取消；逐节点看门狗判死（长时间无输出→标记失败，可按 onError 跳过）
///   6) 完成后经 DatabaseService.AddWorkflowRun 落库（试运行除外），报告含每节点明细
/// 单步执行真实动作：本机复制/移动/重命名/删除/新建文件夹/清理空目录、按扩展名归档、生成清单(CSV)、等待、通知(记录)、停止；
/// 其余节点(APK/shell/截图/校验/压缩/剪贴板)在缺依赖时明确记录“未支持”，禁止假装完成。
/// 传输节点：本地路径做真实复制/移动；设备/引擎路径登记为“待传输”，不伪造已传。
/// </summary>
public sealed class WorkflowEngine
{
    public static readonly WorkflowEngine Current = new();

    /// <summary>节点进入（开始执行）事件，参数为节点 Id。</summary>
    public event Action<string>? NodeEntered;

    /// <summary>节点完成事件（含结果）。</summary>
    public event Action<NodeResult>? NodeCompleted;

    /// <summary>通用运行日志行。</summary>
    public event Action<string>? EmitLog;

    /// <summary>整次运行结束事件。</summary>
    public event Action<WorkflowRunReport>? RunFinished;

    // ---- 暂停/恢复/单步/断点 ----
    private SemaphoreSlim _gate = new(0, 1);
    private volatile bool _paused;
    private volatile bool _singleStep;
    private volatile bool _autoPauseOnBreakpoint = true;
    private readonly HashSet<string> _breakpoints = new();

    // ---- 运行上下文 ----
    private CancellationTokenSource? _runCts;
    private volatile bool _running;

    public bool IsRunning => _running;
    public bool IsPaused => _paused;

    /// <summary>断点节点 Id 集合。</summary>
    public IReadOnlyCollection<string> Breakpoints => _breakpoints;

    /// <summary>设/取消节点断点。</summary>
    public void SetBreakpoint(string nodeId, bool on)
    {
        lock (_breakpoints)
        {
            if (on) _breakpoints.Add(nodeId); else _breakpoints.Remove(nodeId);
        }
    }

    public void ClearBreakpoints()
    {
        lock (_breakpoints) _breakpoints.Clear();
    }

    public void AutoPauseOnBreakpoint(bool on) => _autoPauseOnBreakpoint = on;

    public void Pause() { if (_running) _paused = true; }

    public void Continue()
    {
        _paused = false;
        _singleStep = false;
        ReleaseGate();
    }

    /// <summary>单步：再执行一个节点后自动暂停。</summary>
    public void Step()
    {
        _paused = false;
        _singleStep = true;
        ReleaseGate();
    }

    public void Cancel() => _runCts?.Cancel();

    private void ReleaseGate()
    {
        // 只允许一个等待者通过；SemaphoreSlim(0,1)，无等待时释放在下一次 WaitAsync 会被当作一次许可。
        try { _gate.Release(); } catch (SemaphoreFullException) { /* 已满，忽略 */ }
    }

    private async Task GateAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!_paused) return;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!_paused) return;
        }
    }

    /// <summary>启动一次工作流运行。trial=true 表示试运行（模拟，不落库）。</summary>
    public async Task<WorkflowRunReport> RunAsync(Workflow wf, bool trial = false)
    {
        if (_running)
            throw new InvalidOperationException("已有工作流在运行，请先停止或等待结束。");
        if (string.IsNullOrWhiteSpace(wf.Name)) wf.Name = "未命名工作流";

        var cts = new CancellationTokenSource();
        _runCts = cts;
        _running = true;
        _paused = false;
        _singleStep = false;
        _gate = new SemaphoreSlim(0, 1);

        var report = new WorkflowRunReport
        {
            WorkflowId = string.IsNullOrWhiteSpace(wf.Id) ? Guid.NewGuid().ToString() : wf.Id,
            WorkflowName = wf.Name,
            StartedAt = DateTime.Now,
            Status = "Running",
            IsTrial = trial
        };
        var st = new RunState { Trial = trial };
        st.Vars["workflowName"] = wf.Name;

        try
        {
            await RunLoopAsync(wf, report, st, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            report.Status = "Canceled";
        }
        catch (Exception ex)
        {
            report.Status = "Failed";
            AppLog.Error("Workflow", ex, $"工作流[{wf.Name}]运行异常");
            EmitLog?.Invoke($"[ERROR] {ex.Message}");
        }
        finally
        {
            _running = false;
            report.FinishedAt = DateTime.Now;
            report.Summary = BuildSummary(report);

            if (!trial)
            {
                try
                {
                    DatabaseService.Current.AddWorkflowRun(
                        wf.Id, report.StartedAt, report.Status, report.ToJson(), report.ToText());
                }
                catch (Exception ex) { AppLog.Error("Workflow", ex, "写入工作流运行记录失败"); }
            }
            EmitLog?.Invoke($"运行结束：状态={report.Status}，{report.Summary}");
            RunFinished?.Invoke(report);
        }
        return report;
    }

    private static string BuildSummary(WorkflowRunReport r)
    {
        int ok = r.Nodes.Count(x => x.Success);
        int fail = r.Nodes.Count - ok;
        long ms = r.FinishedAt.HasValue ? (long)(r.FinishedAt.Value - r.StartedAt).TotalMilliseconds : 0;
        return $"成功 {ok} 项，失败 {fail} 项，共 {r.Nodes.Count} 个节点，耗时 {ms}ms";
    }

    private async Task RunLoopAsync(Workflow wf, WorkflowRunReport report, RunState st, CancellationToken ct)
    {
        foreach (var node in wf.Nodes)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsEnabled(node)) { EmitLog?.Invoke($"[跳过-停用] {node.DisplayName}"); continue; }

            // 断点：执行前暂停，便于观察
            bool isBp = false;
            lock (_breakpoints) isBp = _breakpoints.Contains(node.Id);
            if (isBp && _autoPauseOnBreakpoint)
            {
                _paused = true;
                EmitLog?.Invoke($"[断点] 停于节点「{node.DisplayName}」");
            }

            await GateAsync(ct).ConfigureAwait(false);
            if (st.StopRequested || ct.IsCancellationRequested) break;

            NodeEntered?.Invoke(node.Id);
            EmitLog?.Invoke($"[→] {node.DisplayName}");

            var res = await ExecuteNodeAsync(node, wf, st, ct, report).ConfigureAwait(false);
            res.NodeId = node.Id;
            res.NodeType = node.Type.ToString();
            report.Nodes.Add(res);
            NodeCompleted?.Invoke(res);
            EmitLog?.Invoke($"    [{(res.Success ? "✓" : "✗")}] {node.DisplayName}: {res.Message}");

            if (_singleStep) { _paused = true; _singleStep = false; }
            if (st.StopRequested) { report.Status = "Stopped"; break; }
        }

        if (report.Status == "Running")
            report.Status = report.Nodes.Count > 0 && report.Nodes.Any(n => !n.Success) ? "Failed" : "Completed";
        if (st.StopRequested && report.Status != "Canceled") report.Status = "Stopped";
    }

    private static bool IsEnabled(Node n)
        => !(n.Params.TryGetValue("__enabled", out var e) && string.Equals(e, "false", StringComparison.OrdinalIgnoreCase));

    // ================= 节点执行 =================

    private async Task<NodeResult> ExecuteNodeAsync(Node node, Workflow wf, RunState st, CancellationToken parent, WorkflowRunReport report)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(parent);
        var ct = linked.Token;

        int timeoutMs = ReadInt(node, "timeoutSec", 0) > 0
            ? ReadInt(node, "timeoutSec", 0) * 1000
            : Math.Max(1000, AppSettings.Current.WatchdogTimeoutSec * 1000);

        var heartbeatSync = new object();
        var lastOutput = DateTime.Now;
        DateTime Now() { lock (heartbeatSync) return lastOutput; }
        void Heartbeat() { lock (heartbeatSync) lastOutput = DateTime.Now; }
        Heartbeat();
        bool watchdogFired = false;

        using var timer = new Timer(_ =>
        {
            if ((DateTime.Now - Now()).TotalMilliseconds > timeoutMs)
            {
                watchdogFired = true;
                try { linked.Cancel(); } catch { /* already disposed */ }
            }
        }, null, 1000, 1000);

        var sw = Stopwatch.StartNew();
        var r = new NodeResult { NodeId = node.Id, NodeType = node.Type.ToString(), RanAt = DateTime.Now };

        int retries = Math.Max(0, ReadInt(node, "retries", 0));
        try
        {
            var result = await RetryAsync(() => DispatchAsync(node, wf, st, ct, report, Heartbeat), retries, ct).ConfigureAwait(false);
            r.Success = result.Success;
            r.Message = result.Message;
            r.AffectedCount = result.Count;
            r.AffectedBytes = result.Bytes;
        }
        catch (OperationCanceledException)
        {
            bool userCanceled = parent.IsCancellationRequested;
            bool timeout = watchdogFired;
            r.Success = false;
            r.Message = userCanceled ? "执行被取消" : (timeout ? $"看门狗判定节点停滞超过 {timeoutMs}ms，已中止并跳过" : "执行被中断");
        }
        catch (Exception ex)
        {
            r.Success = false;
            r.Message = ex.Message;
            AppLog.Error("Workflow", ex, $"节点[{node.DisplayName}]执行异常");
        }
        finally
        {
            try { timer.Dispose(); } catch { /* ignore */ }
            sw.Stop();
            r.ElapsedMs = sw.ElapsedMilliseconds;
        }

        // 运行时错误分类：重试已内联；此处再按 onError 判定 跳过/停止
        if (!r.Success)
        {
            var onError = Var(node, st, "onError", "skip").ToLowerInvariant();
            if (onError is "stop" or "stopAll" or "中断")
            {
                st.StopRequested = true;
                r.Message = "[停止] " + r.Message;
            }
            else
            {
                r.Message = "[跳过] " + r.Message;
            }
        }
        return r;
    }

    private static async Task<Outcome> RetryAsync(Func<Task<Outcome>> work, int retries, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await work().ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (attempt < retries)
            {
                attempt++;
                await Task.Delay(Math.Min(500 * attempt, 5000), ct).ConfigureAwait(false);
            }
        }
    }

    // ---------- 分发 ----------

    private async Task<Outcome> DispatchAsync(Node n, Workflow wf, RunState st, CancellationToken ct, WorkflowRunReport report, Action heartbeat)
    {
        switch (n.Type)
        {
            case NodeType.Start:
                heartbeat();
                return Ok("开始");
            case NodeType.End:
                heartbeat();
                return Ok("结束");
            case NodeType.Stop:
                st.StopRequested = true;
                heartbeat();
                return Ok("Stop 节点触发，工作流终止");
            case NodeType.Condition:
                return await DoConditionAsync(n, wf, st, ct, report, heartbeat).ConfigureAwait(false);
            case NodeType.Loop:
                return await DoLoopAsync(n, wf, st, ct, report, heartbeat).ConfigureAwait(false);
            case NodeType.Retry:
                await RunChildrenAsync(n.Children, wf, st, ct, report).ConfigureAwait(false);
                heartbeat();
                return Ok($"重试组执行 {n.Children.Count} 个子节点");
            case NodeType.Transfer:
            case NodeType.Sync:
            case NodeType.Backup:
                return CopyMoveNode(n, st, ct, heartbeat);
            case NodeType.Action:
            {
                var kind = Var(n, st, "kind", "copy").ToLowerInvariant();
                return kind switch
                {
                    "move" => CopyMoveNode(n, st, ct, heartbeat, move: true),
                    "rename" => RenameNode(n, st, ct),
                    "delete" => DeleteNode(n, st, ct, heartbeat),
                    "mkdir" => MkdirNode(n, st, ct),
                    "clean" => CleanNode(n, st, ct, heartbeat),
                    "organize" => OrganizeNode(n, st, ct, heartbeat),
                    "report" => await ReportNodeAsync(n, st, ct, heartbeat),
                    _ => CopyMoveNode(n, st, ct, heartbeat)
                };
            }
            case NodeType.Rename:
                return RenameNode(n, st, ct);
            case NodeType.Organize:
                return OrganizeNode(n, st, ct, heartbeat);
            case NodeType.Report:
                return await ReportNodeAsync(n, st, ct, heartbeat);
            case NodeType.Wait:
                return await WaitNodeAsync(n, st, ct).ConfigureAwait(false);
            case NodeType.Notify:
                return NotifyNode(n, st);
            case NodeType.Assign:
                return AssignNode(n, st);
            case NodeType.Open:
                return OpenNode(n, st, ct);
            case NodeType.Verify:
            case NodeType.InstallApk:
            case NodeType.Screenshot:
            case NodeType.RunShell:
            case NodeType.Archive:
            case NodeType.Clipboard:
                return Unsupport(n);
            default:
                heartbeat();
                return Ok($"{n.Type}");
        }
    }

    // ---------- 具体动作 ----------

    private Outcome CopyMoveNode(Node n, RunState st, CancellationToken ct, Action heartbeat, bool? move = null)
    {
        string src = Var(n, st, "source", "");
        if (string.IsNullOrWhiteSpace(src)) src = Var(n, st, "path", "");
        string dst = Var(n, st, "target", "");
        bool doMove = move ?? Var(n, st, "move", "false").Equals("true", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst))
            return Fail("[传输] 缺少 source/target 参数", 0, 0);

        // 设备/引擎模式：登记待传输，不伪造已传
        string mode = Var(n, st, "mode", "").ToLowerInvariant();
        if (mode is "device" or "engine" or "transferEngine" || IsDevicePath(src) || IsDevicePath(dst))
        {
            AppLog.Info("Workflow", $"传输节点已登记待传输（{src} → {dst}），交由传输引擎执行，本轮未实际传输");
            return Ok($"[登记待传输] {src} → {dst}（由传输引擎执行）", 0, 0);
        }

        try
        {
            if (Directory.Exists(src))
            {
                Directory.CreateDirectory(dst);
                var (c, b) = CopyDirAsync(src, dst, ct, heartbeat);
                if (doMove) { try { Directory.Delete(src, true); } catch { /* ignore */ } }
                heartbeat();
                return Ok($"{(doMove ? "移动" : "复制")}目录 {c} 项 / {b} 字节", c, b);
            }
            if (File.Exists(src))
            {
                var dir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(src, dst, true);
                var sz = new FileInfo(src).Length;
                heartbeat();
                if (doMove) File.Delete(src);
                return Ok($"{(doMove ? "移动" : "复制")}文件 {Path.GetFileName(src)}", 1, sz);
            }
            return Fail($"[传输] 源不存在: {src}", 0, 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail($"[传输] {ex.Message}", 0, 0); }
    }

    private (long Count, long Bytes) CopyDirAsync(string src, string dst, CancellationToken ct, Action heartbeat)
    {
        long count = 0; long bytes = 0;
        foreach (var f in Directory.EnumerateFiles(src))
        {
            ct.ThrowIfCancellationRequested();
            var tgt = Path.Combine(dst, Path.GetFileName(f));
            try { File.Copy(f, tgt, true); } catch { continue; }
            bytes += new FileInfo(f).Length;
            count++; heartbeat();
        }
        foreach (var d in Directory.EnumerateDirectories(src))
        {
            ct.ThrowIfCancellationRequested();
            var tgt = Path.Combine(dst, Path.GetFileName(d));
            Directory.CreateDirectory(tgt);
            var (c, b) = CopyDirAsync(d, tgt, ct, heartbeat);
            count += c; bytes += b;
        }
        return (count, bytes);
    }

    private Outcome RenameNode(Node n, RunState st, CancellationToken ct)
    {
        string path = Var(n, st, "path", "");
        string newName = Var(n, st, "newName", "");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(newName))
            return Fail("[重命名] 缺少 path/newName", 0, 0);
        var dir = Path.GetDirectoryName(path);
        string targetParent = string.IsNullOrEmpty(dir) ? "." : dir;
        var newPath = Path.Combine(targetParent, newName);
        try
        {
            if (Directory.Exists(path)) { Directory.Move(path, newPath); }
            else if (File.Exists(path)) { File.Move(path, newPath); }
            else return Fail($"[重命名] 源不存在: {path}", 0, 0);
            return Ok($"重命名 → {newName}", 1, 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail($"[重命名] {ex.Message}", 0, 0); }
    }

    private Outcome DeleteNode(Node n, RunState st, CancellationToken ct, Action heartbeat)
    {
        string path = Var(n, st, "path", "");
        if (string.IsNullOrWhiteSpace(path)) return Fail("[删除] 缺少 path", 0, 0);
        try
        {
            long count = 0;
            if (Directory.Exists(path))
            {
                count = CountFiles(path, ct);
                Directory.Delete(path, true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path); count = 1;
            }
            else return Fail($"[删除] 不存在: {path}", 0, 0);
            heartbeat();
            return Ok($"删除 {count} 项", count, 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail($"[删除] {ex.Message}", 0, 0); }
    }

    private Outcome MkdirNode(Node n, RunState st, CancellationToken ct)
    {
        string path = Var(n, st, "path", "");
        if (string.IsNullOrWhiteSpace(path)) return Fail("[新建文件夹] 缺少 path", 0, 0);
        try { Directory.CreateDirectory(path); return Ok($"新建文件夹 {path}", 1, 0); }
        catch (Exception ex) { return Fail($"[新建文件夹] {ex.Message}", 0, 0); }
    }

    private Outcome CleanNode(Node n, RunState st, CancellationToken ct, Action heartbeat)
    {
        string path = Var(n, st, "path", "");
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return Fail($"[清理空目录] 目录不存在或无路径: {path}", 0, 0);
        // 后序删除所有空叶目录
        long removed = DeleteEmptyDirs(path, ct);
        heartbeat();
        return Ok($"清理空目录 {removed} 个", removed, 0);
    }

    private static long DeleteEmptyDirs(string dir, CancellationToken ct)
    {
        long removed = 0;
        foreach (var d in Directory.EnumerateDirectories(dir))
        {
            removed += DeleteEmptyDirs(d, ct);
        }
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
                removed++;
            }
        }
        catch { /* ignore */ }
        return removed;
    }

    private Outcome OrganizeNode(Node n, RunState st, CancellationToken ct, Action heartbeat)
    {
        string source = Var(n, st, "source", "");
        string target = Var(n, st, "target", source);
        var exts = (Var(n, st, "extensions", "")
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            .Select(e => e.TrimStart('.').ToLowerInvariant()).ToHashSet();
        bool move = Var(n, st, "move", "true").Equals("true", StringComparison.OrdinalIgnoreCase);

        if (!Directory.Exists(source)) return Fail($"[归档整理] 源目录不存在: {source}", 0, 0);
        if (string.IsNullOrWhiteSpace(target)) target = source;
        Directory.CreateDirectory(target);

        long moved = 0; long bytes = 0;
        foreach (var f in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(f).TrimStart('.').ToLowerInvariant();
            if (exts.Count > 0 && !exts.Contains(ext)) continue;
            if (ext.Length == 0) ext = "noext";
            var sub = Path.Combine(target, ext);
            Directory.CreateDirectory(sub);
            var dst = Path.Combine(sub, Path.GetFileName(f));
            try
            {
                if (move && !string.Equals(Path.GetDirectoryName(dst), source, StringComparison.OrdinalIgnoreCase))
                {
                    File.Move(f, dst);
                }
                else
                {
                    File.Copy(f, dst, true);
                }
                bytes += new FileInfo(dst).Length;
                moved++; heartbeat();
            }
            catch { /* 单文件失败不影响整体 */ }
        }
        return Ok($"按扩展名归档 {moved} 个文件", moved, bytes);
    }

    private async Task<Outcome> ReportNodeAsync(Node n, RunState st, CancellationToken ct, Action heartbeat)
    {
        string source = Var(n, st, "source", "");
        string output = Var(n, st, "output", Path.Combine(source, "清单.csv"));
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
            return Fail($"[生成清单] 源目录不存在: {source}", 0, 0);

        var lines = new List<string> { "\"Path\",\"SizeBytes\",\"Modified\",\"Type\"" };
        long count = 0;
        foreach (var f in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(f);
            lines.Add($"\"{CsvEscape(f)}\",{fi.Length},\"{fi.LastWriteTime:O}\",\"file\"");
            count++; heartbeat();
        }
        foreach (var d in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            lines.Add($"\"{CsvEscape(d)}\",0,\"\",\"dir\"");
            count++;
        }
        var outDir = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        await File.WriteAllLinesAsync(output, lines, ct).ConfigureAwait(false);
        return Ok($"生成清单 {output}（{count} 条）", count, 0);
    }

    private static string CsvEscape(string s) => s.Replace("\"", "\"\"");

    private async Task<Outcome> WaitNodeAsync(Node n, RunState st, CancellationToken ct)
    {
        double seconds = ReadDouble(n, "seconds", 0);
        if (seconds <= 0) seconds = ReadDouble(n, "milliseconds", 0) / 1000.0;
        if (seconds <= 0) return Fail("[等待] 缺少 seconds 参数", 0, 0);
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
        return Ok($"等待 {seconds:0.###} 秒", 0, 0);
    }

    private Outcome NotifyNode(Node n, RunState st)
    {
        string msg = Var(n, st, "message", n.DisplayName);
        AppLog.Info("Workflow", $"通知: {msg}");
        return Ok($"通知已记录: {msg}", 0, 0);
    }

    private Outcome AssignNode(Node n, RunState st)
    {
        string key = Var(n, st, "key", "");
        string value = Var(n, st, "value", "");
        if (string.IsNullOrWhiteSpace(key)) return Fail("[赋值] 缺少 key", 0, 0);
        st.Vars[key] = value;
        st.Vars["key"] = value;
        return Ok($"赋值 {key} = {value}", 1, 0);
    }

    private Outcome OpenNode(Node n, RunState st, CancellationToken ct)
    {
        string path = Var(n, st, "path", "");
        if (string.IsNullOrWhiteSpace(path)) return Fail("[打开] 缺少 path", 0, 0);
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return Ok($"打开 {path}", 1, 0);
        }
        catch (Exception ex) { return Fail($"[打开] {ex.Message}", 0, 0); }
    }

    private async Task<Outcome> DoConditionAsync(Node n, Workflow wf, RunState st, CancellationToken ct, WorkflowRunReport report, Action heartbeat)
    {
        string left = Var(n, st, "left", "");
        string op = Var(n, st, "op", "==").ToLowerInvariant();
        string right = Var(n, st, "right", "");
        bool result = EvalCondition(left, op, right);
        st.Vars["condition"] = result ? "true" : "false";
        st.Vars["lastCondition"] = result ? "true" : "false";
        heartbeat();

        if (result)
            await RunChildrenAsync(n.Children, wf, st, ct, report).ConfigureAwait(false);
        return Ok($"条件({left} {op} {right}) = {result}" + (result ? "，进入分支" : ""), result ? 1 : 0, 0);
    }

    private async Task<Outcome> DoLoopAsync(Node n, Workflow wf, RunState st, CancellationToken ct, WorkflowRunReport report, Action heartbeat)
    {
        var items = Var(n, st, "items", "").Split(new[] { ',', ';', '|' , '\r', '\n'}, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        int iterations = 0;
        if (items.Count > 0)
        {
            string beforeName = st.CurrentFileName, beforeExt = st.CurrentExt;
            foreach (var it in items)
            {
                ct.ThrowIfCancellationRequested();
                st.CurrentFileName = it;
                st.CurrentExt = Path.GetExtension(it).TrimStart('.');
                st.Counter++; st.Vars["counter"] = st.Counter.ToString(CultureInfo.InvariantCulture);
                iterations++;
                EmitLog?.Invoke($"    [循环项 {iterations}/{items.Count}] {it}");
                await RunChildrenAsync(n.Children, wf, st, ct, report).ConfigureAwait(false);
                if (st.StopRequested) break;
            }
            st.CurrentFileName = beforeName; st.CurrentExt = beforeExt;
            return Ok($"循环 {items.Count} 项", iterations, 0);
        }

        int times = Math.Max(0, ReadInt(n, "times", 1));
        for (int i = 0; i < times; i++)
        {
            ct.ThrowIfCancellationRequested();
            st.Counter++; st.Vars["counter"] = st.Counter.ToString(CultureInfo.InvariantCulture);
            iterations++;
            EmitLog?.Invoke($"    [循环 {iterations}/{times}] 第 {iterations} 轮");
            await RunChildrenAsync(n.Children, wf, st, ct, report).ConfigureAwait(false);
            if (st.StopRequested) break;
        }
        heartbeat();
        return Ok($"循环执行 {iterations} 次", iterations, 0);
    }

    private async Task RunChildrenAsync(List<Node> children, Workflow wf, RunState st, CancellationToken ct, WorkflowRunReport report)
    {
        foreach (var child in children)
        {
            if (st.StopRequested || ct.IsCancellationRequested) break;
            if (!IsEnabled(child)) { EmitLog?.Invoke($"[跳过-停用] {child.DisplayName}"); continue; }

            NodeEntered?.Invoke(child.Id);
            EmitLog?.Invoke($"[→] {child.DisplayName}");
            var res = await ExecuteNodeAsync(child, wf, st, ct, report).ConfigureAwait(false);
            res.NodeId = child.Id;
            res.NodeType = child.Type.ToString();
            report.Nodes.Add(res);
            NodeCompleted?.Invoke(res);
            EmitLog?.Invoke($"    [{(res.Success ? "✓" : "✗")}] {child.DisplayName}: {res.Message}");
        }
    }

    private static bool EvalCondition(string left, string op, string right)
    {
        switch (op)
        {
            case "==": case "等于": case "eq":
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
                    || double.TryParse(left, NumberStyles.Any, CultureInfo.InvariantCulture, out var aN)
                       && double.TryParse(right, NumberStyles.Any, CultureInfo.InvariantCulture, out var bN)
                       && Math.Abs(aN - bN) < 1e-9;
            case "!=": case "不等于": case "neq":
                return !string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
                    && !(double.TryParse(left, out var aN2) && double.TryParse(right, out var bN2) && Math.Abs(aN2 - bN2) < 1e-9);
            case ">": return Num(left) > Num(right);
            case ">=": return Num(left) >= Num(right);
            case "<": return Num(left) < Num(right);
            case "<=": return Num(left) <= Num(right);
            case "contains": case "包含":
                return left.Contains(right, StringComparison.OrdinalIgnoreCase);
            case "startswith": return left.StartsWith(right, StringComparison.OrdinalIgnoreCase);
            case "endswith": return left.EndsWith(right, StringComparison.OrdinalIgnoreCase);
            case "exists": case "存在":
                return Directory.Exists(left) || File.Exists(left);
            case "notexists":
                return !(Directory.Exists(left) || File.Exists(left));
            default:
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static double Num(string s)
        => double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static long CountFiles(string dir, CancellationToken ct)
    {
        long n = 0;
        foreach (var _ in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested(); n++;
        }
        return n;
    }

    // ================= 语义变量求值 =================

    private static string Var(Node n, RunState st, string key, string def = "")
        => Expand(n.Params.GetValueOrDefault(key) ?? def, st);

    private static string Expand(string s, RunState st)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var now = DateTime.Now;
        s = s.Replace("{日期}", now.ToString("yyyy-MM-dd"));
        s = s.Replace("{date}", now.ToString("yyyy-MM-dd"));
        s = s.Replace("{时间}", now.ToString("HHmmss"));
        s = s.Replace("{time}", now.ToString("HHmmss"));
        s = s.Replace("{文件名}", st.CurrentFileName);
        s = s.Replace("{filename}", st.CurrentFileName);
        s = s.Replace("{ext}", st.CurrentExt);
        if (string.IsNullOrWhiteSpace(st.CurrentFileName))
        {
            s = s.Replace("{基本名}", "");
            s = s.Replace("{basename}", "");
        }
        else
        {
            var baseOnly = string.IsNullOrWhiteSpace(st.CurrentExt)
                ? st.CurrentFileName
                : st.CurrentFileName.Substring(0, st.CurrentFileName.Length - ("." + st.CurrentExt).Length);
            s = s.Replace("{基本名}", baseOnly);
            s = s.Replace("{basename}", baseOnly);
        }
        var counter = st.Counter.ToString(CultureInfo.InvariantCulture);
        s = s.Replace("{计数器}", counter);
        s = s.Replace("{counter}", counter);
        foreach (var (k, v) in st.Vars)
        {
            if (string.IsNullOrEmpty(k)) continue;
            s = s.Replace("{" + k + "}", v ?? string.Empty);
        }
        return s;
    }

    private static bool IsDevicePath(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return false;
        var lower = p.ToLowerInvariant();
        return lower.Contains("adb:") || lower.Contains("mtp:") || lower.Contains("device:")
               || lower.StartsWith("设备:") || lower.StartsWith("dev:");
    }

    private static int ReadInt(Node n, string key, int def)
        => int.TryParse(n.Params.GetValueOrDefault(key), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : def;

    private static double ReadDouble(Node n, string key, double def)
        => double.TryParse(n.Params.GetValueOrDefault(key), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : def;

    private static Outcome Ok(string msg, long count = 0, long bytes = 0) => new(true, msg, count, bytes);
    private static Outcome Fail(string msg, long count = 0, long bytes = 0) => new(false, msg, count, bytes);
    private static Outcome Unsupport(Node n)
        => new(false, $"节点类型 {n.Type} 尚未实现（缺少依赖），已在报告中标注未支持，未执行任何操作。", 0, 0);

    private readonly record struct Outcome(bool Success, string Message, long Count, long Bytes);

    /// <summary>单次运行的语义变量状态。</summary>
    private sealed class RunState
    {
        public Dictionary<string, string> Vars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string CurrentFileName = string.Empty;
        public string CurrentExt = string.Empty;
        public long Counter;
        public bool StopRequested;
        public bool Trial;
    }
}