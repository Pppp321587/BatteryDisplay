using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace BatteryDisplay.Services;

/// <summary>HID 值字段信息（HidP_GetValueCaps 的简化结果）。</summary>
internal sealed record HidValueCap(int ReportType, ushort UsagePage, ushort Usage, byte ReportId, ushort BitSize, int LogicalMin, int LogicalMax);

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
    public bool BatteryReadOk;
    public int BatteryPercent;
    public string BatteryDetail = "";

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

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, int memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, int detailDataSize, out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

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
    private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, out uint usageValue, IntPtr preparsedData, byte[] report, int reportLength);

    /// <summary>标准电池用法（按优先级）：Generic Device Controls / Digitizer / Battery System。</summary>
    private static readonly (ushort Page, ushort Usage)[] BatteryUsages =
    {
        (0x0006, 0x0020), // Generic Device Controls: Battery Strength（最常见）
        (0x000D, 0x003B), // Digitizer: Battery Strength（触控笔等）
        (0x0085, 0x0001), // Battery System: State of Charge
        (0x0085, 0x0065), // Battery System: State of Charge
        (0x0085, 0x0064), // Battery System: Relative State of Charge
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
                info.BatteryReadOk = TryReadBattery(h, caps, pp, info.FeatureValueCaps, info.InputValueCaps, out int percent, out string detail);
                info.BatteryPercent = percent;
                info.BatteryDetail = detail;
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

    /// <summary>按标准电池用法读取电量百分比（先 Feature 报告，再 Input 报告）。</summary>
    private static bool TryReadBattery(IntPtr handle, HidpCaps caps, IntPtr preparsed,
        List<HidValueCap> featureCaps, List<HidValueCap> inputCaps, out int percent, out string detail)
    {
        percent = 0;
        var log = new StringBuilder();
        foreach (var (page, usage) in BatteryUsages)
        {
            foreach (bool feature in new[] { true, false })
            {
                var list = feature ? featureCaps : inputCaps;
                HidValueCap? cap = null;
                foreach (var c in list)
                {
                    if (c.UsagePage == page && c.Usage == usage) { cap = c; break; }
                }
                if (cap == null) continue;

                int reportLen = feature ? caps.FeatureReportByteLength : caps.InputReportByteLength;
                if (reportLen <= 0) continue;
                var buf = new byte[reportLen];
                buf[0] = cap.ReportId;
                bool ok = feature ? HidD_GetFeature(handle, buf, reportLen) : HidD_GetInputReport(handle, buf, reportLen);
                if (!ok)
                {
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] GetReport失败({Marshal.GetLastWin32Error()}) ");
                    continue;
                }
                int st = HidP_GetUsageValue(feature ? HidpFeature : HidpInput, page, 0, usage, out uint raw, preparsed, buf, reportLen);
                if (st != HidpStatusSuccess)
                {
                    log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] GetUsageValue=0x{st:X8} ");
                    continue;
                }
                int value = ScaleValue(raw, cap.LogicalMin, cap.LogicalMax);
                log.Append($"[{(feature ? "F" : "I")} {page:X4}/{usage:X4}] raw={raw}→{value}% (rid=0x{cap.ReportId:X2}) ");
                if (value >= 0 && value <= 100)
                {
                    percent = value;
                    detail = log.ToString();
                    return true;
                }
            }
        }
        detail = log.ToString();
        return false;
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
