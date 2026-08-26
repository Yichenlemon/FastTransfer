using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FastTransfer.Models;
using FastTransfer.Services.Wpd;

namespace FastTransfer.Services;

/// <summary>
/// WPD 专用 STA 执行器：所有 PortableDevice 相关 COM 调用统一封送到本线程串行执行。
/// WPD provider（尤其 MTP 厂商驱动）对跨线程使用极不稳定，会在原生层触发
/// 0xc0000005 访问冲突。此执行器保证设备对象永远只在同一 COM 单元被访问。
/// </summary>
internal static class WpdSta
{
    private static readonly object Gate = new();
    private static readonly Queue<Action> Queue = new();
    private static bool _threadStarted;
    [ThreadStatic]
    private static bool _isWpdThread;

    /// <summary>在线程启动时初始化 COM 为 STA 公寓。</summary>
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    private const uint COINIT_APARTMENTTHREADED = 0x2;

    /// <summary>当前线程是否为 WPD-STA 线程（用于重入保护，防止嵌套调用死锁）。</summary>
    public static bool IsWpdThread => _isWpdThread;

    public static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_threadStarted) return;
            _threadStarted = true;
            var t = new Thread(Pump) { IsBackground = true, Name = "WPD-STA" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }

    /// <summary>在 STA 线程同步执行动作，异常原样抛给调用方。已在 STA 线程则直接执行（重入）。</summary>
    public static void Run(Action action)
    {
        if (_isWpdThread) { action(); return; }
        EnsureStarted();
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try { action(); tcs.TrySetResult(null); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        tcs.Task.GetAwaiter().GetResult();
    }

    /// <summary>在 STA 线程同步执行返回值的动作，异常原样抛给调用方。</summary>
    public static T Run<T>(Func<T> func)
    {
        if (_isWpdThread) return func();
        EnsureStarted();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try { tcs.TrySetResult(func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task.GetAwaiter().GetResult();
    }

    private static void Enqueue(Action item)
    {
        lock (Gate)
        {
            Queue.Enqueue(item);
            Monitor.Pulse(Gate);
        }
    }

    private static void Pump()
    {
        _isWpdThread = true;
        try { CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED); }
        catch { }
        try
        {
            while (true)
            {
                Action? item;
                lock (Gate)
                {
                    while (Queue.Count == 0) Monitor.Wait(Gate);
                    item = Queue.Dequeue();
                }
                try { item(); }
                catch { /* 异常已通过 TCS 传递，这里仅兜底 */ }
            }
        }
        finally
        {
            try { CoUninitialize(); } catch { }
            _isWpdThread = false;
        }
    }
}

/// <summary>
/// 单个 MTP 设备的会话封装：打开设备、获取存储根、创建目录、写入文件。
/// 注意：所有 COM 调用必须在同一线程（同一 COM 单元）执行，由 CopyEngine 保证。
/// </summary>
public sealed class MtpSession : IDisposable
{
    private const ushort VT_LPWSTR = 31;

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    private IPortableDevice? _device;
    private IPortableDeviceContent? _content;
    private IPortableDeviceProperties? _properties;

    /// <summary>目录查找缓存：(父ID, 名称) → 对象ID。会话内有效。</summary>
    private readonly Dictionary<(string Parent, string Name), string> _folderCache = new();

    public string DeviceId { get; }
    public string RootObjectId { get; private set; } = "DEVICE";

    public MtpSession(string deviceId) => DeviceId = deviceId;

    // ------------------------------------------------------------------
    // 打开 / 关闭
    // ------------------------------------------------------------------
    public void Open() => WpdSta.Run(OpenCore);

    private void OpenCore()
    {
        var clientInfo = CreateValues();
        WpdCom.ThrowIfFailed(clientInfo.SetStringValue(ref WpdPKey.WPD_CLIENT_NAME, "FastTransfer"), "设置客户端名称");
        WpdCom.ThrowIfFailed(clientInfo.SetUnsignedIntegerValue(ref WpdPKey.WPD_CLIENT_MAJOR_VERSION, 1), "设置主版本");
        WpdCom.ThrowIfFailed(clientInfo.SetUnsignedIntegerValue(ref WpdPKey.WPD_CLIENT_MINOR_VERSION, 0), "设置次版本");
        WpdCom.ThrowIfFailed(clientInfo.SetUnsignedIntegerValue(ref WpdPKey.WPD_CLIENT_REVISION, 0), "设置修订号");

        // CLSID_PortableDevice 在不同 Windows 版本注册值不同（标准桌面 8648c3342a1b，IoT/OEM 为 864848f0f404），
        // 使用自动探测的工厂方法创建，避免 80040154 未注册错误
        _device = WpdCom.CreatePortableDevice();
        int hr = _device.Open(DeviceId, clientInfo);
        if (HResults.Failed(hr))
            throw new COMException($"无法打开设备，HRESULT = 0x{hr:X8}", hr);

        hr = _device.Content(out _content);
        if (HResults.Failed(hr)) throw new COMException($"无法获取设备内容接口，HRESULT = 0x{hr:X8}", hr);
        hr = _content.Properties(out _properties);
        if (HResults.Failed(hr)) throw new COMException($"无法获取设备属性接口，HRESULT = 0x{hr:X8}", hr);

        RootObjectId = FindRootStorageId();
        _folderCache.Clear();
    }

    private string FindRootStorageId()
    {
        try
        {
            int hr = _device!.Capabilities(out var cap);
            if (HResults.Failed(hr)) return "DEVICE";
            var storageCategory = WpdFunctionalCategory.Storage;
            hr = cap.GetFunctionalObjects(ref storageCategory, out var collection);
            if (HResults.Failed(hr)) return "DEVICE";
            uint count = 0;
            collection.GetCount(ref count);
            for (uint i = 0; i < count; i++)
            {
                var pv = new PropVariant();
                hr = collection.GetAt(i, ref pv);
                if (HResults.Succeeded(hr) && pv.vt == VT_LPWSTR && pv.pwszVal != IntPtr.Zero)
                {
                    string? id = Marshal.PtrToStringUni(pv.pwszVal);
                    PropVariantClear(ref pv);
                    if (!string.IsNullOrEmpty(id)) return id;
                }
                else if (HResults.Succeeded(hr))
                {
                    PropVariantClear(ref pv);
                }
            }
            return "DEVICE";
        }
        catch { return "DEVICE"; }
    }

    // ------------------------------------------------------------------
    // 枚举 / 对象信息
    // ------------------------------------------------------------------
    /// <summary>列出指定父目录下的所有条目（文件 + 文件夹）。</summary>
    public IReadOnlyList<MtpEntry> ListDirectory(string parentId) => WpdSta.Run(() => ListDirectoryCore(parentId));

    private IReadOnlyList<MtpEntry> ListDirectoryCore(string parentId)
    {
        var items = new List<MtpEntry>();
        int hr = _content!.EnumObjects(0, parentId, null, out var enumerator);
        if (HResults.Failed(hr)) return items;

        try
        {
            var ids = new string[64];
            while (true)
            {
                uint fetched = 0;
                hr = enumerator.Next((uint)ids.Length, ids, out fetched);
                if (HResults.Failed(hr) || fetched == 0) break;
                for (uint i = 0; i < fetched; i++)
                {
                    string? id = ids[i];
                    if (string.IsNullOrEmpty(id)) continue;
                    var entry = GetObjectInfo(id);
                    if (entry != null) items.Add(entry);
                }
                if (fetched < ids.Length) break;
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }

        // 文件夹在前、按名称排序，保证稳定展示
        return items
            .OrderByDescending(x => x.IsFolder)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>读取单个对象的名称 / 是否文件夹 / 大小。</summary>
    private MtpEntry? GetObjectInfo(string objectId)
    {
        try
        {
            int hr = _properties!.GetValues(objectId, null, out var values);
            if (HResults.Failed(hr)) return null;

            string? name = null;
            hr = values.GetStringValue(ref WpdPKey.WPD_OBJECT_NAME, out name);
            if (HResults.Failed(hr)) name = null;

            Guid fmt = default;
            bool hasFmt = HResults.Succeeded(values.GetGuidValue(ref WpdPKey.WPD_OBJECT_FORMAT, out fmt));

            ulong size = 0;
            bool hasSize = HResults.Succeeded(values.GetUnsignedLargeIntegerValue(ref WpdPKey.WPD_OBJECT_SIZE, out size));

            bool isFolder = !hasFmt || fmt == WpdFormats.Association;
            if (string.IsNullOrWhiteSpace(name)) name = "<未命名>";

            return new MtpEntry
            {
                ObjectId = objectId,
                Name = name,
                IsFolder = isFolder,
                Size = hasSize ? (long)size : 0
            };
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------
    // 读取文件（设备 → 本机）
    // ------------------------------------------------------------------
    /// <summary>把设备上的对象读取并写入本地文件。用于设备→本机方向。</summary>
    public void ReadFile(string objectId, long fileSize, string localDestPath,
        int bufferSize, Action<long>? onProgress, CancellationToken ct)
        => WpdSta.Run(() => ReadFileCore(objectId, fileSize, localDestPath, bufferSize, onProgress, ct));

    private void ReadFileCore(string objectId, long fileSize, string localDestPath,
        int bufferSize, Action<long>? onProgress, CancellationToken ct)
    {
        int hr = _content!.Transfer(out var resources);
        if (HResults.Failed(hr))
            throw new COMException($"无法获取传输接口，HRESULT = 0x{hr:X8}", hr);

        uint optimal = 0;
        var dflt = WpdPKey.WPD_RESOURCE_DEFAULT;
        const uint STGM_READ = 0;
        try
        {
            hr = resources.GetStream(objectId, ref dflt, STGM_READ, ref optimal, out var stream);
            if (HResults.Failed(hr))
                throw new COMException($"无法打开设备文件流，HRESULT = 0x{hr:X8}", hr);

            int chunk = (int)Math.Max(optimal, 1u);
            if (chunk < 16 * 1024) chunk = 16 * 1024;
            if (bufferSize > 0) chunk = bufferSize;

            try
            {
                var buffer = new byte[chunk];
                string dir = Path.GetDirectoryName(localDestPath)!;
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                using var dst = File.Create(localDestPath);
                long total = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    hr = stream.Read(buffer, chunk, out int read);
                    if (HResults.Failed(hr))
                        throw new COMException($"从设备读取数据失败，HRESULT = 0x{hr:X8}", hr);
                    if (read <= 0) break;
                    dst.Write(buffer, 0, read);
                    total += read;
                    onProgress?.Invoke(read);

                    // 已写满声明大小即停止，避免某些设备流不主动返回 0
                    if (fileSize > 0 && total >= fileSize) break;
                }
                dst.Flush(true);
            }
            finally
            {
                Marshal.ReleaseComObject(stream);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(resources);
        }
    }

    // ------------------------------------------------------------------
    // 设备内 复制 / 移动
    // ------------------------------------------------------------------
    /// <summary>设备内复制一个或多个对象到目标文件夹。</summary>
    public void CopyObjects(IReadOnlyList<string> objectIds, string destinationFolderId)
        => WpdSta.Run(() => DeviceObjectManager(objectIds, destinationFolderId, WpdObjectMgmt.WPD_COMMAND_OBJECT_MANAGEMENT_COPY_OBJECTS));

    /// <summary>设备内移动一个或多个对象到目标文件夹。</summary>
    public void MoveObjects(IReadOnlyList<string> objectIds, string destinationFolderId)
        => WpdSta.Run(() => DeviceObjectManager(objectIds, destinationFolderId, WpdObjectMgmt.WPD_COMMAND_OBJECT_MANAGEMENT_MOVE_OBJECTS));

    private void DeviceObjectManager(IReadOnlyList<string> objectIds, string destinationFolderId, PropertyKey command)
    {
        if (objectIds.Count == 0) return;

        var ids = CreateCollection();
        var pv = new PropVariant();
        try
        {
            foreach (var id in objectIds)
            {
                // 注意：PROPVARIANT 的 VT_LPWSTR 内存必须由 CoTaskMemAlloc 分配，
                // 否则 PropVariantClear 用 CoTaskMemFree 释放时会跨堆释放导致 0xc0000005。
                // 绝不能用 Marshal.StringToBSTR（SysAllocString 堆）。
                pv.vt = VT_LPWSTR;
                pv.pwszVal = Marshal.StringToCoTaskMemUni(id);
                int hr = ids.Add(ref pv);
                PropVariantClear(ref pv);   // Add 会深拷贝，这里释放本地的临时缓冲
                if (HResults.Failed(hr)) throw new COMException($"添加对象失败，HRESULT = 0x{hr:X8}", hr);
            }

            var parameters = CreateValues();
            try
            {
                WpdCom.ThrowIfFailed(parameters.SetIPortableDevicePropVariantCollectionValue(
                    ref WpdObjectMgmt.WPD_PROPERTY_OBJECT_MANAGEMENT_OBJECT_IDS, ids), "设置对象集合");
                WpdCom.ThrowIfFailed(parameters.SetStringValue(
                    ref WpdObjectMgmt.WPD_PROPERTY_OBJECT_MANAGEMENT_DESTINATION_FOLDER_OBJECT_ID,
                    destinationFolderId), "设置目标文件夹");

                int hr = _device!.SendCommand(0, parameters, out var results);
                if (HResults.Failed(hr))
                    throw new COMException($"设备内操作失败，HRESULT = 0x{hr:X8}", hr);
                Marshal.ReleaseComObject(results!);
            }
            finally
            {
                Marshal.ReleaseComObject(parameters);
            }
        }
        finally
        {
            PropVariantClear(ref pv);
            Marshal.ReleaseComObject(ids);
        }
    }

    private static IPortableDevicePropVariantCollection CreateCollection()
        => WpdCom.CreateInstance<IPortableDevicePropVariantCollection>(WpdClsid.PortableDevicePropVariantCollection);

    // ------------------------------------------------------------------
    // 目录相关
    // ------------------------------------------------------------------
    /// <summary>确保目标目录存在，返回其对象 ID。</summary>
    public string EnsureFolder(string parentId, string name) => WpdSta.Run(() => EnsureFolderCore(parentId, name));

    private string EnsureFolderCore(string parentId, string name)
    {
        var key = (parentId, name);
        if (_folderCache.TryGetValue(key, out var cached)) return cached;

        // 尝试创建
        var values = CreateValues();
        WpdCom.ThrowIfFailed(values.SetStringValue(ref WpdPKey.WPD_OBJECT_PARENT_ID, parentId), "设置父目录");
        WpdCom.ThrowIfFailed(values.SetStringValue(ref WpdPKey.WPD_OBJECT_NAME, name), "设置目录名");
        var assocGuid = WpdFormats.Association;
        var folderGuid = WpdContentType.Folder;
        WpdCom.ThrowIfFailed(values.SetGuidValue(ref WpdPKey.WPD_OBJECT_FORMAT, ref assocGuid), "设置目录格式");
        WpdCom.ThrowIfFailed(values.SetGuidValue(ref WpdPKey.WPD_OBJECT_CONTENT_TYPE, ref folderGuid), "设置目录类型");

        int hr = _content!.CreateObjectWithPropertiesOnly(values, out string newId);
        if (HResults.Succeeded(hr) && !string.IsNullOrEmpty(newId))
        {
            _folderCache[key] = newId;
            return newId;
        }

        if (hr == HResults.WPD_E_OBJECT_ALREADY_EXISTS || HResults.Failed(hr))
        {
            // 已存在或创建失败 → 查找现有对象
            string? existing = FindChild(parentId, name);
            if (existing != null)
            {
                _folderCache[key] = existing;
                return existing;
            }
        }

        if (HResults.Failed(hr))
            throw new COMException($"创建目录 {name} 失败，HRESULT = 0x{hr:X8}", hr);

        return newId;
    }

    /// <summary>在指定父目录下查找同名对象（文件或目录）。</summary>
    public string? FindChild(string parentId, string name) => WpdSta.Run(() => FindChildCore(parentId, name));

    private string? FindChildCore(string parentId, string name)
    {
        try
        {
            int hr = _content!.EnumObjects(0, parentId, null, out var enumerator);
            if (HResults.Failed(hr)) return null;

            var ids = new string[32];
            while (true)
            {
                uint fetched = 0;
                hr = enumerator.Next((uint)ids.Length, ids, out fetched);
                if (HResults.Failed(hr) || fetched == 0) break;
                for (uint i = 0; i < fetched; i++)
                {
                    string? childId = ids[i];
                    if (childId == null) continue;
                    string? childName = GetObjectName(childId);
                    if (string.Equals(childName, name, StringComparison.OrdinalIgnoreCase))
                        return childId;
                }
                if (fetched < ids.Length) break;
            }
            return null;
        }
        catch { return null; }
    }

    private string? GetObjectName(string objectId)
    {
        try
        {
            int hr = _properties!.GetValues(objectId, null, out var values);
            if (HResults.Failed(hr)) return null;
            hr = values.GetStringValue(ref WpdPKey.WPD_OBJECT_NAME, out string name);
            return HResults.Succeeded(hr) ? name : null;
        }
        catch { return null; }
    }

    /// <summary>读取对象大小（字节）；失败返回 -1。</summary>
    public long GetObjectSize(string objectId) => WpdSta.Run(() => GetObjectSizeCore(objectId));

    private long GetObjectSizeCore(string objectId)
    {
        try
        {
            int hr = _properties!.GetValues(objectId, null, out var values);
            if (HResults.Failed(hr)) return -1;
            hr = values.GetUnsignedLargeIntegerValue(ref WpdPKey.WPD_OBJECT_SIZE, out ulong size);
            return HResults.Succeeded(hr) ? (long)size : -1;
        }
        catch { return -1; }
    }

    /// <summary>按对象 ID 确保其可用（根存储或子目录），返回其 ID。</summary>
    public string EnsureFolderById(string objectId)
    {
        // 对于设备内复制/移动，目标通常已是具体目录对象 ID；直接返回
        if (string.IsNullOrEmpty(objectId)) return RootObjectId;
        return objectId;
    }

    /// <summary>读取设备详细信息（厂商 / 型号 / 序号 / 固件 / 描述等，尽力而为）。</summary>
    public DeviceDetails GetDeviceDetails() => WpdSta.Run(GetDeviceDetailsCore);

    private DeviceDetails GetDeviceDetailsCore()
    {
        var d = new DeviceDetails();
        if (_device == null || _properties == null) return d;
        try
        {
            // 查询设备级属性（对象 ID 用 "DEVICE"）
            int hr = _properties.GetValues("DEVICE", null, out var values);
            if (HResults.Failed(hr)) return d;
            try
            {
                ReadIfPresent(values, WpdPKey.WPD_DEVICE_FRIENDLY_NAME, v => d.FriendlyName = v);
            }
            finally
            {
                Marshal.ReleaseComObject(values);
            }
        }
        catch { }

        // 厂商信息通过 SendCommand 的 WPD_COMMAND_GENERAL_GET_DEVICE_INFO 获得（尽力而为）
        try
        {
            var cmd = new PropertyKey { fmtid = new Guid("57D5C6F1-1AEA-43A9-86E2-29E4E3C7D8A1"), pid = 2 };
            var parameters = CreateValues();
            int hr = _device.SendCommand(0, parameters, out var results);
            if (HResults.Succeeded(hr) && results != null)
            {
                try
                {
                    string? s;
                    if (HResults.Succeeded(results.GetStringValue(ref WpdPKey.WPD_DEVICE_MANUFACTURER, out s))) d.Manufacturer = s ?? "";
                    if (HResults.Succeeded(results.GetStringValue(ref WpdPKey.WPD_DEVICE_MODEL, out s))) d.Model = s ?? "";
                    if (HResults.Succeeded(results.GetStringValue(ref WpdPKey.WPD_DEVICE_FIRMWARE_VERSION, out s))) d.FirmwareVersion = s ?? "";
                    if (HResults.Succeeded(results.GetStringValue(ref WpdPKey.WPD_DEVICE_SERIAL_NUMBER, out s))) d.SerialNumber = s ?? "";
                    if (HResults.Succeeded(results.GetStringValue(ref WpdPKey.WPD_DEVICE_DESCRIPTION, out s))) d.Description = s ?? "";
                }
                finally { Marshal.ReleaseComObject(results); }
            }
            Marshal.ReleaseComObject(parameters);
        }
        catch { }

        return d;
    }

    private static void ReadIfPresent(IPortableDeviceValues values, PropertyKey key, Action<string> set)
    {
        try
        {
            if (HResults.Succeeded(values.GetStringValue(ref key, out string v)) && !string.IsNullOrEmpty(v))
                set(v);
        }
        catch { }
    }

    // ------------------------------------------------------------------
    // 写入文件
    // ------------------------------------------------------------------
    /// <summary>把本地文件写入 MTP 设备指定目录。</summary>
    public void WriteFile(string parentId, string fileName, long fileSize, string sourcePath,
        int bufferSize, Action<long>? onProgress, CancellationToken ct)
        => WpdSta.Run(() => WriteFileCore(parentId, fileName, fileSize, sourcePath, bufferSize, onProgress, ct));

    private void WriteFileCore(string parentId, string fileName, long fileSize, string sourcePath,
        int bufferSize, Action<long>? onProgress, CancellationToken ct)
    {
        var values = CreateValues();
        WpdCom.ThrowIfFailed(values.SetStringValue(ref WpdPKey.WPD_OBJECT_PARENT_ID, parentId), "设置父目录");
        WpdCom.ThrowIfFailed(values.SetStringValue(ref WpdPKey.WPD_OBJECT_NAME, fileName), "设置文件名");
        var docFormatGuid = WpdFormats.Document;
        var docContentGuid = WpdContentType.Document;
        WpdCom.ThrowIfFailed(values.SetGuidValue(ref WpdPKey.WPD_OBJECT_FORMAT, ref docFormatGuid), "设置文件格式");
        WpdCom.ThrowIfFailed(values.SetGuidValue(ref WpdPKey.WPD_OBJECT_CONTENT_TYPE, ref docContentGuid), "设置文件类型");
        WpdCom.ThrowIfFailed(values.SetUnsignedLargeIntegerValue(ref WpdPKey.WPD_OBJECT_SIZE, (ulong)Math.Max(0, fileSize)), "设置文件大小");

        uint optimal = 0;
        int hr = _content!.CreateObjectWithPropertiesAndData(values, out var stream, ref optimal, out string cookie);
        if (HResults.Failed(hr))
            throw new COMException($"在设备上创建文件 {fileName} 失败，HRESULT = 0x{hr:X8}", hr);

        int chunk = (int)Math.Max(optimal, 1u);
        if (chunk < 16 * 1024) chunk = 16 * 1024;
        if (bufferSize > 0) chunk = bufferSize;

        try
        {
            using var src = File.OpenRead(sourcePath);
            var buffer = new byte[chunk];
            long remaining = src.Length;
            bool committed = false;
            try
            {
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = src.Read(buffer, 0, (int)Math.Min(chunk, remaining));
                    if (n <= 0) break;
                    hr = stream.Write(buffer, n, out _);
                    if (HResults.Failed(hr))
                        throw new COMException($"写入设备数据失败，HRESULT = 0x{hr:X8}", hr);
                    remaining -= n;
                    onProgress?.Invoke(n);
                }
                hr = stream.Commit(0);
                if (HResults.Failed(hr))
                    throw new COMException($"提交设备数据失败，HRESULT = 0x{hr:X8}", hr);
                committed = true;
            }
            finally
            {
                _ = committed; // 未提交即释放：设备会放弃该对象
            }
        }
        finally
        {
            Marshal.ReleaseComObject(stream);
        }
    }

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------
    private static IPortableDeviceValues CreateValues()
        => WpdCom.CreateInstance<IPortableDeviceValues>(WpdClsid.PortableDeviceValues);

    /// <summary>删除设备上的对象（用于重试前清理残留的半成品文件）。失败静默。</summary>
    public void TryDeleteObject(string objectId) => WpdSta.Run(() => TryDeleteObjectCore(objectId));

    private void TryDeleteObjectCore(string objectId)
    {
        if (string.IsNullOrEmpty(objectId)) return;
        try
        {
            var col = WpdCom.CreateInstance<IPortableDevicePropVariantCollection>(WpdClsid.PortableDevicePropVariantCollection);
            var pv = new PropVariant { vt = VT_LPWSTR, pwszVal = Marshal.StringToCoTaskMemUni(objectId) };
            try
            {
                int hr = col.Add(ref pv);
                if (HResults.Succeeded(hr))
                {
                    const uint PORTABLE_DEVICE_DELETE_WITH_RECURSION = 2;
                    _ = _content!.Delete(PORTABLE_DEVICE_DELETE_WITH_RECURSION, col, out _);
                }
            }
            finally
            {
                PropVariantClear(ref pv);
            }
            Marshal.ReleaseComObject(col);
        }
        catch { }
    }

    /// <summary>删除设备上的对象（用于 UI 删除操作）。失败静默。</summary>
    public bool DeleteItem(string objectId) => WpdSta.Run(() => DeleteItemCore(objectId));

    private bool DeleteItemCore(string objectId)
    {
        if (string.IsNullOrEmpty(objectId)) return false;
        try
        {
            var col = WpdCom.CreateInstance<IPortableDevicePropVariantCollection>(WpdClsid.PortableDevicePropVariantCollection);
            var pv = new PropVariant { vt = VT_LPWSTR, pwszVal = Marshal.StringToCoTaskMemUni(objectId) };
            try
            {
                int hr = col.Add(ref pv);
                if (HResults.Succeeded(hr))
                {
                    const uint PORTABLE_DEVICE_DELETE_WITH_RECURSION = 2;
                    int dr = _content!.Delete(PORTABLE_DEVICE_DELETE_WITH_RECURSION, col, out _);
                    return HResults.Succeeded(dr);
                }
                return false;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }
        catch { return false; }
    }

    public void Dispose() => WpdSta.Run(DisposeCore);

    private void DisposeCore()
    {
        if (_device != null)
        {
            try { _device.Close(); } catch { }
            Marshal.ReleaseComObject(_device);
            _device = null;
        }
        if (_content != null) { Marshal.ReleaseComObject(_content); _content = null; }
        if (_properties != null) { Marshal.ReleaseComObject(_properties); _properties = null; }
        GC.SuppressFinalize(this);
    }
}
