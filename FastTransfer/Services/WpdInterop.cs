using System;
using System.Runtime.InteropServices;
using System.Text;

namespace FastTransfer.Services.Wpd;

// ============================================================================
//  Windows Portable Devices (WPD) COM interop — hand-written, vtable-exact.
//  Signatures verified against PortableDeviceApi.h / PortableDeviceTypes.h
//  from the Windows 10 SDK.
// ============================================================================

[StructLayout(LayoutKind.Sequential)]
public struct PropertyKey
{
    public Guid fmtid;
    public uint pid;
}

/// <summary>Minimal PROPVARIANT covering VT_LPWSTR (used for Delete collections).</summary>
[StructLayout(LayoutKind.Explicit)]
public struct PropVariant
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(2)] public ushort wReserved1;
    [FieldOffset(4)] public ushort wReserved2;
    [FieldOffset(6)] public ushort wReserved3;
    [FieldOffset(8)] public IntPtr pwszVal;
}

public static class HResults
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int WPD_E_OBJECT_ALREADY_EXISTS = unchecked((int)0x802A0000);
    public const int WPD_E_OBJECT_NOT_FOUND = unchecked((int)0x802A0005);
    public const int WPD_E_DEVICE_NOT_OPEN = unchecked((int)0x802A0069);
    public const int WPD_E_DEVICE_IS_BUSY = unchecked((int)0x802A0082);
    public const int ERROR_ACCESS_DENIED = unchecked((int)0x80070005);
    public const int ERROR_FILE_NOT_FOUND = unchecked((int)0x80070002);
    public const int ERROR_DEVICE_REMOVED = unchecked((int)0x8007014F);
    public const int ERROR_DEVICE_NOT_CONNECTED = unchecked((int)0x8007048F);

    public static bool Succeeded(int hr) => hr >= 0;
    public static bool Failed(int hr) => hr < 0;
}

internal static class WpdCom
{
    /// <summary>Create a COM class instance by CLSID.</summary>
    public static T CreateInstance<T>(Guid clsid)
        where T : class
    {
        Type type = Type.GetTypeFromCLSID(clsid, true)
            ?? throw new InvalidOperationException($"无法创建 COM 类 0x{clsid}.");
        return (T)Activator.CreateInstance(type)!;
    }

    /// <summary>创建 IPortableDevice 实例。不同 Windows 版本注册的 CLSID_PortableDevice 尾缀不一致
    /// （标准桌面为 8648c3342a1b，部分 IoT/OEM 系统为 864848f0f404），此处自动探测：
    /// 先尝试已知候选，再扫描注册表指向 PortableDeviceApi.dll 的所有 CLSID，逐一验证其实现 IPortableDevice。</summary>
    public static IPortableDevice CreatePortableDevice()
    {
        var candidates = new List<Guid>
        {
            WpdClsid.PortableDevice,                              // SDK 标准
            new Guid("728a21c5-3d9e-48d7-9810-864848f0f404"),    // IoT / OEM 变体
        };
        try { candidates.AddRange(EnumeratePortableDeviceApiClsids()); }
        catch { }

        var errors = new List<string>();
        foreach (Guid clsid in candidates)
        {
            try
            {
                Type? type = Type.GetTypeFromCLSID(clsid, false);
                if (type == null) continue;
                object? obj = Activator.CreateInstance(type);
                if (obj == null) continue;
                try
                {
                    var pd = (IPortableDevice)obj; // QI：确认支持 IPortableDevice
                    return pd;
                }
                catch
                {
                    Marshal.ReleaseComObject(obj); // 不支持则释放，尝试下一个
                }
            }
            catch (Exception ex)
            {
                errors.Add($"0x{clsid}: {ex.Message}");
            }
        }
        throw new COMException("系统缺少 Windows Portable Devices (WPD) 组件：PortableDevice 类未注册（0x80040154）。"
            + (errors.Count > 0 ? $"\n尝试 {errors.Count} 个候选 CLSID 均失败。" : ""), unchecked((int)0x80040154));
    }

