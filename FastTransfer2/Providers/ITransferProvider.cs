using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;

namespace FastTransfer.Providers;

/// <summary>分块拷贝进度消息（字节增量）。聚合方负责换算为速度等指标。</summary>
public readonly struct TransferProgressMessage
{
    public long Bytes { get; }
    public TransferProgressMessage(long bytes) => Bytes = bytes;
}

/// <summary>
/// 统一数据通道契约（§3.2 Provider）。TransferEngine 按 来源/目标 通道分别引用一个实例，
/// 通过它枚举、读取、写入、移动、删除文件，从而把"如何访问某通道"与"传输调度"解耦。
/// </summary>
public interface ITransferProvider
{
    DeviceTransport Transport { get; }
    string ProviderName { get; }

    /// <summary>列出目录下直接子项（仅一层）。</summary>
    Task<IReadOnlyList<FileEntry>> ListDirectoryAsync(string path, CancellationToken ct);

    /// <summary>取路径信息：(是否目录, 字节大小)。</summary>
    Task<(bool IsDir, long Size)> GetInfoAsync(string path, CancellationToken ct);

    Task<bool> ExistsAsync(string path, CancellationToken ct);

    Task CreateDirectoryAsync(string path, CancellationToken ct);

    Task DeleteAsync(string path, bool isDir, CancellationToken ct);

    /// <summary>同通道内移动（本地同卷用 Move / 跨卷回退复制+删除；远端用底层 mv）。</summary>
    Task MoveAsync(string source, string target, CancellationToken ct);

    /// <summary>打开可读流；startOffset&gt;0 时返回的流已跳过已传偏移（断点续传）。</summary>
    Task<Stream> OpenReadAsync(string path, long startOffset, CancellationToken ct);

    /// <summary>把 source 流逐块写入目标存储（本地写 .part + fsync + 改名 / 远端 push），
    /// 返回本会话写入的字节数；sourceTotal 用作文本长度信息。</summary>
    Task<long> WriteFromStreamAsync(string path, Stream source, long sourceTotal,
        IProgress<TransferProgressMessage>? progress, CancellationToken ct);

    /// <summary>已落地的断点偏移（本地返回 .part 长度；远端无续传返回 0）。</summary>
    Task<long> GetResumeOffsetAsync(string path, CancellationToken ct);
}

/// <summary>按通道实例化 Provider。</summary>
public static class ProviderFactory
{
    public static ITransferProvider For(DeviceTransport transport) => transport switch
    {
        DeviceTransport.Local => LocalProvider.Instance,
        DeviceTransport.Adb => new AdbProvider(),
        DeviceTransport.Mtp => WpdProvider.Instance,
        _ => throw new NotSupportedException($"不支持的传输通道: {transport}")
    };
}

/// <summary>
/// 共享的分块流拷贝泵：逐块读、逐块写、每块检查取消、累计进度、可选限速。
/// 三个 Provider 的目标写入统一复用它，保证"分块循环逐块检查取消 + 限速 + 进度"一致落地。
/// </summary>
internal static class ChunkPump
{
    internal static async Task<long> CopyAsync(Stream source, Stream target,
        IProgress<TransferProgressMessage>? progress, CancellationToken ct)
    {
        int chunk = Math.Max(16, AppSettings.Current.ChunkSizeKb) * 1024;
        long throttle = AppSettings.Current.ThrottleBps;
        var buffer = new byte[chunk];
        long written = 0;
        var windowStart = DateTime.UtcNow; // 限速滑动基线

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            written += n;
            progress?.Report(new TransferProgressMessage(n));

            if (throttle > 0)
            {
                // 以"本会话累计写入 / 限速"推算应耗时，不足则补等待（简单桶形限速）。
                double wantMs = (double)written / throttle * 1000.0;
                double haveMs = (DateTime.UtcNow - windowStart).TotalMilliseconds;
                if (wantMs > haveMs)
                    await Task.Delay(TimeSpan.FromMilliseconds(wantMs - haveMs), ct).ConfigureAwait(false);
            }
        }
        await target.FlushAsync(ct).ConfigureAwait(false);
        return written;
    }
}