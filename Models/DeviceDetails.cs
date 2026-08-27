namespace FastTransfer.Models;

/// <summary>设备详细信息（尽力而为，字段可能为空）。</summary>
public sealed class DeviceDetails
{
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string FriendlyName { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string FirmwareVersion { get; set; } = "";
    public string Description { get; set; } = "";
    public string Protocol { get; set; } = "";

    public bool IsEmpty => string.IsNullOrWhiteSpace(Manufacturer) &&
                           string.IsNullOrWhiteSpace(Model) &&
                           string.IsNullOrWhiteSpace(SerialNumber) &&
                           string.IsNullOrWhiteSpace(FirmwareVersion);
}