    private static IEnumerable<Guid> EnumeratePortableDeviceApiClsids()
    {
        var found = new List<Guid>();
        string[] roots = { @"Software\Classes\CLSID", @"Software\Classes\WOW6432Node\CLSID" };
        foreach (string root in roots)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(root);
                if (key == null) continue;
                foreach (string sub in key.GetSubKeyNames())
                {
                    if (!Guid.TryParse(sub, out Guid g)) continue;
                    try
                    {
                        using var inproc = key.OpenSubKey($"{sub}\\InprocServer32");
                        string? dll = inproc?.GetValue(null) as string;
                        if (string.IsNullOrEmpty(dll)) continue;
                        if (dll.Contains("PortableDeviceApi.dll", StringComparison.OrdinalIgnoreCase))
                            found.Add(g);
                    }
                    catch { }
                }
            }
            catch { }
        }
        return found;
    }

    public static T Cast<T>(object obj) => (T)obj;

    /// <summary>Throw a .NET exception carrying the HRESULT if it failed.</summary>
    public static void ThrowIfFailed(int hr, string what)
    {
        if (HResults.Failed(hr))
            throw new COMException($"{what} failed. HRESULT = 0x{hr:X8}", hr);
    }
}

// ---------------------------------------------------------------------------
// CLSIDs
// ---------------------------------------------------------------------------
public static class WpdClsid
{
    public static readonly Guid PortableDeviceManager = new("0af10cec-2ecd-4b92-9581-34f6ae0637f3");
    public static readonly Guid PortableDevice = new("728a21c5-3d9e-48d7-9810-8648c3342a1b");
    public static readonly Guid PortableDeviceValues = new("0c15d503-d017-47ce-9016-7b3f978721cc");
    public static readonly Guid PortableDevicePropVariantCollection = new("08a99e2f-6d6d-4b80-af5a-baf2bcbe4cb9");
}

// ---------------------------------------------------------------------------
// Property keys (DEFINE_PROPERTYKEY values from PortableDevice.h)
// ---------------------------------------------------------------------------
public static class WpdPKey
{
    // 注意：WPD 接口以 REFPROPERTYKEY（指针）传参，C# 中需 ref；readonly 字段不能作 ref 实参，
    // 因此这里使用普通可变 static 字段（仅作常量使用，勿在运行时修改）。
    private static readonly Guid ObjectFmtId = new("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C");
    private static readonly Guid ClientFmtId = new("204D9F0C-2292-4080-9F42-40664E70F859");
    private static readonly Guid ResourceFmtId = new("E81E79BE-34F0-41BF-B53F-F1A06AE87842");
    private static readonly Guid DeviceFmtId = new("26D4979A-E643-4626-9E2B-736DC0C92FDC");

    public static PropertyKey WPD_OBJECT_ID = new() { fmtid = ObjectFmtId, pid = 2 };
    public static PropertyKey WPD_OBJECT_PARENT_ID = new() { fmtid = ObjectFmtId, pid = 3 };
    public static PropertyKey WPD_OBJECT_NAME = new() { fmtid = ObjectFmtId, pid = 4 };
    public static PropertyKey WPD_OBJECT_FORMAT = new() { fmtid = ObjectFmtId, pid = 6 };
    public static PropertyKey WPD_OBJECT_CONTENT_TYPE = new() { fmtid = ObjectFmtId, pid = 7 };
    public static PropertyKey WPD_OBJECT_ISHIDDEN = new() { fmtid = ObjectFmtId, pid = 9 };
    public static PropertyKey WPD_OBJECT_ISSYSTEM = new() { fmtid = ObjectFmtId, pid = 10 };
    public static PropertyKey WPD_OBJECT_SIZE = new() { fmtid = ObjectFmtId, pid = 11 };
    public static PropertyKey WPD_OBJECT_PERSISTENT_UNIQUE_ID = new() { fmtid = ObjectFmtId, pid = 5 };

