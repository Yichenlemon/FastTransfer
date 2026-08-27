using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;

namespace FastTransfer.Providers;

/// <summary>
/// 本机系统.IO 真实通道：长路径用 \\?\ 前缀、分块异步读写、写 target+".part" 后 fsync 再改名、
/// 断点续传（读取已有 .part 长度跳过已写偏移）、移动同卷快 / 异卷回退复制+删除、目录递归逐步回调。
/// 稀疏文件不做特殊处理但也绝不崩溃（按普通文件流读写）。
/// </summary>
public sealed class LocalProvider : ITransferProvider
{
    public static readonly LocalProvider Instance = new();
    private LocalProvider() { }

    public DeviceTransport Transport => DeviceTransport.Local;
    public string ProviderName => "Local";

    private static string Pre(string path)
        // 统一转为带 \\?\ 前缀，规避超长路径（>260）。
        => path.StartsWith(@"\\?\") ? path : @"\\?\" + path.Replace('/', '\\');

    public Task<IReadOnlyList<FileEntry>> ListDirectoryAsync(string path, CancellationToken ct)
    {
        return Task.Run<IReadOnlyList<FileEntry>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var root = new DirectoryInfo(Pre(path));
            if (!root.Exists) throw new DirectoryNotFoundException($"目录不存在: {path}");

            var list = new List<FileEntry>();
            foreach (var fi in root.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                FileEntry e;
                if (fi is DirectoryInfo di)
                {
                    e = new FileEntry { IsDirectory = true, Name = di.Name, SizeBytes = 0, Path = di.FullName.TrimStart('\\','?') };
                    e.ChildCount = TryCountChildren(di);
                }
                else if (fi is FileInfo file)
                {
                    e = new FileEntry { IsDirectory = false, Name = file.Name, SizeBytes = file.Length, Path = file.FullName.TrimStart('\\','?'), Modified = file.LastWriteTime, IsHidden = file.Attributes.HasFlag(FileAttributes.Hidden) };
                }
                else
                {
                    e = new FileEntry { IsDirectory = false, Name = fi.Name, SizeBytes = 0, Path = fi.FullName.TrimStart('\\','?') };
                }
                list.Add(e);
            }
            return (IReadOnlyList<FileEntry>)list;
        }, ct);
    }

    private static int TryCountChildren(DirectoryInfo d)
    {
        try { return d.EnumerateFileSystemInfos().FastCount(); }
        catch { return 0; }
    }

    public Task<(bool IsDir, long Size)> GetInfoAsync(string path, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var p = Pre(path);
            if (Directory.Exists(p)) return (true, 0L);
            var fi = new FileInfo(p);
            return fi.Exists ? (false, fi.Length) : throw new FileNotFoundException($"路径不存在: {path}");
        }, ct);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        var p = Pre(path);
        return Task.FromResult(File.Exists(p) || Directory.Exists(p));
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Pre(path));
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string path, bool isDir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p = Pre(path);
        if (isDir) { if (Directory.Exists(p)) Directory.Delete(p, true); }
        else { if (File.Exists(p)) File.Delete(p); }
        return Task.CompletedTask;
    }

    public Task MoveAsync(string source, string target, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var src = Pre(source);
            var tgt = Pre(target);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(Pre(parent));

            bool isDir = Directory.Exists(src);
            string srcRoot = Path.GetPathRoot(source) ?? string.Empty;
            string tgtRoot = Path.GetPathRoot(target) ?? string.Empty;
            bool sameVolume = string.Equals(srcRoot, tgtRoot, StringComparison.OrdinalIgnoreCase);

            if (sameVolume)
            {
                if (isDir) Directory.Move(src, tgt);
                else File.Move(src, tgt);
            }
            else
            {
                // 异卷回退：复制 + 删除。
                await CopyThrowAsync(source, target, isDir, isMove: true, ct).ConfigureAwait(false);
            }
        }, ct);
    }

    public Task<Stream> OpenReadAsync(string path, long startOffset, CancellationToken ct)
    {
        return Task.FromResult<Stream>(new LocalReadStream(Pre(path), startOffset));
    }

    public Task<long> WriteFromStreamAsync(string path, Stream source, long sourceTotal,
        IProgress<TransferProgressMessage>? progress, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(Pre(parent));
            var part = Pre(path) + ".part";
            long preLen = 0;

            if (AppSettings.Current.EnableResume)
            {
                var pfi = new FileInfo(part);
                if (pfi.Exists) preLen = pfi.Length;
            }
            else if (File.Exists(part))
            {
                File.Delete(part); // 禁用续传时强制从 0 重建
                preLen = 0;
            }

            long written;
            using (var fs = new FileStream(part, preLen > 0 ? FileMode.Open : FileMode.Create,
                FileAccess.ReadWrite, FileShare.None, Chunk, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                fs.Seek(preLen, SeekOrigin.Begin); // 断点续传：跳到已写偏移
                written = await ChunkPump.CopyAsync(source, fs, progress, ct).ConfigureAwait(false);
                fs.Flush(true); // fsync 落盘
            }
            // 改名（覆盖目标已存在文件）
            File.Move(part, Pre(path), overwrite: true);
            return written;
        }, ct);
    }

    public Task<long> GetResumeOffsetAsync(string path, CancellationToken ct)
    {
        var part = Pre(path) + ".part";
        var fi = new FileInfo(part);
        return Task.FromResult(fi.Exists ? fi.Length : 0L);
    }

    private const int Chunk = 1 << 20; // 内部缓冲 1MB（与设置分块无关，仅流读写缓冲）

    /// <summary>异卷移动用的 复制+删除；递归目录。返回该路径拷贝字节数。</summary>
    private async Task<long> CopyThrowAsync(string srcPath, string tgtPath, bool isDir, bool isMove, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!isDir)
        {
            long size;
            using (var src = new LocalReadStream(Pre(srcPath), 0))
            {
                long written = 0;
                using (var fs = new FileStream(Pre(tgtPath), FileMode.Create, FileAccess.Write,
                    FileShare.None, Chunk, FileOptions.Asynchronous))
                {
                    written = await ChunkPump.CopyAsync(src, fs, null, ct).ConfigureAwait(false);
                }
                size = written;
            }
            if (isMove) File.Delete(Pre(srcPath));
            return size;
        }

        // 目录：递归复制每一项
        long total = 0;
        foreach (var child in new DirectoryInfo(Pre(srcPath)).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            var childSrc = Path.Combine(srcPath, child.Name);
            var childTgt = Path.Combine(tgtPath, child.Name);
            if (child is DirectoryInfo)
            {
                Directory.CreateDirectory(Pre(childTgt));
                total += await CopyThrowAsync(childSrc, childTgt, true, isMove, ct).ConfigureAwait(false);
            }
            else if (child is FileInfo fi)
            {
                total += await CopyThrowAsync(childSrc, childTgt, false, isMove, ct).ConfigureAwait(false);
            }
        }
        if (isMove) Directory.Delete(Pre(srcPath), true);
        return total;
    }
}

/// <summary>本机读取流：断点续传时已 seek 到 startOffset。</summary>
internal sealed class LocalReadStream : Stream
{
    private readonly FileStream _inner;
    public LocalReadStream(string path, long startOffset)
    {
        _inner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (startOffset > 0) _inner.Seek(startOffset, SeekOrigin.Begin);
    }
    protected override void Dispose(bool disposing)
    { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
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

internal static class EnumerableExt
{
    public static int FastCount<T>(this IEnumerable<T> seq)
    {
        int c = 0;
        foreach (var _ in seq) c++;
        return c;
    }
}