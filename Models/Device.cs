using System;

namespace FastTransfer.Models;

/// <summary>设备传输协议通道。</summary>
public enum DeviceTransport
{
    Local,
    Adb,
    Mtp,
    Network
}

/// <summary>
/// 统一设备数据契约（§3.1）。本机 / ADB / MTP / 网络 共用。
/// </summary>
public sealed class Device
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Serial { get; set; } = string.Empty;
    public DeviceTransport Transport { get; set; } = DeviceTransport.Local;
    public string Name { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    public string RootPath { get; set; } = string.Empty;
    public bool IsAuthorized { get; set; } = true;
    public bool IsConnected { get; set; } = true;

    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Name : Alias;
    public string TransportLabel => Transport switch
    {
        DeviceTransport.Local => "本机",
        DeviceTransport.Adb => "ADB",
        DeviceTransport.Mtp => "MTP",
        DeviceTransport.Network => "网络",
        _ => Transport.ToString()
    };
    public string FreeHuman => FileEntry.HumanizeBytes(FreeBytes);
    public string TotalHuman => FileEntry.HumanizeBytes(TotalBytes);

    public override string ToString() => $"{DisplayName} ({TransportLabel})";
}