    public static PropertyKey WPD_DEVICE_FRIENDLY_NAME = new() { fmtid = DeviceFmtId, pid = 12 };
    public static PropertyKey WPD_FUNCTIONAL_OBJECT_CATEGORY = new() { fmtid = DeviceFmtId, pid = 11 };
    public static PropertyKey WPD_DEVICE_MANUFACTURER = new() { fmtid = DeviceFmtId, pid = 2 };
    public static PropertyKey WPD_DEVICE_MODEL = new() { fmtid = DeviceFmtId, pid = 3 };
    public static PropertyKey WPD_DEVICE_FIRMWARE_VERSION = new() { fmtid = DeviceFmtId, pid = 4 };
    public static PropertyKey WPD_DEVICE_SERIAL_NUMBER = new() { fmtid = DeviceFmtId, pid = 5 };
    public static PropertyKey WPD_DEVICE_DESCRIPTION = new() { fmtid = DeviceFmtId, pid = 6 };

    public static PropertyKey WPD_CLIENT_NAME = new() { fmtid = ClientFmtId, pid = 2 };
    public static PropertyKey WPD_CLIENT_MAJOR_VERSION = new() { fmtid = ClientFmtId, pid = 3 };
    public static PropertyKey WPD_CLIENT_MINOR_VERSION = new() { fmtid = ClientFmtId, pid = 4 };
    public static PropertyKey WPD_CLIENT_REVISION = new() { fmtid = ClientFmtId, pid = 5 };

    public static PropertyKey WPD_RESOURCE_DEFAULT = new() { fmtid = ResourceFmtId, pid = 0 };
}

// ---------------------------------------------------------------------------
// Content types (DEFINE_GUID values from PortableDevice.h)
// ---------------------------------------------------------------------------
public static class WpdContentType
{
    public static readonly Guid Folder = new("27E2E392-A111-48E0-AB0C-E17705A05F85");
    public static readonly Guid Document = new("680ADF52-950A-4041-9B41-65E393648155");
}

public static class WpdFunctionalCategory
{
    public static readonly Guid Storage = new("23F05A66-1CF2-4E5B-97B0-DE16A5D76A0B");
}

public static class WpdFormats
{
    public static readonly Guid Association = new("B0100000-AE5C-47A2-9E8C-BB9E39A4A0E0");
    public static readonly Guid Document = new("680ADF52-950A-4041-9B41-65E393648155");
    public static readonly Guid Unknown = new("B0100000-AE5C-47A2-9E8C-BB9E39A4A0E0");
}

// ---------------------------------------------------------------------------
// 设备内复制/移动 命令与参数键（对象管理类别 EF1E4DD0-CA9D-4980-96EC-FCFED7FA38D6）
// ---------------------------------------------------------------------------
public static class WpdObjectMgmt
{
    private static readonly Guid FmtId = new("EF1E4DD0-CA9D-4980-96EC-FCFED7FA38D6");

    // 参数
    public static PropertyKey WPD_PROPERTY_OBJECT_MANAGEMENT_OBJECT_IDS = new() { fmtid = FmtId, pid = 2 };
    public static PropertyKey WPD_PROPERTY_OBJECT_MANAGEMENT_DESTINATION_FOLDER_OBJECT_ID = new() { fmtid = FmtId, pid = 3 };

    // 命令
    public static PropertyKey WPD_COMMAND_OBJECT_MANAGEMENT_COPY_OBJECTS = new() { fmtid = FmtId, pid = 4 };
    public static PropertyKey WPD_COMMAND_OBJECT_MANAGEMENT_MOVE_OBJECTS = new() { fmtid = FmtId, pid = 5 };
}

