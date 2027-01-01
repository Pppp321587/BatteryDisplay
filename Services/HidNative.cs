using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace BatteryDisplay.Services;

/// <summary>HID 值字段信息（HidP_GetValueCaps 的简化结果）。</summary>
internal sealed record HidValueCap(int ReportType, ushort UsagePage, ushort Usage, byte ReportId, ushort BitSize, int LogicalMin, int LogicalMax);

/// <summary>HID 按钮字段信息（HidP_GetButtonCaps 的简化结果）。</summary>
internal sealed record HidButtonCap(int ReportType, ushort UsagePage, ushort UsageMin, ushort UsageMax, byte ReportId);

/// <summary>枚举到的一个 HID 顶层集合（设备接口）的描述信息。</summary>
internal sealed class HidInterfaceInfo
{
    public string DevicePath = "";
    public ushort VendorId, ProductId, Version;
    public string Manufacturer = "", Product = "", Serial = "";
    public ushort UsagePage, Usage;
    public int InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
    public bool Opened;
    public int OpenError;
    public List<HidValueCap> FeatureValueCaps = new();
    public List<HidValueCap> InputValueCaps = new();
    public List<HidButtonCap> FeatureButtonCaps = new();
    public List<HidButtonCap> InputButtonCaps = new();
    public bool BatteryReadOk;
    public int BatteryPercent;
    public bool? BatteryCharging;
    public string BatteryDetail = "";
    /// <summary>厂商页集合的 Input 报告一次性快照（只读缓存，用于诊断/候选分析）。</summary>
    public string InputSnapshotDetail = "";

    /// <summary>同一物理设备的不同顶层集合（...&amp;colNN#...）合并为同一标识。</summary>
    public string Identity => StripCollection(DevicePath);

    public static string StripCollection(string path)
    {
        int col = path.LastIndexOf("&col", StringComparison.OrdinalIgnoreCase);
        if (col < 0) return path;
        int hash = path.IndexOf('#', col);
        return hash < 0 ? path : path.Remove(col, hash - col);
    }
}

/// <summary>
/// Windows HID 底层封装：SetupAPI 枚举接口，hid.dll 读取属性/能力/Feature 报告，
/// 以及可超时的 Overlapped 读写（用于罗技 HID++ 通讯）。
/// 仅做只读查询与报文收发，不修改系统设置。
/// </summary>
internal static class HidNative
{
    public const int HidpInput = 0;
    public const int HidpOutput = 1;
    public const int HidpFeature = 2;
    public const int HidpStatusSuccess = 0x00110000;

    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileShareReadWrite = 0x3;
    public const uint OpenExisting = 3;
    public const uint FileFlagOverlapped = 0x40000000;
    public const uint WaitObject0 = 0;
    private const int ErrorIoPending = 997;

    private const int DigcfPresent = 0x2;
    private const int DigcfDeviceInterface = 0x10;
    private const int DigcfAllClasses = 0x4;

    private const uint DevPropTypeByte = 0x3;
    private const uint DevPropTypeUInt16 = 0x5;
    private const uint DevPropTypeUInt32 = 0x7;
    private const uint DevPropTypeGuid = 0xD;
    private const uint DevPropTypeFileTime = 0x10;
    private const uint DevPropTypeString = 0x12;

