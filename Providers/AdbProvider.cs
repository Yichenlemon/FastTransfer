using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;

namespace FastTransfer.Providers;

/// <summary>
/// ADB 通道：用 System.Diagnostics.Process 运行 adb（-s 可选）真实执行 list/pull/push/mkdir/rm/mv。
/// 进程级看门狗：stdout 长时间无输出（超过 AppSettings.WatchdogTimeoutSec）→ Kill(entireProcessTree) 并把操作作废。
/// 支持 tar 流（AdbUseTarStream 且源/目标是目录且文件较多）：pull 用 exec-out "tar -c" 接到本地 tar -xf，push 反向；
/// 设备无 tar 时 adb shell 返回非 0 → 调用方回退逐文件 pull/push。
/// </summary>
public sealed class AdbProvider : ITransferProvider
{
    private readonly string? _serial;

    public AdbProvider(string? serial = null) => _serial = serial;

    public DeviceTransport Transport => DeviceTransport.Adb;
    public string ProviderName => _serial == null ? "Adb" : $"Adb:{_serial}";

    private static string Abu => AppSettings.Current.AdbPath.Trim();
    private static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    #region 进程/看门狗基础

    private ProcessStartInfo BasePsi(bool execOut)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Abu,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrEmpty(_serial)) { psi.ArgumentList.Add("-s"); psi.ArgumentList.Add(_serial); }
        psi.ArgumentList.Add(execOut ? "exec-out" : "shell");
        return psi;
    }

    private static void KillTree(Process p)
    {
        try { if (p != null && !p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    /// <summary>逐行读，看门狗：某行读取超过阈值无输出则终止进程树并抛错。</summary>
    private static async Task WatchdogReadLinesAsync(StreamReader sr, Action<string> onLine, Process proc, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, AppSettings.Current.WatchdogTimeoutSec));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = sr.ReadLineAsync(ct);
            var idle = Task.Delay(timeout, CancellationToken.None);
            if (await Task.WhenAny(read.AsTask(), idle).ConfigureAwait(false) == idle)
            {
                KillTree(proc);
                throw new OperationCanceledException($"adb 进程在 {timeout.TotalSeconds:0} 秒内无输出，判定停滞并已终止。");
            }
            var line = await read.ConfigureAwait(false);
            if (line == null) break;
            onLine(line);
        }
    }

    private async Task<(int Exit, string Output)> RunShellAsync(string remote, CancellationToken ct)
    {
        var psi = BasePsi(execOut: false);
        psi.ArgumentList.Add(remote);
        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start()) throw new InvalidOperationException($"无法启动 adb 进程: {Abu}");
            var sb = new StringBuilder();
            var act = new Action<string>(l => { lock (sb) sb.AppendLine(l); AppLog.Info("Adb", $"sh> {l}"); });
            var err = new Action<string>(l => AppLog.Warn("Adb", $"sh(e)> {l}"));
            await Task.WhenAll(
                WatchdogReadLinesAsync(proc.StandardOutput, act, proc, ct),
                WatchdogReadLinesAsync(proc.StandardError, err, proc, ct)).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            string outStr; lock (sb) outStr = sb.ToString();
            return (proc.ExitCode, outStr);
        }
        catch { KillTree(proc); throw; }
    }

    private async Task PipeCommandAsync(string script, string what, CancellationToken ct)
    {
        var (exit, output) = await RunShellAsync(script, ct).ConfigureAwait(false);
        if (exit != 0) throw new IOException($"adb 命令失败({what},exit={exit}): {output.Trim()}");
    }

    #endregion

    #region 目录/信息

    public async Task<IReadOnlyList<FileEntry>> ListDirectoryAsync(string path, CancellationToken ct)
    {
        var q = Quote(path);
        var script = $"cd {q} 2>/dev/null || exit 1; for n in $(ls -a); do " +
                     "if [ \"$n\" = \".\" ] || [ \"$n\" = \"..\" ]; then continue; fi; " +
                     $"p={q}/$n; if [ -d \"$p\" ]; then echo \"D|0|$n\"; else " +
                     "s=$(stat -c %s \"$p\" 2>/dev/null || wc -c < \"$p\" 2>/dev/null || echo 0); " +
                     "echo \"F|$s|$n\"; fi; done";
        var (exit, output) = await RunShellAsync(script, ct).ConfigureAwait(false);
        if (exit != 0) throw new IOException($"adb 读取目录失败(exit={exit}): {path}");
        var list = new List<FileEntry>();
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split('|', 3);
            if (parts.Length < 3) continue;
            var isDir = parts[0] == "D";
            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            var name = parts[2].Replace("\r", "");
            if (string.IsNullOrEmpty(name)) continue;
            list.Add(new FileEntry
            {
                IsDirectory = isDir,
                SizeBytes = isDir ? 0 : size,
                Name = name,
                Path = path.TrimEnd('/') + "/" + name
            });
        }
        if (list.Count == 0 && output.Trim().Length == 0) throw new IOException($"adb 目录为空或无权限: {path}");
        return list;
    }

    public async Task<(bool IsDir, long Size)> GetInfoAsync(string path, CancellationToken ct)
    {
        var q = Quote(path);
        var script = $"if [ -d {q} ]; then echo D; echo 0; else echo F; " +
                     $"echo $(stat -c %s {q} 2>/dev/null || wc -c < {q} 2>/dev/null || echo 0); fi";
        var (exit, output) = await RunShellAsync(script, ct).ConfigureAwait(false);
        if (exit != 0) throw new IOException($"adb 查询失败(exit={exit}): {path}");
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) throw new FileNotFoundException($"路径不存在: {path}");
        var isDir = lines[0].Trim() == "D";
        long.TryParse(lines[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long size);
        return (isDir, isDir ? 0 : size);
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        var q = Quote(path);
        var (exit, output) = await RunShellAsync($"[ -e {q} ] && echo 1 || echo 0", ct).ConfigureAwait(false);
        return exit == 0 && output.Trim() == "1";
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct)
        => PipeCommandAsync($"mkdir -p {Quote(path)}", "mkdir", ct);

    public Task DeleteAsync(string path, bool isDir, CancellationToken ct)
        => PipeCommandAsync(isDir ? $"rm -rf {Quote(path)}" : $"rm -f {Quote(path)}", "rm", ct);

    public async Task MoveAsync(string source, string target, CancellationToken ct)
    {
        var t = target.TrimEnd('/');
        var i = t.LastIndexOf('/');
        var parent = i > 0 ? t[..i] : "/";
        await PipeCommandAsync($"mkdir -p {Quote(parent)}", "mkdir(parent)", ct).ConfigureAwait(false);
        await PipeCommandAsync($"mv {Quote(source)} {Quote(target)}", "mv", ct).ConfigureAwait(false);
    }

    #endregion

    #region 流式读取（device→local）

    public Task<Stream> OpenReadAsync(string path, long startOffset, CancellationToken ct)
    {
        var psi = BasePsi(execOut: true);
        psi.ArgumentList.Add("cat");
        psi.ArgumentList.Add(path);
        var proc = new Process { StartInfo = psi };
        if (!proc.Start()) { proc.Dispose(); throw new InvalidOperationException($"无法启动 adb 进程: {Abu}"); }
        var baseStream = proc.StandardOutput.BaseStream;
        if (startOffset > 0)
        {
            var skip = startOffset;
            var buf = new byte[1 << 20];
            try
            {
                while (skip > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = baseStream.Read(buf, 0, (int)Math.Min(buf.Length, skip));
                    if (n <= 0) break;
                    skip -= n;
                }
            }
            catch { KillTree(proc); throw; }
        }
        ct.Register(() => KillTree(proc));
        return Task.FromResult<Stream>(new AdbProcReadStream(proc, baseStream));
    }

    public async Task<long> PullDirectoryWithTarAsync(string remoteDir, string localTargetParent,
        IProgress<TransferProgressMessage>? progress, CancellationToken ct)
    {
        var t = remoteDir.TrimEnd('/');
        var i = t.LastIndexOf('/');
        string parent = i > 0 ? t[..i] : "/";
        string name = i >= 0 ? t[(i + 1)..] : t;

        var adbPsi = BasePsi(execOut: true);
        adbPsi.ArgumentList.Add("tar");
        adbPsi.ArgumentList.Add("-c");
        adbPsi.ArgumentList.Add("-C");
        adbPsi.ArgumentList.Add(parent);
        adbPsi.ArgumentList.Add(name);

        var tarPsi = new ProcessStartInfo
        {
            FileName = "tar.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        tarPsi.ArgumentList.Add("-xf");
        tarPsi.ArgumentList.Add("-");
        tarPsi.ArgumentList.Add("-C");
        tarPsi.ArgumentList.Add(localTargetParent);

        using var adb = new Process { StartInfo = adbPsi };
        using var tar = new Process { StartInfo = tarPsi };
        try
        {
            if (!adb.Start()) throw new InvalidOperationException("无法启动 adb(tar pull)");
            if (!tar.Start()) { KillTree(adb); throw new InvalidOperationException("无法启动 tar.exe"); }
            _ = tar.StandardError.ReadToEndAsync();
            long moved = await PipeCopyAsync(adb.StandardOutput.BaseStream, tar.StandardInput.BaseStream,
                progress, () => { KillTree(tar); KillTree(adb); }, ct).ConfigureAwait(false);
            try { tar.StandardInput.Close(); } catch { }
            await adb.WaitForExitAsync(ct).ConfigureAwait(false);
            await tar.WaitForExitAsync(ct).ConfigureAwait(false);
            if (adb.ExitCode != 0) throw new IOException($"adb tar pull 失败(exit={adb.ExitCode})");
            if (tar.ExitCode != 0) throw new IOException($"本地 tar 解包失败(exit={tar.ExitCode})");
            return moved;
        }
        catch { KillTree(tar); KillTree(adb); throw; }
    }

    #endregion

    #region 流式写入（local→device）

    public async Task<long> WriteFromStreamAsync(string path, Stream source, long sourceTotal,
        IProgress<TransferProgressMessage>? progress, CancellationToken ct)
    {
        var stageDir = Path.Combine(Path.GetTempPath(), "FastTransfer-adb");
        Directory.CreateDirectory(stageDir);
        var stage = Path.Combine(stageDir, Guid.NewGuid().ToString("N") + ".part");
        long written;
        try
        {
            using (var fs = new FileStream(stage, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                written = await ChunkPump.CopyAsync(source, fs, progress, ct).ConfigureAwait(false);
            }
            var t = path.TrimEnd('/');
            var i = t.LastIndexOf('/');
            var parent = i > 0 ? t[..i] : "/";
            await PipeCommandAsync($"mkdir -p {Quote(parent)}", "mkdir(target)", ct).ConfigureAwait(false);
            await PipushAsync(stage, path, ct).ConfigureAwait(false);
        }
        finally { TryDeleteLocal(stage); }
        return written;
    }

    private async Task PipushAsync(string localFile, string remotePath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Abu,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrEmpty(_serial)) { psi.ArgumentList.Add("-s"); psi.ArgumentList.Add(_serial); }
        psi.ArgumentList.Add("push");
        psi.ArgumentList.Add(localFile);
        psi.ArgumentList.Add(remotePath);
        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start()) throw new InvalidOperationException($"无法启动 adb push: {Abu}");
            var act = new Action<string>(l => AppLog.Info("Adb", $"push> {l}"));
            var err = new Action<string>(l => AppLog.Warn("Adb", $"push(e)> {l}"));
            await Task.WhenAll(
                WatchdogReadLinesAsync(proc.StandardOutput, act, proc, ct),
                WatchdogReadLinesAsync(proc.StandardError, err, proc, ct)).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0) throw new IOException($"adb push 失败(exit={proc.ExitCode}) {remotePath}");
        }
        catch { KillTree(proc); throw; }
    }

    public async Task<long> PushDirectoryWithTarAsync(string localDir, string remoteTargetParent,
        IProgress<TransferProgressMessage>? progress, CancellationToken ct)
    {
        var t = localDir.TrimEnd('/', '\\');
        var i = t.LastIndexOf(Path.DirectorySeparatorChar);
        string localParent = i > 0 ? t[..i] : t;
        string name = i >= 0 ? t[(i + 1)..] : t;

        await PipeCommandAsync($"mkdir -p {Quote(remoteTargetParent)}", "mkdir(remoteTarget)", ct).ConfigureAwait(false);

        var tarPsi = new ProcessStartInfo
        {
            FileName = "tar.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        tarPsi.ArgumentList.Add("-cf");
        tarPsi.ArgumentList.Add("-");
        tarPsi.ArgumentList.Add("-C");
        tarPsi.ArgumentList.Add(localParent);
        tarPsi.ArgumentList.Add(name);

        var adbPsi = BasePsi(execOut: false);
        adbPsi.ArgumentList.Add($"tar -xf - -C {Quote(remoteTargetParent)}");
        adbPsi.RedirectStandardInput = true;

        using var tar = new Process { StartInfo = tarPsi };
        using var adb = new Process { StartInfo = adbPsi };
        try
        {
            if (!tar.Start()) throw new InvalidOperationException("无法启动 tar.exe");
            if (!adb.Start()) { KillTree(tar); throw new InvalidOperationException("无法启动 adb(tar push)"); }
            _ = tar.StandardError.ReadToEndAsync();
            long moved = await PipeCopyAsync(tar.StandardOutput.BaseStream, adb.StandardInput.BaseStream,
                progress, () => { KillTree(adb); KillTree(tar); }, ct).ConfigureAwait(false);
            try { adb.StandardInput.Close(); } catch { }
            await adb.WaitForExitAsync(ct).ConfigureAwait(false);
            await tar.WaitForExitAsync(ct).ConfigureAwait(false);
            if (adb.ExitCode != 0) throw new IOException($"dev 端 tar 解包失败(exit={adb.ExitCode})，可能设备无 tar，回退逐文件。");
            if (tar.ExitCode != 0) throw new IOException($"本地 tar 打包失败(exit={tar.ExitCode})");
            return moved;
        }
        catch { KillTree(adb); KillTree(tar); throw; }
    }

    #endregion

    #region 偏移与工具

    public Task<long> GetResumeOffsetAsync(string path, CancellationToken ct) => Task.FromResult(0L);

    private static void TryDeleteLocal(string p)
    { try { if (File.Exists(p)) File.Delete(p); } catch { } }

    private async Task<long> PipeCopyAsync(Stream read, Stream write, IProgress<TransferProgressMessage>? progress,
        Action killBoth, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, AppSettings.Current.WatchdogTimeoutSec));
        var throttle = AppSettings.Current.ThrottleBps;
        var buffer = new byte[1 << 20];
        long total = 0;
        var start = DateTime.UtcNow;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var rd = read.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                var idle = Task.Delay(timeout, CancellationToken.None);
                if (await Task.WhenAny(rd.AsTask(), idle).ConfigureAwait(false) == idle)
                {
                    killBoth();
                    throw new OperationCanceledException($"tar 流在 {timeout.TotalSeconds:0} 秒内无输出，判定停滞并已终止。");
                }
                int n = await rd.ConfigureAwait(false);
                if (n <= 0) break;
                await write.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                total += n;
                progress?.Report(new TransferProgressMessage(n));
                if (throttle > 0)
                {
                    double wantMs = (double)total / throttle * 1000.0;
                    double haveMs = (DateTime.UtcNow - start).TotalMilliseconds;
                    if (wantMs > haveMs)
                        await Task.Delay(TimeSpan.FromMilliseconds(wantMs - haveMs), ct).ConfigureAwait(false);
                }
            }
            await write.FlushAsync(ct).ConfigureAwait(false);
            return total;
        }
        catch { killBoth(); throw; }
    }

    #endregion
}

/// <summary>包装 adb 进程 stdout 的只读流，释放时终止进程树。</summary>
internal sealed class AdbProcReadStream : Stream
{
    private readonly Process _proc;
    private readonly Stream _inner;
    public AdbProcReadStream(Process proc, Stream inner) { _proc = proc; _inner = inner; }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _inner.Dispose(); Kill(); }
        base.Dispose(disposing);
    }
    private void Kill() { try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { } }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => _inner.Read(buffer);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _inner.ReadAsync(buffer, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.ReadAsync(buffer, offset, count, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}