// ---------------------------------------------------------------------------
// IStream (native COM IStream — the WPD streams QI for this standard IID)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("0000000c-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface INativeStream
{
    [PreserveSig]
    int Read([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] pv, int cb, out int pcbRead);

    [PreserveSig]
    int Write([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] pv, int cb, out int pcbWritten);

    [PreserveSig]
    int Seek(long dlibMove, int dwOrigin, out long plibNewPosition);

    [PreserveSig]
    int SetSize(long libNewSize);

    [PreserveSig]
    int CopyTo(INativeStream pstm, long cb, out int pcbRead, out int pcbWritten);

    [PreserveSig]
    int Commit(int grfCommitFlags);

    [PreserveSig]
    int Revert();

    [PreserveSig]
    int LockRegion(long libOffset, long cb, int dwLockType);

    [PreserveSig]
    int UnlockRegion(long libOffset, long cb, int dwLockType);

    [PreserveSig]
    int Stat(out System.Runtime.InteropServices.ComTypes.STATSTG pstatstg, int grfStatFlag);

    [PreserveSig]
    int Clone(out INativeStream ppstm);
}

// ---------------------------------------------------------------------------
// IPortableDeviceManager  (IID a1567595-4c2f-4574-a6fa-ecef917b9a40)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("a1567595-4c2f-4574-a6fa-ecef917b9a40")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceManager
{
    // GetDevices / GetPrivateDevices 必须用原生 IntPtr 数组：
    // WPD 会把每个设备 ID 以 CoTaskMem 分配的字符串指针写入数组元素，
    // .NET 的 string[] 官方封送不兼容这种"填充指针"约定（实测元素全部为 null）。
    [PreserveSig]
    int GetDevices(IntPtr pPnPDeviceIDs, ref uint pcPnPDeviceIDs);

    [PreserveSig]
    int RefreshDeviceList();

    [PreserveSig]
    int GetDeviceFriendlyName([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, StringBuilder? pDeviceFriendlyName, ref uint pcchDeviceFriendlyName);

    [PreserveSig]
    int GetDeviceDescription([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, StringBuilder? pDeviceDescription, ref uint pcchDeviceDescription);

    [PreserveSig]
    int GetDeviceManufacturer([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, StringBuilder? pDeviceManufacturer, ref uint pcchDeviceManufacturer);

    [PreserveSig]
    int GetDeviceProperty([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, [MarshalAs(UnmanagedType.LPWStr)] string pszDevicePropertyName, IntPtr pData, ref uint pcbData, ref uint pdwType);

    [PreserveSig]
    int GetPrivateDevices(IntPtr pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
}

// ---------------------------------------------------------------------------
// IPortableDevice  (IID 625e2df8-6392-4cf0-9ad1-3cfa5f17775c)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDevice
{
    [PreserveSig]
    int Open([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IPortableDeviceValues? pClientInfo);

    [PreserveSig]
    int SendCommand(uint dwFlags, IPortableDeviceValues? pParameters, out IPortableDeviceValues? ppResults);

    [PreserveSig]
    int Content(out IPortableDeviceContent ppContent);

    [PreserveSig]
    int Capabilities(out IPortableDeviceCapabilities ppCapabilities);

    [PreserveSig]
    int Cancel();

    [PreserveSig]
    int Close();

    [PreserveSig]
    int Advise(uint dwFlags, IntPtr pCallback, IPortableDeviceValues? pParameters, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);

    [PreserveSig]
    int Unadvise([MarshalAs(UnmanagedType.LPWStr)] string pszCookie);

    [PreserveSig]
    int GetPnPDeviceID([MarshalAs(UnmanagedType.LPWStr)] out string ppszPnPDeviceID);
}

// ---------------------------------------------------------------------------
// IPortableDeviceContent  (IID 6a96ed84-7c73-4480-9938-bf5af477d426)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("6a96ed84-7c73-4480-9938-bf5af477d426")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceContent
{
    // 官方 vtable 顺序一次一个：EnumObjects, Delete, Cancel, Properties,
    // Transfer, CreateObjectWithPropertiesOnly, CreateObjectWithPropertiesAndData,
    // GetObjectIDsFromPersistentUniqueIDs
    [PreserveSig]
    int EnumObjects(uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string pszParentObjectID, IPortableDeviceValues? pFilter, out IEnumPortableDeviceObjectIDs ppEnum);

    [PreserveSig]
    int Delete(uint dwOptions, IPortableDevicePropVariantCollection pObjectIDs, out IPortableDevicePropVariantCollection ppResults);

    [PreserveSig]
    int Cancel();

    [PreserveSig]
    int Properties(out IPortableDeviceProperties ppProperties);

    [PreserveSig]
    int Transfer(out IPortableDeviceResources ppResources);

    [PreserveSig]
    int CreateObjectWithPropertiesOnly(IPortableDeviceValues? pValues, [MarshalAs(UnmanagedType.LPWStr)] out string ppszObjectID);

    [PreserveSig]
    int CreateObjectWithPropertiesAndData(IPortableDeviceValues? pValues, out INativeStream ppData, ref uint pdwOptimalWriteBufferSize, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);

    [PreserveSig]
    int GetObjectIDsFromPersistentUniqueIDs(IPortableDevicePropVariantCollection pPersistentUniqueIDs, out IPortableDevicePropVariantCollection ppObjectIDs);
}

// ---------------------------------------------------------------------------
// IPortableDeviceProperties  (IID 7f6d695c-03df-4439-a809-59266beee3a6)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("7f6d695c-03df-4439-a809-59266beee3a6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceProperties
{
    [PreserveSig]
    int GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);

    [PreserveSig]
    int GetPropertyAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey Key, out IPortableDeviceValues ppAttributes);

    [PreserveSig]
    int GetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection? pKeys, out IPortableDeviceValues ppValues);

    [PreserveSig]
    int SetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceValues pValues, out IPortableDeviceValues ppResults);

    [PreserveSig]
    int Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);

    [PreserveSig]
    int Cancel();
}

// ---------------------------------------------------------------------------
// IPortableDeviceResources  (IID fd8878ac-d841-4d17-891c-e6829cdb6934)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("fd8878ac-d841-4d17-891c-e6829cdb6934")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceResources
{
    // 官方 vtable 顺序：GetSupportedResources, GetResourceAttributes, GetStream,
    // Cancel, Delete, CreateResource
    [PreserveSig]
    int GetSupportedResources([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);

    [PreserveSig]
    int GetResourceAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey Key, out IPortableDeviceValues ppResourceAttributes);

    [PreserveSig]
    int GetStream([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey Key, uint dwMode, ref uint pdwOptimalBufferSize, out INativeStream ppStream);

    [PreserveSig]
    int Cancel();

    [PreserveSig]
    int Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);

    [PreserveSig]
    int CreateResource(IPortableDeviceValues pResourceAttributes, out INativeStream ppData, ref uint pdwOptimalWriteBufferSize, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);
}

// ---------------------------------------------------------------------------
// IEnumPortableDeviceObjectIDs  (IID 10ece955-cf41-4728-bfa0-41eedf1bbf19)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEnumPortableDeviceObjectIDs
{
    [PreserveSig]
    int Next(uint cObjects, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0, ArraySubType = UnmanagedType.LPWStr)] string[] pObjIDs, out uint pcFetched);

    [PreserveSig]
    int Skip(uint cObjects);

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int Clone(out IEnumPortableDeviceObjectIDs ppEnum);

    [PreserveSig]
    int Cancel();
}

