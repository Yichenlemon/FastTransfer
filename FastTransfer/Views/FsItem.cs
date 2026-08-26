using Microsoft.UI.Xaml.Media;
using FastTransfer.Models;

namespace FastTransfer.Views;

/// <summary>
/// 文件管理器双栏中显示的一条记录（本机 / 可移动磁盘 / MTP 设备）。
/// 本机与可移动磁盘使用 LocalPath；MTP 条目使用 ObjectId。
/// </summary>
public sealed class FsItem
{
    private static readonly SolidColorBrush DriveBrush =
        new(Windows.UI.Color.FromArgb(255, 0x00, 0xC2, 0xFF));
    private static readonly SolidColorBrush FolderBrush =
        new(Windows.UI.Color.FromArgb(255, 0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush FileBrush =
        new(Windows.UI.Color.FromArgb(255, 0x9A, 0xA3, 0xB2));

    public required string Name { get; init; }
    public bool IsFolder { get; init; }
    public bool IsDrive { get; init; }
    public long Size { get; init; }

    /// <summary>本地 / 可移动磁盘完整路径（根目录或文件/文件夹）。</summary>
    public string? LocalPath { get; init; }

    /// <summary>MTP 对象 ID（设备类条目）。</summary>
    public string? ObjectId { get; init; }

    /// <summary>ADB 设备上绝对路径（安卓条目，如 /storage/emulated/0/DCIM）。</summary>
    public string? AdbPath { get; init; }

    public string IconGlyph =>
        IsDrive ? "\uE8D8" : IsFolder ? "\uE8B7" : "\uE8A5";

    public Brush IconBrush =>
        IsDrive ? DriveBrush : IsFolder ? FolderBrush : FileBrush;

    public string SizeText =>
        IsDrive || IsFolder ? "" : DeviceInfo.FormatBytes(Size);
}