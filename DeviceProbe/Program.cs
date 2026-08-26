using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// ===== 1) WPD 最小 interop（与 FastTransfer 完全一致的签名） =====
[StructLayout(LayoutKind.Sequential)]
public struct PropertyKey { public Guid fmtid; public uint pid; }

[ComImport]
[Guid("a1567595-4c2f-4574-a6fa-ecef917b9a40")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceManager
{
    [PreserveSig]
    int GetDevices(IntPtr pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
    [PreserveSig]
    int RefreshDeviceList();
    [PreserveSig]
    int GetDeviceFriendlyName([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, StringBuilder? pDeviceFriendlyName, ref uint pcchDeviceFriendlyName);
    [PreserveSig]
    int GetDeviceDescription([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, StringBuilder? pDeviceDescription, ref uint pcchDeviceDescription);
}

public static class HResults
{
    public static bool Failed(int hr) => hr < 0;
}

[ComImport]
[Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceProbe { }

public static class WpdClsid
{
    public static readonly Guid PortableDeviceManager = new("0af10cec-2ecd-4b92-9581-34f6ae0637f3");
}

static class Program
{
    static void Log(string msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {msg}");

    static int Main()
    {
        int failures = 0;
        bool hasWpdDevice = false;

        // ---- 1) DriveInfo 可移动磁盘 ----
        Log("===== 第 1 步：DriveInfo.GetDrives() 可移动磁盘 =====");
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                string ready = d.IsReady ? "就绪" : "未就绪";
                Log($"  盘符 {d.Name} 类型={d.DriveType} {ready} 卷标=\"{d.VolumeLabel}\"");
                if (!d.IsReady) continue;
                if (d.DriveType == DriveType.Removable)
                    Log($"    => 可移动磁盘: {d.Name} 容量={d.TotalSize / 1024 / 1024}MB");
            }
            catch (Exception ex) { Log($"  {d.Name} 异常: {ex.Message}"); }
        }

        // ---- 2) 直接 CoCreate WPD PortableDeviceManager ----
        Log("===== 第 2 步：创建 WPD PortableDeviceManager =====");
        object? manager = null;
        try
        {
            Type type = Type.GetTypeFromCLSID(WpdClsid.PortableDeviceManager, true)!;
            manager = Activator.CreateInstance(type)!;
            var mgr = (IPortableDeviceManager)manager;
            Log("  COM 对象创建成功");

            int hr = mgr.RefreshDeviceList();
            Log($"  RefreshDeviceList => HRESULT=0x{hr:X8} ({(HResults.Failed(hr) ? "FAILED" : "OK")})");
            if (HResults.Failed(hr)) failures++;

            uint count = 0;
            hr = mgr.GetDevices(IntPtr.Zero, ref count);
            Log($"  GetDevices(ZERO) => HRESULT=0x{hr:X8}, 设备数={count}");
            if (HResults.Failed(hr)) failures++;

            if (count > 0)
            {
                hasWpdDevice = true;
                // 分配 IntPtr 指针数组（原生内存），每个元素由 WPD 填充为 CoTaskMem 字符串指针
                var ptrArray = Marshal.AllocCoTaskMem((int)count * IntPtr.Size);
                for (int i = 0; i < count; i++) Marshal.WriteIntPtr(ptrArray, i * IntPtr.Size, IntPtr.Zero);
                try
                {
                    hr = mgr.GetDevices(ptrArray, ref count);
                    Log($"  GetDevices(填充) => HRESULT=0x{hr:X8}, 实际={count}");
                    if (HResults.Failed(hr)) failures++;

                    for (int i = 0; i < count; i++)
                    {
                        IntPtr p = Marshal.ReadIntPtr(ptrArray, i * IntPtr.Size);
                        if (p == IntPtr.Zero) { Log($"    [{i}] <空指针>"); continue; }
                        string? id;
                        try { id = Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
                        if (string.IsNullOrEmpty(id)) continue;
                        string name = GetName(mgr, id, friendly: true);
                        if (string.IsNullOrWhiteSpace(name)) name = GetName(mgr, id, friendly: false);
                        Log($"    [{i}] id={id}");
                        Log($"        名称=\"{name}\"");
                    }
                }
                finally { Marshal.FreeCoTaskMem(ptrArray); }
            }
        }
        catch (Exception ex)
        {
            failures++;
            Log($"  WPD 枚举异常（这就是应用里被静默吞掉的错误！）: {ex.GetType().Name}: {ex.Message}");
            Log(ex.ToString());
        }
        finally
        {
            if (manager is not null) Marshal.ReleaseComObject(manager);
        }

        Log($"===== 结束：失败计数={failures}, WPD发现设备={(hasWpdDevice ? "是" : "否")} =====");

        // ---- 3) 探测哪个 CLSID 指向 PortableDeviceApi.dll 且能创建 IPortableDevice 对象 ----
        Log("===== 第 3 步：探测 PortableDevice 类 CLSID =====");
        var clsidCandidates = new[]
        {
            new Guid("728a21c5-3d9e-48d7-9810-8648c3342a1b"), // SDK 头文件标准值
            new Guid("728a21c5-3d9e-48d7-9810-864848f0f404"), // 本机注册表实际值
            new Guid("1649b154-c794-497a-9b03-f3f0121302f3"),
            new Guid("186dd02c-2dec-41b5-a7d4-b59056fade51"),
            new Guid("43232233-8338-4658-ae01-0b4ae830b6b0"),
        };
        foreach (var clsid in clsidCandidates)
        {
            try
            {
                Type t = Type.GetTypeFromCLSID(clsid, true)!;
                object? o = null;
                try { o = Activator.CreateInstance(t); }
                catch (Exception ex) { Log($"  {clsid} 创建失败: {ex.Message}"); continue; }
                if (o == null) { Log($"  {clsid} 创建返回 null"); continue; }
                try
                {
                    var pd = (IPortableDeviceProbe)o;
                    Log($"  {clsid} 创建成功，且支持 IPortableDevice 接口");
                }
                catch (Exception ex)
                {
                    Log($"  {clsid} 创建成功但不是 IPortableDevice: {ex.Message}");
                }
                finally { Marshal.ReleaseComObject(o); }
            }
            catch (Exception ex) { Log($"  {clsid} Type 创建失败: {ex.Message}"); }
        }

        return failures == 0 ? 0 : 1;
    }

    static string GetName(IPortableDeviceManager mgr, string id, bool friendly)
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
        catch (Exception ex) { return $"<异常:{ex.Message}>"; }
    }
}