// ---------------------------------------------------------------------------
// IPortableDeviceCapabilities  (IID 2c8c6dbf-e3dc-4061-becc-8542e810d126)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("2c8c6dbf-e3dc-4061-becc-8542e810d126")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceCapabilities
{
    [PreserveSig]
    int GetSupportedCommands(out IPortableDeviceKeyCollection ppCommands);

    [PreserveSig]
    int GetCommandOptions(ref PropertyKey Command, out IPortableDeviceValues ppOptions);

    [PreserveSig]
    int GetFunctionalCategories(out IPortableDevicePropVariantCollection ppCategories);

    [PreserveSig]
    int GetFunctionalObjects(ref Guid Category, out IPortableDevicePropVariantCollection ppObjectIDs);

    [PreserveSig]
    int GetSupportedContentTypes(ref Guid Category, out IPortableDevicePropVariantCollection ppContentTypes);

    [PreserveSig]
    int GetSupportedFormats(ref Guid ContentType, out IPortableDevicePropVariantCollection ppFormats);

    [PreserveSig]
    int GetSupportedFormatProperties(ref Guid Format, out IPortableDeviceKeyCollection ppKeys);

    [PreserveSig]
    int GetFixedPropertyAttributes(ref Guid Format, ref PropertyKey Key, out IPortableDeviceValues ppAttributes);

    [PreserveSig]
    int Cancel();

    [PreserveSig]
    int GetSupportedEvents(out IPortableDevicePropVariantCollection ppEvents);

    [PreserveSig]
    int GetEventOptions(ref Guid Event, out IPortableDeviceValues ppOptions);
}

