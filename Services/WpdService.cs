using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FastTransfer.Models;
using FastTransfer.Services;

namespace FastTransfer.Services;

/// <summary>
/// MTP/WPD 设备真实枚举（Windows 专用；受 <see cref="AppSettings.EnableMtp"/> 开关控制）。
/// - 所有 COM 调用在独立 STA 线程执行（专用 Thread + SetApartmentState(STA) + 单工作者队列）+ 超时；
///   超时释放 COM 调用的等待，改为在下次枚举重试，避免 MTA 下 COM 崩溃。
/// - 用 CoCreateInstance（Type.GetTypeFromCLSID + Activator）探测 PortableDevice 管理器 CLSID
///   （官方 {0AF10CEC-2ECD-4B92-9581-34F6AE0637F3} 与可能的旧版本），枚举设备并以
///   IPortableDeviceManager.GetDeviceFriendlyName 读取友好名。
/// - 容量：完整 WPD 容量读取涉及 IPortableDevice+Content COM（interop 工作量大且不保证成功），
///   本 Service 对每台 MTP 设备产出"真实但明确"的 Device：容量标记 unknown（不造假），并记录。
/// </summary>
public sealed class WpdService
{
    public static readonly WpdService Current = new();
    private readonly StaWorker _sta = new();
    private WpdService() { }

    /// <summary>管理器类 CLSID：官方 PortableDeviceManager 与可能的历史变体。</summary>
    private static readonly Guid[] ManagerClsids =
    {
        new("0AF10CEC-2ECD-4B92-9581-34F6AE0637F3"), // CLSID_PortableDeviceManager
        new("83DA6326-97A6-4088-9453-A1923F573B29")  // 备用探测
    };

    /// <summary>在独立 STA 线程上真实枚举已连接 MTP 设备。开关关闭时返回空列表。</summary>
    public IReadOnlyList<Device> EnumerateDevices()
    {
        if (!AppSettings.Current.EnableMtp) return new List<Device>();
        int timeout = Math.Max(1000, AppSettings.Current.MtpEnumTimeoutMs);
        return _sta.Run(timeout, () =>
        {
            object? com = null;
            try
            {
                com = CreateManager();
                var mgr = (IPortableDeviceManager)com;
                var list = new List<Device>();

                uint count = 0;
                if (mgr.GetDevices(IntPtr.Zero, ref count) != 0 || count == 0)
                {
                    AppLog.Info("Mtp", "WPD 未发现已连接的 MTP 设备。");
                    return list;
                }

                nint arr = Marshal.AllocCoTaskMem((int)count * IntPtr.Size);
                try
                {
                    var local = count;
                    if (mgr.GetDevices(arr, ref local) != 0) return list;
                    for (int i = 0; i < count; i++)
                    {
                        nint pidPtr = Marshal.ReadIntPtr(arr, i * IntPtr.Size);
                        if (pidPtr == IntPtr.Zero) continue;
                        string pnp;
                        try { pnp = Marshal.PtrToStringUni(pidPtr) ?? string.Empty; }
                        finally { Marshal.FreeCoTaskMem(pidPtr); }
                        if (string.IsNullOrWhiteSpace(pnp)) continue;

                        var name = GetFriendlyName(mgr, pnp);
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            var vendor = GetDescription(mgr, pnp);
                            name = string.IsNullOrWhiteSpace(vendor) ? pnp : vendor;
                        }
                        if (string.IsNullOrWhiteSpace(name)) name = "MTP 设备";

                        list.Add(new Device
                        {
                            Serial = pnp,
                            Transport = DeviceTransport.Mtp,
                            Name = name,
                            IsAuthorized = AppSettings.Current.EnableMtp,
                            IsConnected = true,
                            // 容量未知：WPD 容量读取需完整 Content COM interop，绝不凭空填容量/路径。
                            TotalBytes = 0,
                            FreeBytes = 0,
                            RootPath = string.Empty
                        });

                        AppLog.Info("Mtp", $"MTP 设备: {name} ({pnp})，容量未读取(unknown)。");
                    }
                }
                finally { Marshal.FreeCoTaskMem(arr); }

                return list;
            }
            catch (Exception ex)
            {
                AppLog.Error("Mtp", ex, "MTP 设备枚举失败");
                throw new IOException("MTP/WPD 枚举失败: " + ex.Message, ex);
            }
            finally
            {
                if (com is IDisposable disp) { try { disp.Dispose(); } catch { } }
                else if (com != null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
            }
        });
    }

