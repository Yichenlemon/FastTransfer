namespace FastTransfer.Models;

/// <summary>一个待复制文件（目录会在构建任务时展开为多个文件项）。</summary>
public sealed class TransferItem
{
    public required string SourceFile { get; init; }
    /// <summary>相对源根目录的路径，例如 "Movies/Clip.mp4"。</summary>
    public required string RelativePath { get; init; }
    public required long Size { get; init; }

    // ---- 运行时状态（由复制引擎更新，UI 定时轮询）----
    public long Copied;
    public CopyStatus Status = CopyStatus.Pending;
    public string? Error;
    public double Speed;

    public string FileName => System.IO.Path.GetFileName(RelativePath);
}