// ---------------------------------------------------------------------------
// IPortableDeviceValues  (IID 6848f6f2-3155-4f86-b6f5-263eeeab3143)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceValues
{
    [PreserveSig]
    int GetCount(ref uint pcelt);

    [PreserveSig]
    int GetAt(uint index, ref PropertyKey pKey, IntPtr pValue);

    [PreserveSig]
    int SetValue(ref PropertyKey key, IntPtr pValue);

    [PreserveSig]
    int GetValue(ref PropertyKey key, IntPtr pValue);

    [PreserveSig]
    int SetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] string Value);

    [PreserveSig]
    int GetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string pValue);

    [PreserveSig]
    int SetUnsignedIntegerValue(ref PropertyKey key, uint Value);

    [PreserveSig]
    int GetUnsignedIntegerValue(ref PropertyKey key, out uint pValue);

    [PreserveSig]
    int SetSignedIntegerValue(ref PropertyKey key, int Value);

    [PreserveSig]
    int GetSignedIntegerValue(ref PropertyKey key, out int pValue);

    [PreserveSig]
    int SetUnsignedLargeIntegerValue(ref PropertyKey key, ulong Value);

    [PreserveSig]
    int GetUnsignedLargeIntegerValue(ref PropertyKey key, out ulong pValue);

    [PreserveSig]
    int SetSignedLargeIntegerValue(ref PropertyKey key, long Value);

    [PreserveSig]
    int GetSignedLargeIntegerValue(ref PropertyKey key, out long pValue);

    [PreserveSig]
    int SetFloatValue(ref PropertyKey key, float Value);

    [PreserveSig]
    int GetFloatValue(ref PropertyKey key, out float pValue);

    [PreserveSig]
    int SetErrorValue(ref PropertyKey key, int Value);

    [PreserveSig]
    int GetErrorValue(ref PropertyKey key, out int pValue);

    [PreserveSig]
    int SetKeyValue(ref PropertyKey key, ref PropertyKey Value);

    [PreserveSig]
    int GetKeyValue(ref PropertyKey key, out PropertyKey pValue);

    [PreserveSig]
    int SetBoolValue(ref PropertyKey key, int Value);

    [PreserveSig]
    int GetBoolValue(ref PropertyKey key, out int pValue);

    [PreserveSig]
    int SetIUnknownValue(ref PropertyKey key, IntPtr pValue);

    [PreserveSig]
    int GetIUnknownValue(ref PropertyKey key, out IntPtr ppValue);

    [PreserveSig]
    int SetGuidValue(ref PropertyKey key, ref Guid Value);

    [PreserveSig]
    int GetGuidValue(ref PropertyKey key, out Guid pValue);

    [PreserveSig]
    int SetBufferValue(ref PropertyKey key, byte[] pValue, uint cbValue);

    [PreserveSig]
    int GetBufferValue(ref PropertyKey key, out IntPtr ppValue, out uint pcbValue);

    [PreserveSig]
    int SetIPortableDeviceValuesValue(ref PropertyKey key, IPortableDeviceValues pValue);

    [PreserveSig]
    int GetIPortableDeviceValuesValue(ref PropertyKey key, out IPortableDeviceValues ppValue);

    [PreserveSig]
    int SetIPortableDevicePropVariantCollectionValue(ref PropertyKey key, IPortableDevicePropVariantCollection pValue);

    [PreserveSig]
    int GetIPortableDevicePropVariantCollectionValue(ref PropertyKey key, out IPortableDevicePropVariantCollection ppValue);

    [PreserveSig]
    int SetIPortableDeviceKeyCollectionValue(ref PropertyKey key, IPortableDeviceKeyCollection pValue);

    [PreserveSig]
    int GetIPortableDeviceKeyCollectionValue(ref PropertyKey key, out IPortableDeviceKeyCollection ppValue);

    [PreserveSig]
    int SetIPortableDeviceValuesCollectionValue(ref PropertyKey key, IPortableDeviceValuesCollection pValue);

    [PreserveSig]
    int GetIPortableDeviceValuesCollectionValue(ref PropertyKey key, out IPortableDeviceValuesCollection ppValue);

    [PreserveSig]
    int RemoveValue(ref PropertyKey key);

    [PreserveSig]
    int CopyValuesFromPropertyStore(IntPtr pStore);

    [PreserveSig]
    int CopyValuesToPropertyStore(IntPtr pStore);

    [PreserveSig]
    int Clear();
}

