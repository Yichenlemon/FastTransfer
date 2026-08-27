namespace FastTransfer.Models;

/// <summary>MTP 设备内的一条浏览条目（文件或文件夹）。</summary>
public sealed class MtpEntry
{
    public required string ObjectId { get; init; }
    public required string Name { get; init; }
    public required bool IsFolder { get; init; }
    public long Size { get; init; }
}