    public static readonly Guid GuidDevInterfaceHid = new("4d1e55b2-f16f-11cf-88cb-001111000030");

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public int cbSize;
        public Guid ClassGuid;
        public int DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid fmtid;
        public uint pid;
    }

    /// <summary>PnP 设备节点及蓝牙相关属性。</summary>
    public sealed class PnpDeviceNode
    {
        public string InstanceId = "";
        public string Enumerator = "";
        public string FriendlyName = "";
        public int? BatteryLevel;
        public DateTime? BatteryTimeUtc;
        public Guid? ContainerId;
    }

    private static readonly DevPropKey DevPKeyBluetoothBattery = new() { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
    private static readonly DevPropKey DevPKeyBluetoothBatteryTime = new() { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 7 };
    private static readonly DevPropKey DevPKeyContainerId = new() { fmtid = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), pid = 2 };
    private static readonly DevPropKey DevPKeyFriendlyName = new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };

    [StructLayout(LayoutKind.Sequential)]
    public struct HidDAttributes
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    /// <summary>HIDP_VALUE_CAPS（hidpi.h），大小必须为 72 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HidpValueCaps
    {
        public ushort UsagePage;
        public byte ReportID;
        public byte IsAlias;
        public ushort BitField;
        public ushort LinkCollection;
        public ushort LinkUsage;
        public ushort LinkUsagePage;
        public byte IsRange;
        public byte IsStringRange;
        public byte IsDesignatorRange;
        public byte IsAbsolute;
        public byte HasNull;
        public byte Reserved;
        public ushort BitSize;
        public ushort ReportCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 5)]
        public ushort[] Reserved2;
        public uint UnitsExp;
        public uint Units;
        public int LogicalMin;
        public int LogicalMax;
        public int PhysicalMin;
        public int PhysicalMax;
        public ushort UsageMin;
        public ushort UsageMax;
        public ushort StringMin;
        public ushort StringMax;
        public ushort DesignatorMin;
        public ushort DesignatorMax;
        public ushort DataIndexMin;
        public ushort DataIndexMax;
    }

    /// <summary>HIDP_BUTTON_CAPS（hidpi.h），大小必须为 72 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HidpButtonCaps
    {
        public ushort UsagePage;
        public byte ReportID;
        public byte IsAlias;
        public ushort BitField;
        public ushort LinkCollection;
        public ushort LinkUsage;
        public ushort LinkUsagePage;
        public byte IsRange;
        public byte IsStringRange;
        public byte IsDesignatorRange;
        public byte IsAbsolute;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 10)]
        public uint[] Reserved;
        public ushort UsageMin;
        public ushort UsageMax;
        public ushort StringMin;
        public ushort StringMax;
        public ushort DesignatorMin;
        public ushort DesignatorMax;
        public ushort DataIndexMin;
        public ushort DataIndexMax;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, int memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, int detailDataSize, out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetClassDevsW")]
    private static extern IntPtr SetupDiGetClassDevsEnumerator(IntPtr classGuid, string? enumerator, IntPtr hwndParent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, int memberIndex, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDeviceInstanceIdW")]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, StringBuilder deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true, EntryPoint = "SetupDiGetDevicePropertyW")]
    private static extern bool SetupDiGetDeviceProperty(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, ref DevPropKey propertyKey, out uint propertyType, byte[] propertyBuffer, int propertyBufferSize, out int requiredSize, int flags);

    /// <summary>按设备枚举器（BTHENUM / BTHLE / BTHHFENUM）枚举当前存在的 PnP 节点，并读取蓝牙电量、采样时间、ContainerId。</summary>
    public static List<PnpDeviceNode> EnumeratePnpBluetoothNodes(string enumerator)
    {
        var list = new List<PnpDeviceNode>();
        IntPtr set = SetupDiGetClassDevsEnumerator(IntPtr.Zero, enumerator, IntPtr.Zero, DigcfPresent | DigcfAllClasses);
        if (!IsValidHandle(set)) return list;
        try
        {
            int index = 0;
            while (true)
            {
                var did = new SpDevInfoData { cbSize = Marshal.SizeOf<SpDevInfoData>() };
                if (!SetupDiEnumDeviceInfo(set, index++, ref did)) break;

                string instanceId = GetDeviceInstanceId(set, did);
                if (string.IsNullOrEmpty(instanceId)) continue;

                var node = new PnpDeviceNode { InstanceId = instanceId, Enumerator = enumerator };
                if (TryGetDeviceProperty(set, ref did, DevPKeyFriendlyName, out uint type, out byte[] data, out int size)
                    && type == DevPropTypeString && size >= 2)
                {
                    node.FriendlyName = Encoding.Unicode.GetString(data, 0, size).TrimEnd('\0');
                }
                if (TryGetDeviceProperty(set, ref did, DevPKeyBluetoothBattery, out type, out data, out size))
                    node.BatteryLevel = ParsePnpBattery(type, data, size);
                if (TryGetDeviceProperty(set, ref did, DevPKeyBluetoothBatteryTime, out type, out data, out size))
                    node.BatteryTimeUtc = ParsePnpFileTime(type, data, size);
                if (TryGetDeviceProperty(set, ref did, DevPKeyContainerId, out type, out data, out size))
                    node.ContainerId = ParsePnpGuid(type, data, size);

                list.Add(node);
            }
        }
        catch
        {
            // 枚举失败时返回已读取到的部分
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return list;
    }

    private static string GetDeviceInstanceId(IntPtr set, SpDevInfoData did)
    {
        var sb = new StringBuilder(512);
        if (SetupDiGetDeviceInstanceId(set, ref did, sb, sb.Capacity, out int required))
            return sb.ToString();
        if (required > sb.Capacity)
        {
            sb = new StringBuilder(required);
            if (SetupDiGetDeviceInstanceId(set, ref did, sb, sb.Capacity, out _))
                return sb.ToString();
        }
        return "";
    }

    private static bool TryGetDeviceProperty(IntPtr set, ref SpDevInfoData did, DevPropKey key, out uint type, out byte[] data, out int size)
    {
        type = 0;
        data = Array.Empty<byte>();
        size = 0;
        var buf = new byte[512];
        var k = key;
        if (!SetupDiGetDeviceProperty(set, ref did, ref k, out type, buf, buf.Length, out size, 0))
            return false;
        if (size < 0) size = 0;
        if (size > buf.Length) size = buf.Length;
        data = buf;
        return true;
    }

    private static int? ParsePnpBattery(uint type, byte[] data, int size)
    {
        switch (type)
        {
            case DevPropTypeByte when size >= 1:
                return data[0];
            case DevPropTypeUInt16 when size >= 2:
                return BitConverter.ToUInt16(data, 0);
            case DevPropTypeUInt32 when size >= 4:
            {
                uint v = BitConverter.ToUInt32(data, 0);
                return v <= int.MaxValue ? (int)v : null;
            }
            default:
                return null;
        }
    }

    private static DateTime? ParsePnpFileTime(uint type, byte[] data, int size)
    {
        if (type != DevPropTypeFileTime || size < 8) return null;
        long ft = BitConverter.ToInt64(data, 0);
        if (ft <= 0) return null;
        try
        {
            return DateTime.FromFileTimeUtc(ft);
        }
        catch
        {
            return null;
        }
    }

    private static Guid? ParsePnpGuid(uint type, byte[] data, int size)
    {
        if (type != DevPropTypeGuid || size < 16) return null;
        var b = new byte[16];
        Array.Copy(data, b, 16);
        return new Guid(b);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(IntPtr handle, byte[] buffer, int numberOfBytesToWrite, out int numberOfBytesWritten, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(IntPtr handle, byte[] buffer, int numberOfBytesToRead, out int numberOfBytesRead, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetOverlappedResult(IntPtr handle, ref NativeOverlapped overlapped, out int numberOfBytesTransferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateEvent(IntPtr eventAttributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ResetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CancelIo(IntPtr handle);

    private delegate bool HidStringFunc(IntPtr hidDeviceObject, byte[] buffer, int bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetAttributes(IntPtr hidDeviceObject, out HidDAttributes attributes);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool HidD_GetProductString(IntPtr hidDeviceObject, byte[] buffer, int bufferLength);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool HidD_GetManufacturerString(IntPtr hidDeviceObject, byte[] buffer, int bufferLength);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool HidD_GetSerialNumberString(IntPtr hidDeviceObject, byte[] buffer, int bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetFeature(IntPtr hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_SetFeature(IntPtr hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetInputReport(IntPtr hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern int HidP_GetCaps(IntPtr preparsedData, out HidpCaps capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetValueCaps(int reportType, [Out] HidpValueCaps[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetButtonCaps(int reportType, [Out] HidpButtonCaps[] buttonCaps, ref ushort buttonCapsLength, IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, out uint usageValue, IntPtr preparsedData, byte[] report, int reportLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, [Out] ushort[] usageList, ref uint usageLength, IntPtr preparsedData, byte[] report, int reportLength);

    /// <summary>标准电池电量用法（按优先级）：Generic Device Controls / Digitizer / Battery System。</summary>
    private static readonly (ushort Page, ushort Usage)[] BatteryUsages =
    {
        (0x0006, 0x0020), // Generic Device Controls: Battery Strength（最常见）
        (0x000D, 0x003B), // Digitizer: Battery Strength（触控笔等）
        (0x0085, 0x0066), // Battery System: RemainingCapacity（mAh 时用 FullChargeCapacity/DesignCapacity 换算百分比）
        (0x0085, 0x0065), // Battery System: AbsoluteStateOfCharge
        (0x0085, 0x0064), // Battery System: RelativeStateOfCharge
        (0x0085, 0x0001), // Battery System: SMBBatteryMode（仅在声明为 0~100 百分比量程时采用）
        (0x0085, 0x00D1), // Battery System: BatteryPresent（仅作为存在性标志，不当百分比）
    };

    /// <summary>枚举本机所有已接入的 HID 顶层集合，并读取其能力/标准电池信息。</summary>
    public static List<HidInterfaceInfo> Enumerate()
    {
        var list = new List<HidInterfaceInfo>();
        Guid guid = GuidDevInterfaceHid;
        IntPtr set = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return list;
        try
        {
            int index = 0;
            while (true)
            {
                var did = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index++, ref did)) break;
                string path = GetInterfacePath(set, did);
                if (string.IsNullOrEmpty(path)) continue;
                // 蓝牙 HOGP/HFP HID 接口由蓝牙通道负责，避免 BLE 设备同时以 BLE 与 HID 出现两次
                if (path.Contains("bthle", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add(ReadInterface(path));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return list;
    }

    private static string GetInterfacePath(IntPtr set, SpDeviceInterfaceData did)
    {
        SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out int required, IntPtr.Zero);
        if (required <= 0) return "";
        IntPtr buf = Marshal.AllocHGlobal(required);
        try
        {
            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, required, out _, IntPtr.Zero)) return "";
            return Marshal.PtrToStringUni(IntPtr.Add(buf, 4)) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>打开设备句柄：先读写、再只读、最后 0 访问权限（系统独占的顶层集合也能查询属性和读 Feature）。</summary>
    public static IntPtr Open(string path, bool readWrite)
    {
        IntPtr h = CreateFile(path, readWrite ? GenericRead | GenericWrite : GenericRead, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (IsValidHandle(h)) return h;
        h = CreateFile(path, GenericRead, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (IsValidHandle(h)) return h;
        h = CreateFile(path, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        return IsValidHandle(h) ? h : IntPtr.Zero;
    }

    public static bool IsValidHandle(IntPtr h) => h != IntPtr.Zero && h != new IntPtr(-1);

    private static HidInterfaceInfo ReadInterface(string path)
    {
        var info = new HidInterfaceInfo { DevicePath = path };
        IntPtr h = Open(path, readWrite: false);
        if (!IsValidHandle(h))
        {
            info.OpenError = Marshal.GetLastWin32Error();
            return info;
        }
        try
        {
            info.Opened = true;
            if (HidD_GetAttributes(h, out var attr))
            {
                info.VendorId = attr.VendorID;
                info.ProductId = attr.ProductID;
                info.Version = attr.VersionNumber;
            }
            info.Manufacturer = GetString(h, HidD_GetManufacturerString);
            info.Product = GetString(h, HidD_GetProductString);
            info.Serial = GetString(h, HidD_GetSerialNumberString);

            if (!HidD_GetPreparsedData(h, out IntPtr pp)) return info;
            try
            {
                if (HidP_GetCaps(pp, out var caps) != HidpStatusSuccess) return info;
                info.Usage = caps.Usage;
                info.UsagePage = caps.UsagePage;
                info.InputReportByteLength = caps.InputReportByteLength;
                info.OutputReportByteLength = caps.OutputReportByteLength;
                info.FeatureReportByteLength = caps.FeatureReportByteLength;
                info.FeatureValueCaps = GetValueCaps(pp, HidpFeature, caps.NumberFeatureValueCaps);
                info.InputValueCaps = GetValueCaps(pp, HidpInput, caps.NumberInputValueCaps);
                info.FeatureButtonCaps = GetButtonCaps(pp, HidpFeature, caps.NumberFeatureButtonCaps);
                info.InputButtonCaps = GetButtonCaps(pp, HidpInput, caps.NumberInputButtonCaps);
                info.BatteryReadOk = TryReadBattery(h, caps, pp, info.FeatureValueCaps, info.InputValueCaps,
                    info.FeatureButtonCaps, info.InputButtonCaps, out int percent, out bool? charging, out string detail);
                info.BatteryPercent = percent;
                info.BatteryCharging = charging;
                info.BatteryDetail = detail;
                // 厂商页集合：一次性读取 Input 报告快照（只读，不启动后台线程；鼠标/键盘标准集合已在上面按 UsagePage 跳过）
                if (caps.UsagePage >= 0xFF00 && caps.InputReportByteLength > 0)
                    info.InputSnapshotDetail = ReadVendorInputSnapshot(h, caps, info.InputValueCaps, info.InputButtonCaps);
            }
            finally
            {
                HidD_FreePreparsedData(pp);
            }
        }
        finally
        {
            CloseHandle(h);
        }
        return info;
    }

    private static string GetString(IntPtr h, HidStringFunc func)
    {
        try
        {
            var buf = new byte[256];
            if (!func(h, buf, buf.Length)) return "";
            int len = 0;
            while (len + 1 < buf.Length && (buf[len] != 0 || buf[len + 1] != 0)) len += 2;
            return Encoding.Unicode.GetString(buf, 0, len).Trim('\0', ' ');
        }
        catch
        {
            return "";
        }
    }

    private static List<HidValueCap> GetValueCaps(IntPtr pp, int reportType, ushort count)
    {
        var list = new List<HidValueCap>();
        if (count == 0) return list;
        var caps = new HidpValueCaps[count];
        ushort len = count;
        if (HidP_GetValueCaps(reportType, caps, ref len, pp) != HidpStatusSuccess) return list;
        for (int i = 0; i < len && i < caps.Length; i++)
        {
            var c = caps[i];
            if (c.IsRange != 0)
            {
                int max = Math.Min(c.UsageMax, c.UsageMin + 64);
                for (int u = c.UsageMin; u <= max; u++)
                    list.Add(new HidValueCap(reportType, c.UsagePage, (ushort)u, c.ReportID, c.BitSize, c.LogicalMin, c.LogicalMax));
            }
            else
            {
                list.Add(new HidValueCap(reportType, c.UsagePage, c.UsageMin, c.ReportID, c.BitSize, c.LogicalMin, c.LogicalMax));
            }
        }
        return list;
    }

    private static List<HidButtonCap> GetButtonCaps(IntPtr pp, int reportType, ushort count)
    {
        var list = new List<HidButtonCap>();
        if (count == 0) return list;
        var caps = new HidpButtonCaps[count];
        ushort len = count;
        if (HidP_GetButtonCaps(reportType, caps, ref len, pp) != HidpStatusSuccess) return list;
        for (int i = 0; i < len && i < caps.Length; i++)
        {
            var c = caps[i];
            ushort min = c.UsageMin;
            ushort max = c.IsRange != 0 ? c.UsageMax : c.UsageMin;
            if (max < min) max = min;
            list.Add(new HidButtonCap(reportType, c.UsagePage, min, max, c.ReportID));
        }
        return list;
    }

    private static byte[]? GetHidReport(IntPtr handle, HidpCaps caps, int reportType, byte reportId,
        Dictionary<(int ReportType, byte ReportId), byte[]?> cache)
    {
        var key = (reportType, reportId);
        if (cache.TryGetValue(key, out var cached)) return cached;

        byte[]? result = null;
        bool feature = reportType == HidpFeature;
        int len = feature ? caps.FeatureReportByteLength : caps.InputReportByteLength;
        if (len > 0)
        {
            var buf = new byte[len];
            buf[0] = reportId;
            bool ok = feature ? HidD_GetFeature(handle, buf, len) : HidD_GetInputReport(handle, buf, len);
            if (ok) result = buf;
        }
        cache[key] = result;
        return result;
    }

    private static HidValueCap? FindValueCap(List<HidValueCap> featureCaps, List<HidValueCap> inputCaps, ushort page, ushort usage, bool feature)
    {
        var list = feature ? featureCaps : inputCaps;
        for (int i = 0; i < list.Count; i++)
            if (list[i].UsagePage == page && list[i].Usage == usage) return list[i];
        return null;
    }

    /// <summary>按标准电池用法读取电量百分比与充电状态（先 Feature 报告，再 Input 报告）。</summary>
    private static bool TryReadBattery(IntPtr handle, HidpCaps caps, IntPtr preparsed,
        List<HidValueCap> featureCaps, List<HidValueCap> inputCaps,
        List<HidButtonCap> featureButtons, List<HidButtonCap> inputButtons,
        out int percent, out bool? charging, out string detail)
    {
        percent = 0;
        charging = null;
        var log = new StringBuilder();
        var reportCache = new Dictionary<(int ReportType, byte ReportId), byte[]?>();

        foreach (var (page, usage) in BatteryUsages)
        {
            foreach (bool feature in new[] { true, false })
            {
                var cap = FindValueCap(featureCaps, inputCaps, page, usage, feature);
                if (cap == null) continue;
                int reportType = feature ? HidpFeature : HidpInput;
                var report = GetHidReport(handle, caps, reportType, cap.ReportId, reportCache);
                if (report == null)
                {
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] GetReport失败({Marshal.GetLastWin32Error()}) ");
                    continue;
                }
                int st = HidP_GetUsageValue(reportType, page, 0, usage, out uint raw, preparsed, report, report.Length);
                if (st != HidpStatusSuccess)
                {
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] GetUsageValue=0x{st:X8} ");
                    continue;
                }

                // BatteryPresent(0x85,0xD1) 只作为存在性标志，不当百分比
                if (page == 0x0085 && usage == 0x00D1)
                {
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] BatteryPresent={raw} ");
                    continue;
                }

                // 0x85/0x01 SMBBatteryMode 仅在声明为百分比量程（0~100）时采用，避免把模式位当电量
                if (page == 0x0085 && usage == 0x0001 && (cap.LogicalMax > 100 || cap.LogicalMax <= 0))
                {
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] 量程 {cap.LogicalMin}~{cap.LogicalMax} 非百分比，跳过 ");
                    continue;
                }

                int value;
                if (page == 0x0085 && usage == 0x0066 && cap.LogicalMax > 100)
                {
                    // RemainingCapacity(mAh) → 用 FullChargeCapacity(0x67) 或 DesignCapacity(0x83) 计算百分比
                    var fullCap = FindValueCap(featureCaps, inputCaps, 0x0085, 0x0067, feature)
                                  ?? FindValueCap(featureCaps, inputCaps, 0x0085, 0x0067, !feature)
                                  ?? FindValueCap(featureCaps, inputCaps, 0x0085, 0x0083, feature)
                                  ?? FindValueCap(featureCaps, inputCaps, 0x0085, 0x0083, !feature);
                    if (fullCap == null)
                    {
                        log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] raw={raw} 但无满电/设计容量字段，跳过 ");
                        continue;
                    }
                    int fullType = fullCap.ReportType;
                    var fullReport = GetHidReport(handle, caps, fullType, fullCap.ReportId, reportCache);
                    if (fullReport == null ||
                        HidP_GetUsageValue(fullType, 0x0085, 0, fullCap.Usage, out uint fullRaw, preparsed, fullReport, fullReport.Length) != HidpStatusSuccess ||
                        fullRaw == 0)
                    {
                        log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] raw={raw} 满电容量读取失败 ");
                        continue;
                    }
                    double pct = Math.Clamp(raw * 100.0 / fullRaw, 0, 100);
                    value = (int)Math.Round(pct);
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] raw={raw}/{fullRaw}→{value}% (rid=0x{cap.ReportId:X2}) ");
                }
                else
                {
                    value = ScaleValue(raw, cap.LogicalMin, cap.LogicalMax);
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] raw={raw}→{value}% (rid=0x{cap.ReportId:X2}) ");
                }

                if (value >= 0 && value <= 100)
                {
                    percent = value;
                    charging = ReadCharging(handle, caps, preparsed, featureCaps, inputCaps, featureButtons, inputButtons, reportCache, log);
                    detail = log.ToString();
                    return true;
                }
            }
        }

        charging = ReadCharging(handle, caps, preparsed, featureCaps, inputCaps, featureButtons, inputButtons, reportCache, log);
        detail = log.ToString();
        return false;
    }

    /// <summary>充电状态相关值字段（Battery System 页 0x85）：0x44 Charging、0x45 Discharging、0x46 FullyCharged、0x47 FullyDischarged、0xD0 ACPresent、0x1D ChargingIndicator、0x02 SMBBatteryStatus（仅记录）。</summary>
    private static readonly (ushort Usage, int Kind)[] ChargingValueUsages =
    {
        (0x0002, -1),
        (0x0044, 0),
        (0x0045, 1),
        (0x0046, 2),
        (0x0047, 3),
        (0x00D0, 4),
        (0x001D, 0),
    };

    private static bool UsageInButtonCap(HidButtonCap cap, ushort usage) => usage >= cap.UsageMin && usage <= cap.UsageMax;

    /// <summary>读取充电状态：值字段用 HidP_GetUsageValue，按钮字段（1 bit 标志）用 HidP_GetUsages。</summary>
    private static bool? ReadCharging(IntPtr handle, HidpCaps caps, IntPtr preparsed,
        List<HidValueCap> featureCaps, List<HidValueCap> inputCaps,
        List<HidButtonCap> featureButtons, List<HidButtonCap> inputButtons,
        Dictionary<(int ReportType, byte ReportId), byte[]?> reportCache, StringBuilder log)
    {
        bool chargingFlag = false, dischargingFlag = false, fullyCharged = false, fullyDischarged = false;
        bool any = false;

        // 1) 值字段
        foreach (bool feature in new[] { true, false })
        {
            foreach (var (usage, kind) in ChargingValueUsages)
            {
                var cap = FindValueCap(featureCaps, inputCaps, 0x0085, usage, feature);
                if (cap == null) continue;
                int reportType = feature ? HidpFeature : HidpInput;
                var report = GetHidReport(handle, caps, reportType, cap.ReportId, reportCache);
                if (report == null) continue;
                if (HidP_GetUsageValue(reportType, 0x0085, 0, usage, out uint raw, preparsed, report, report.Length) != HidpStatusSuccess)
                    continue;

                any = true;
                if (usage == 0x0002)
                {
                    log.Append($"[{(feature ? "F" : "I")} 0085/0002] SMBBatteryStatus=0x{raw:X} ");
                    continue;
                }
                bool on = raw != 0;
                log.Append($"[{(feature ? "F" : "I")} 0085/{usage:X4}] {raw} ");
                switch (kind)
                {
                    case 0: chargingFlag |= on; break;
                    case 1: dischargingFlag |= on; break;
                    case 2: fullyCharged |= on; break;
                    case 3: fullyDischarged |= on; break;
                }
            }
        }

        // 2) 按钮字段
        foreach (bool feature in new[] { true, false })
        {
            var buttons = feature ? featureButtons : inputButtons;
            foreach (var bc in buttons)
            {
                if (bc.UsagePage != 0x0085) continue;
                if (!(UsageInButtonCap(bc, 0x0044) || UsageInButtonCap(bc, 0x0045) || UsageInButtonCap(bc, 0x0046)
                      || UsageInButtonCap(bc, 0x0047) || UsageInButtonCap(bc, 0x00D0)))
                    continue;

                int reportType = feature ? HidpFeature : HidpInput;
                var report = GetHidReport(handle, caps, reportType, bc.ReportId, reportCache);
                if (report == null) continue;

                var list = new ushort[128];
                uint len = (uint)list.Length;
                int st = HidP_GetUsages(reportType, 0x0085, 0, list, ref len, preparsed, report, report.Length);
                if (st != HidpStatusSuccess || len == 0) continue;

                any = true;
                for (int i = 0; i < len; i++)
                {
                    switch (list[i])
                    {
                        case 0x0044: chargingFlag = true; break;
                        case 0x0045: dischargingFlag = true; break;
                        case 0x0046: fullyCharged = true; break;
                        case 0x0047: fullyDischarged = true; break;
                        case 0x00D0: break;
                    }
                }
            }
        }

        if (!any) return null;
        if (chargingFlag) return true;
        if (dischargingFlag || fullyCharged || fullyDischarged) return false;
        return null;
    }

    /// <summary>厂商页集合的 Input 报告一次性快照（只读，不启动后台读线程，不向标准鼠标/键盘集合读取）。</summary>
    private static string ReadVendorInputSnapshot(IntPtr handle, HidpCaps caps, List<HidValueCap> inputCaps, List<HidButtonCap> inputButtons)
    {
        var log = new StringBuilder();
        try
        {
            var reportIds = new List<byte>();
            foreach (var c in inputCaps)
                if (!reportIds.Contains(c.ReportId)) reportIds.Add(c.ReportId);
            foreach (var c in inputButtons)
                if (!reportIds.Contains(c.ReportId)) reportIds.Add(c.ReportId);
            if (reportIds.Count == 0) reportIds.Add(0);

            foreach (var rid in reportIds)
            {
                if (log.Length > 260) break;
                int len = caps.InputReportByteLength;
                if (len <= 0) break;
                var buf = new byte[len];
                buf[0] = rid;
                if (!HidD_GetInputReport(handle, buf, len))
                {
                    log.Append($"[I rid=0x{rid:X2}] 失败({Marshal.GetLastWin32Error()}) ");
                    continue;
                }
                int dumpLen = Math.Min(len, 24);
                log.Append($"[I rid=0x{rid:X2}] {BitConverter.ToString(buf, 0, dumpLen).Replace("-", " ")} ");
            }
        }
        catch
        {
            // 读取失败忽略
        }
        return log.ToString();
    }

    private static int ScaleValue(uint raw, int logicalMin, int logicalMax)
    {
        if (logicalMax <= logicalMin) return (int)raw;
        long span = (long)logicalMax - logicalMin;
        double v = ((long)raw - logicalMin) * 100.0 / span;
        if (v < 0) v = 0;
        if (v > 100) v = 100;
        return (int)Math.Round(v);
    }

    // 供 HidppSession 使用
    public static int LastErrorIoPending => ErrorIoPending;
}
