using System;

namespace FastTransfer.Models;

/// <summary>传输方向。</summary>
public enum TransferDirection
{
    LocalToLocal,
    LocalToDevice,
    DeviceToLocal,
    DeviceToDevice
}

/// <summary>传输操作类型。</summary>
public enum TransferOperation
{
    Copy,
    Move
}

/// <summary>任务状态。</summary>
public enum TransferStatus
{
    Queued,
    Running,
    Paused,
    Completed,
    Failed,
    Canceled
}

/// <summary>
/// 统一传输任务数据契约（§3.1）。引擎与 UI 通过它传递进度。
/// </summary>
public sealed class TransferTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public TransferDirection Direction { get; set; }
    public TransferOperation Operation { get; set; } = TransferOperation.Copy;

    public long TransferredBytes { get; set; }
    public long TotalBytes { get; set; }
    public long FileCount { get; set; }
    public long CurrentFileBytes { get; set; }
    public long CurrentFileTotal { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime LastProgressAt { get; set; }
    public double SpeedBps { get; set; }
    public double PeakSpeedBps { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Queued;

    public string SourceHuman => FileEntry.HumanizeBytes(SourceIsDir ? 0 : TotalBytes);

    /// <summary>进度 0..1（无法得知总量时为 -1）。</summary>
    public double Progress
    {
        get
        {
            if (TotalBytes <= 0) return -1;
            var p = (double)TransferredBytes / TotalBytes;
            return Math.Clamp(p, 0, 1);
        }
    }

    public bool SourceIsDir { get; set; }
    public string? Provider { get; set; }
    public string? Error { get; set; }
}