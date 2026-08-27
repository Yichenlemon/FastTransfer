namespace FastTransfer.Models;

/// <summary>一个可用的目标设备。</summary>
public sealed class DeviceInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public DeviceKind Kind { get; init; }

    /// <summary>可移动磁盘的根路径（如 "E:\"）；MTP 设备为 null；ADB 设备为连接串号（serial）。</summary>
    public string? RootPath { get; init; }

    /// <summary>ADB 设备的连接串号（Kind=AndroidAdb 时使用）。</summary>
    public string? AccessPath { get; init; }

    public long? TotalBytes { get; init; }
    public long? FreeBytes { get; init; }

    public string CapacityText
    {
        get
        {
            if (TotalBytes is null || FreeBytes is null)
                return Kind switch
                {
                    DeviceKind.MtpDevice => "便携设备",
                    DeviceKind.AndroidAdb => "ADB 设备",
                    _ => "可移动磁盘"
                };
            return $"剩余 {FormatBytes(FreeBytes.Value)} / 共 {FormatBytes(TotalBytes.Value)}";
        }
    }

    public string KindText => Kind switch
    {
        DeviceKind.MtpDevice => "MTP 设备",
        DeviceKind.AndroidAdb => "ADB 设备",
        _ => "可移动磁盘"
    };

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "未知";
        double b = bytes;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (b >= 1024 && i < units.Length - 1) { b /= 1024; i++; }
        return $"{b:0.##} {units[i]}";
    }
}
