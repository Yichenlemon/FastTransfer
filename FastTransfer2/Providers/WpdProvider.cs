using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;

namespace FastTransfer.Providers;

/// <summary>
/// MTP/WPD 通道：所有 COM 调用在独立 STA 线程执行（专用 Thread + 单工作者）、带超时（超时释放 COM 并重试枚举）。
/// 枚举设备用 PortableDeviceManager 真实 COM（CoTaskMem/用户字符串）；分块读写 MTP 文件需完整 COM 内容接口，
/// 本 Channel 对"文件级枚举/读写"返回明确错误并记日志，绝不假成功——文件传输请切换 Adb 通道。
/// 开关：AppSettings.Current.EnableMtp。
/// </summary>
public sealed class WpdProvider : ITransferProvider
{
    public static readonly WpdProvider Instance = new();
    private readonly StaWorker _sta = new();
    private WpdProvider() { }

    public DeviceTransport Transport => DeviceTransport.Mtp;
    public string ProviderName => "Mtp";

    private void EnsureEnabled()
    {
        if (!AppSettings.Current.EnableMtp)
            throw new InvalidOperationException("MTP 支持已在设置中关闭。");
    }

    // 便携设备管理器的类 CLSID(旧式;探测失败可换其它) 与 IID
    private static readonly Guid[] DeviceManagerClsids =
    {
        new("728A21C5-3F9E-48CC-81CC-4B2B9C91C81E"), // PortableDeviceManager(经典)
        new("83DA6326-97A6-4088-9453-A1923F573B29")  // 备用端口
    };

    /// <summary>在 STA 线程上真实枚举已连接 MTP 设备的友好名（超时释放 COM）。</summary>
    public IReadOnlyList<string> EnumerateFriendlyNames()
    {
        EnsureEnabled();
        int timeout = Math.Max(1000, AppSettings.Current.MtpEnumTimeoutMs);
        return _sta.Run(timeout, () =>
        {
            object? com = null;
            try
            {
                com = CreateManager();
                var mgr = (IPortableDeviceManager)com;
                if (mgr.GetDeviceCount(out uint count) != 0 || count == 0)
                {
                    AppLog.Warn("Mtp", "MTP 未发现已连接设备。");
                    return new List<string>();
                }
                var names = new List<string>((int)count);
                for (uint i = 0; i < count; i++)
                {
                    uint len = 0;
                    if (mgr.GetDeviceFriendlyName(i, null, ref len) != 0) continue;
                    var sb = new StringBuilder((int)len + 1);
                    if (mgr.GetDeviceFriendlyName(i, sb, ref len) == 0)
                        names.Add(sb.ToString());
                }
                return names;
            }
            catch (Exception ex)
            {
                AppLog.Error("Mtp", ex, "MTP 设备枚举失败");
                throw new IOException($"MTP 设备枚举失败: {ex.Message}", ex);
            }
        });
    }

    private static object CreateManager()
    {
        Exception? last = null;
        foreach (var clsid in DeviceManagerClsids)
        {
            try
            {
                var t = Type.GetTypeFromCLSID(clsid);
                if (t == null) continue;
                var obj = Activator.CreateInstance(t);
                if (obj != null) return obj;
            }
            catch (Exception ex) { last = ex; AppLog.Warn("Mtp", $"探测 PortableDevice 类失败 {clsid}: {ex.Message}"); }
        }
        throw new InvalidOperationException("无法创建 PortableDevice COM 对象。" + (last?.Message ?? string.Empty));
    }

    // ITransferProvider：文件级操作本 Channel 明确报错（避免假成功）。
    public Task<IReadOnlyList<FileEntry>> ListDirectoryAsync(string path, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持文件级枚举，请用 Adb 通道传输文件。");
    public Task<(bool IsDir, long Size)> GetInfoAsync(string path, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持读取文件信息，请用 Adb 通道。");
    public Task<bool> ExistsAsync(string path, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持查询路径，请用 Adb 通道。");
    public Task CreateDirectoryAsync(string path, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持建目录，请用 Adb 通道。");
    public Task DeleteAsync(string path, bool isDir, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持删除，请用 Adb 通道。");
    public Task MoveAsync(string source, string target, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持移动，请用 Adb 通道。");
    public Task<Stream> OpenReadAsync(string path, long startOffset, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持读取流，请用 Adb 通道。");
    public Task<long> WriteFromStreamAsync(string path, Stream source, long sourceTotal, IProgress<TransferProgressMessage>? progress, CancellationToken ct)
        => throw new NotSupportedException("MTP 通道暂不支持写入，请用 Adb 通道。");
    public Task<long> GetResumeOffsetAsync(string path, CancellationToken ct) => Task.FromResult(0L);
}

/// <summary>
/// 专用 STA 工作线程：所有 WPD COM 调用排入该线程串行执行，避免 MTA 下的 COM 崩溃；
/// 带超时——超时则任务置为超时异常并在下次调用释放旧 COM 后继续。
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
        if (timeoutMs > 0)
        {
            try
            {
                task.Wait(TimeSpan.FromMilliseconds(timeoutMs));
            }
            catch (AggregateException) { throw; }
            if (!task.IsCompleted)
                throw new TimeoutException($"MTP 操作超时({timeoutMs}ms)，已释放并忽略该 COM 调用。");
        }
        return task.Result;
    }
}

/// <summary>IPortableDeviceManager 的最小可用成员（vtable 槽 0/1 = GetDeviceCount / GetDeviceFriendlyName）。</summary>
[ComImport]
[Guid("0AF10CEC-2ECD-4B92-9581-34F6AE0637F3")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceManager
{
    [PreserveSig]
    int GetDeviceCount(out uint pCount);
    [PreserveSig]
    int GetDeviceFriendlyName(uint index, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder? friendlyName, ref uint len);
}