// ---------------------------------------------------------------------------
// IPortableDeviceKeyCollection  (IID dada2357-e0ad-492e-98db-dd61c53ba353)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("dada2357-e0ad-492e-98db-dd61c53ba353")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceKeyCollection
{
    [PreserveSig]
    int GetCount(ref uint pcElems);

    [PreserveSig]
    int GetAt(uint dwIndex, ref PropertyKey pKey);

    [PreserveSig]
    int Add(ref PropertyKey Key);

    [PreserveSig]
    int Clear();

    [PreserveSig]
    int RemoveAt(uint dwIndex);
}

// ---------------------------------------------------------------------------
// IPortableDevicePropVariantCollection  (IID 89b2e422-4f1b-4316-bcef-a44afea83eb3)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("89b2e422-4f1b-4316-bcef-a44afea83eb3")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDevicePropVariantCollection
{
    [PreserveSig]
    int GetCount(ref uint pcElems);

    [PreserveSig]
    int GetAt(uint dwIndex, ref PropVariant pValue);

    [PreserveSig]
    int Add(ref PropVariant pValue);

    [PreserveSig]
    int GetType(out ushort pvt);

    [PreserveSig]
    int ChangeType(ushort vt);

    [PreserveSig]
    int Clear();

    [PreserveSig]
    int RemoveAt(uint dwIndex);
}

// ---------------------------------------------------------------------------
// IPortableDeviceValuesCollection  (IID 6e3f2d79-4e07-48c4-8208-d8c2e5af4a99)
// ---------------------------------------------------------------------------
[ComImport]
[Guid("6e3f2d79-4e07-48c4-8208-d8c2e5af4a99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPortableDeviceValuesCollection
{
    [PreserveSig]
    int GetCount(ref uint pcElems);

    [PreserveSig]
    int GetAt(uint dwIndex, out IPortableDeviceValues ppValue);

    [PreserveSig]
    int Add(IPortableDeviceValues pValue);

    [PreserveSig]
    int Clear();

    [PreserveSig]
    int RemoveAt(uint dwIndex);
}