    private static string GetFriendlyName(IPortableDeviceManager mgr, string pnp)
    {
        uint len = 0;
        if (mgr.GetDeviceFriendlyName(pnp, null, ref len) != 0 || len == 0) return string.Empty;
        var sb = new StringBuilder((int)len);
        return mgr.GetDeviceFriendlyName(pnp, sb, ref len) == 0 ? sb.ToString().Trim() : string.Empty;
    }

    private static string GetDescription(IPortableDeviceManager mgr, string pnp)
    {
        uint len = 0;
        if (mgr.GetDeviceDescription(pnp, null, ref len) != 0 || len == 0) return string.Empty;
        var sb = new StringBuilder((int)len);
        return mgr.GetDeviceDescription(pnp, sb, ref len) == 0 ? sb.ToString().Trim() : string.Empty;
    }

    private static object CreateManager()
    {
        Exception? last = null;
        foreach (var clsid in ManagerClsids)
        {
            try
            {
                var t = Type.GetTypeFromCLSID(clsid);
                if (t == null) continue;
                var obj = Activator.CreateInstance(t);
                if (obj != null) return obj;
            }
            catch (Exception ex)
            {
                last = ex;
                AppLog.Warn("Mtp", $"探测 PortableDevice 管理器失败 {clsid}: {ex.Message}");
            }
        }
        throw new InvalidOperationException("无法创建 PortableDevice COM 管理器。" + (last?.Message ?? string.Empty));
    }
}

/// <summary>
/// 专用 STA 工作线程：所有 WPD COM 调用排入该线程串行执行，避免 MTA 的 COM 崩溃；
/// 带超时——超时则本次等待抛超时异常，忽略并释放该 COM 调用，下次枚举重新走 STA。
/// </summary>
internal sealed class StaWorker
{
    private readonly Thread _thread;
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();

    public StaWorker()
    {
        _thread = new Thread(Loop) { Name = "MtpStaWorker", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Loop()
    {
        try { foreach (var a in _queue.GetConsumingEnumerable()) a(); }
        catch { /* 线程结束 */ }
    }

    public T Run<T>(int timeoutMs, Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { tcs.TrySetResult(func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        var task = tcs.Task;
        if (!task.Wait(TimeSpan.FromMilliseconds(timeoutMs)))
            throw new TimeoutException($"MTP 枚举超时({timeoutMs}ms)，已释放并忽略该 COM 调用。");
        return task.Result;
    }
}

/// <summary>IPortableDeviceManager 最小可用成员（vtable 槽：IUnknown(0-2) → GetDevices(3) → RefreshDeviceList(4) → GetDeviceFriendlyName(5) → GetDeviceDescription(6)）。</summary>
[ComImport]
[Guid("A1567595-4C2F-4574-A6FA-ECEF917B9A40")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceManager
{
    /// <summary>第一次传 IntPtr.Zero 取数量；第二次传已分配的 IntPtr 数组（COM 用 CoTaskMemAlloc 分配各字符串）。</summary>
    [PreserveSig]
    int GetDevices(IntPtr pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
    [PreserveSig]
    int RefreshDeviceList();
    [PreserveSig]
    int GetDeviceFriendlyName(string pszPnPDeviceID, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder? pDeviceFriendlyName, ref uint pcchDeviceFriendlyName);
    [PreserveSig]
    int GetDeviceDescription(string pszPnPDeviceID, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder? pDeviceDescription, ref uint pcchDeviceDescription);
}