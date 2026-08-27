using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using FastTransfer.Models;
using FastTransfer.Services.Wpd;

namespace FastTransfer.Services;

/// <summary>
/// 设备发现：可移动磁盘、USB 固定磁盘、以及 MTP 便携设备（手机/平板/MP3）。
/// </summary>
public sealed class DeviceService
{
    /// <summary>刷新设备列表。可在任意线程调用。</summary>
    public IReadOnlyList<DeviceInfo> GetDevices()
    {
        var list = new List<DeviceInfo>();
        list.AddRange(GetRemovableDrives());
        list.AddRange(GetUsbFixedDrives());
        list.AddRange(GetMtpDevices());
        list.AddRange(GetAdbDevices());
        return list;
    }

    // ------------------------------------------------------------------
    // 可移动磁盘（U 盘 / SD 卡等）
    // ------------------------------------------------------------------
    private static List<DeviceInfo> GetRemovableDrives()
    {
        var result = new List<DeviceInfo>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Removable || !d.IsReady) continue;
                var name = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "可移动磁盘" : d.VolumeLabel;
                result.Add(new DeviceInfo
                {
                    Id = d.Name,
                    Name = name,
                    Description = d.Name.TrimEnd('\\'),
                    Kind = DeviceKind.RemovableDrive,
                    RootPath = d.RootDirectory.FullName,
                    TotalBytes = d.TotalSize,
                    FreeBytes = d.AvailableFreeSpace
                });
            }
            catch { }
        }
        return result;
    }

    // ------------------------------------------------------------------
    // USB 接口的固定磁盘（部分 U 盘 / 移动硬盘被系统识别为 Fixed）
    // ------------------------------------------------------------------
    private static List<DeviceInfo> GetUsbFixedDrives()
    {
        var result = new List<DeviceInfo>();
        try
        {
            // 找到 USB 接口磁盘对应的盘符
            var usbDriveLetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var disks = new ManagementObjectSearcher(
                "SELECT DeviceID FROM Win32_DiskDrive WHERE InterfaceType='USB'").Get();
            foreach (ManagementObject disk in disks)
            {
                var diskId = disk["DeviceID"]?.ToString();
                if (diskId == null) continue;
                // 关联分区与逻辑盘符
                foreach (ManagementObject partition in disk.GetRelated("Win32_DiskPartition"))
                {
                    foreach (ManagementObject logical in partition.GetRelated("Win32_LogicalDisk"))
                    {
                        var letter = logical["DeviceID"]?.ToString();
                        if (letter != null) usbDriveLetters.Add(letter);
                    }
                }
            }

            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    if (!usbDriveLetters.Contains(d.Name.TrimEnd('\\'))) continue;
                    var name = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "USB 磁盘" : d.VolumeLabel;
                    result.Add(new DeviceInfo
                    {
                        Id = d.Name,
                        Name = name,
                        Description = d.Name.TrimEnd('\\'),
                        Kind = DeviceKind.RemovableDrive,
                        RootPath = d.RootDirectory.FullName,
                        TotalBytes = d.TotalSize,
                        FreeBytes = d.AvailableFreeSpace
                    });
                }
                catch { }
            }
        }
        catch { /* 无 WMI 权限等场景降级：忽略 USB 固定盘 */ }
        return result;
    }

    // ------------------------------------------------------------------
    // MTP 便携设备（手机 / 平板 / MP3）——通过 WPD 接口枚举
    // 注意 1：GetDevices 必须用原生 IntPtr 指针数组（string[] 封送会全部返回 null）
    // 注意 2：WPD provider 对跨线程/跨 COM 单元极不稳定（原生 0xc0000005 崩溃），
    //         整个枚举必须封送到专用 STA 线程执行（WpdSta）。
    // ------------------------------------------------------------------
    private static List<DeviceInfo> GetMtpDevices()
    {
        var result = new List<DeviceInfo>();
        try
        {
            // ① 用户可在“设置 → 设备”关闭 MTP（WPD 厂商驱动在部分机器上存在原生 0xc0000005 崩溃）
            if (!AppSettings.Current.EnableMtp) return result;

            // ② WMI 预检：本机根本没有便携设备时，完全不触碰 WPD COM 栈，
            //    从源头避开驱动异常导致的原生崩溃（“无法识别任何设备”时崩溃多发生在此）
            if (!HasWpdDevices()) return result;

            // ③ 所有 WPD COM 调用统一在 WPD-STA 线程串行执行，杜绝跨单元访问违规
            WpdSta.Run(() => result.AddRange(GetMtpDevicesCore()));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Device", $"WPD MTP 枚举失败：{ex}");
        }
        return result;
    }

    /// <summary>
    /// WMI 预检是否存在 WPD/MTP 便携设备（PNPClass = Portable Devices）。
    /// false= 本机无便携设备 → 上层直接跳过 WPD COM 调用。
    /// WMI 查询失败时返回 true 放行（不误伤正常设备），由 WpdSta 串行执行兜底。
    /// </summary>
    private static bool HasWpdDevices()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name FROM Win32_PnPEntity WHERE PNPClass = 'Portable Devices'");
            using var col = searcher.Get();
            foreach (ManagementObject _ in col) return true;
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static List<DeviceInfo> GetMtpDevicesCore()
    {
        var result = new List<DeviceInfo>();
        object? manager = null;
        try
        {
            manager = WpdCom.CreateInstance<IPortableDeviceManager>(WpdClsid.PortableDeviceManager);
            var mgr = (IPortableDeviceManager)manager;

            int hr = mgr.RefreshDeviceList();
            if (HResults.Failed(hr)) return result;

            uint count = 0;
            hr = mgr.GetDevices(IntPtr.Zero, ref count);
            if (HResults.Failed(hr) || count == 0) return result;
            if (count > 1000) count = 1000; // 防御：异常数量

            // 分配原生指针数组，由 WPD 填充 CoTaskMem 字符串（设备 ID）
            IntPtr ptrArray = Marshal.AllocCoTaskMem((int)count * IntPtr.Size);
            try
            {
                for (int i = 0; i < count; i++)
                    Marshal.WriteIntPtr(ptrArray, i * IntPtr.Size, IntPtr.Zero);

                hr = mgr.GetDevices(ptrArray, ref count);
                if (HResults.Failed(hr)) return result;

                for (int i = 0; i < count; i++)
                {
                    IntPtr p = Marshal.ReadIntPtr(ptrArray, i * IntPtr.Size);
                    if (p == IntPtr.Zero) continue;
                    string? id;
                    try { id = Marshal.PtrToStringUni(p); }
                    finally { Marshal.FreeCoTaskMem(p); }
                    if (string.IsNullOrEmpty(id)) continue;

                    string name = GetDeviceName(mgr, id, friendly: true);
                    if (string.IsNullOrWhiteSpace(name))
                        name = GetDeviceName(mgr, id, friendly: false);
                    if (string.IsNullOrWhiteSpace(name))
                        name = "便携设备";

                    // 若同一握手在 ADB 中也可见（安卓手机同时开 MTP+USB调试），
                    // WPD 只报便携设备，ADB 仍会额外枚举 → 不冲突
                    result.Add(new DeviceInfo
                    {
                        Id = id,
                        Name = name,
                        Description = id,
                        Kind = DeviceKind.MtpDevice
                    });
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptrArray);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Device", $".NET 无 Windows 便携设备 WPD 枚举失败：{ex}");
        }
        finally
        {
            if (manager is not null) Marshal.ReleaseComObject(manager);
        }
        return result;
    }

    // ------------------------------------------------------------------
    // ADB 安卓设备（手机/平板）——通过 ADB 枚举，绕开 WPD/MTP 原生层崩溃
    // ------------------------------------------------------------------
    private static List<DeviceInfo> GetAdbDevices()
    {
        var result = new List<DeviceInfo>();
        string? adbPath;
        try { adbPath = AdbSession.LocateAdb(AppSettings.Current.AdbPath); }
        catch { return result; }
        if (adbPath == null) return result; // 未安装/未配置 adb → 静默跳过

        try
        {
            var serials = AdbSession.ListDevices(adbPath);
            foreach (var serial in serials)
            {
                try
                {
                    string model = AdbSession.GetModel(adbPath, serial);
                    var roots = AdbSession.GetStorageRoots(adbPath, serial);
                    string rootPath = roots.FirstOrDefault() ?? "/sdcard";

                    long? total = null, free = null;
                    try
                    {
                        var st = AdbSession.GetStorageStats(adbPath, serial, rootPath);
                        if (st.Error.Length == 0) { total = st.Total; free = st.Free; }
                    }
                    catch { }

                    result.Add(new DeviceInfo
                    {
                        Id = serial,
                        Name = string.IsNullOrWhiteSpace(model) ? "安卓设备 (ADB)" : model,
                        Description = $"ADB：{serial}",
                        Kind = DeviceKind.AndroidAdb,
                        RootPath = rootPath,
                        AccessPath = serial,
                        TotalBytes = total,
                        FreeBytes = free
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Device", $"ADB 设备 {serial} 详情读取失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Device", $"ADB 设备枚举失败：{ex.Message}");
        }
        return result;
    }

    /// <summary>读取设备的友好名称或描述（先用名称，名称缺失时用描述）。</summary>
    private static string GetDeviceName(IPortableDeviceManager mgr, string id, bool friendly)
    {
        try
        {
            uint len = 0;
            int hr = friendly
                ? mgr.GetDeviceFriendlyName(id, null, ref len)
                : mgr.GetDeviceDescription(id, null, ref len);
            if (HResults.Failed(hr) || len == 0) return "";
            var sb = new StringBuilder((int)len + 1);
            hr = friendly
                ? mgr.GetDeviceFriendlyName(id, sb, ref len)
                : mgr.GetDeviceDescription(id, sb, ref len);
            if (HResults.Failed(hr)) return "";
            return sb.ToString().Trim();
        }
        catch { return ""; }
    }
}
