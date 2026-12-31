using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BatteryDisplay.Models;

namespace BatteryDisplay.Services;

/// <summary>一条 HID++ 2.0 响应（或错误响应）。</summary>
internal sealed class HidppReply
{
    public byte ReportId, DeviceIndex, FeatureIndex, FunctionSw, ErrorCode;
    public byte[] Raw = Array.Empty<byte>();
    public bool IsError;
    public byte[] Params => Raw.Length > 4 ? Raw[4..] : Array.Empty<byte>();
    public string RawHex => BitConverter.ToString(Raw).Replace("-", " ");
}

/// <summary>
/// 罗技 HID++ 2.0 会话：通过接收器（或 USB 有线设备）的厂商 HID 接口收发报文。
/// 短报文报告 ID 0x10（7 字节）、长报文 0x11（20 字节）。
/// </summary>
internal sealed class HidppSession : IDisposable
{
    public const byte SwId = 0x01;

    private IntPtr _handle;
    private IntPtr _readEvent;
    private IntPtr _writeEvent;
    private readonly int _inputLen;
    private readonly int _outputLen;
    private readonly bool _canLong;
    private readonly bool _canShort;
    private bool _disposed;

    public byte PreferredReportId { get; private set; } = 0x11;
    public bool TransportKnown { get; private set; }

    private HidppSession(IntPtr handle, int inputLen, int outputLen, bool canLong, bool canShort)
    {
        _handle = handle;
        _inputLen = Math.Max(inputLen, 64);
        _outputLen = outputLen;
        _canLong = canLong;
        _canShort = canShort;
        _readEvent = HidNative.CreateEvent(IntPtr.Zero, true, false, null);
        _writeEvent = HidNative.CreateEvent(IntPtr.Zero, true, false, null);
        PreferredReportId = canLong ? (byte)0x11 : (byte)0x10;
    }

    public static HidppSession? TryOpen(string path)
    {
        IntPtr h = HidNative.CreateFile(path, HidNative.GenericRead | HidNative.GenericWrite, HidNative.FileShareReadWrite,
            IntPtr.Zero, HidNative.OpenExisting, HidNative.FileFlagOverlapped, IntPtr.Zero);
        if (!HidNative.IsValidHandle(h)) return null;

        if (!HidNative.HidD_GetPreparsedData(h, out IntPtr pp))
        {
            HidNative.CloseHandle(h);
            return null;
        }
        try
        {
            if (HidNative.HidP_GetCaps(pp, out var caps) != HidNative.HidpStatusSuccess)
            {
                HidNative.CloseHandle(h);
                return null;
            }
            bool canShort = caps.OutputReportByteLength >= 7 && caps.InputReportByteLength >= 7;
            bool canLong = caps.OutputReportByteLength >= 20 && caps.InputReportByteLength >= 20;
            if (!canShort && !canLong)
            {
                HidNative.CloseHandle(h);
                return null;
            }
            return new HidppSession(h, caps.InputReportByteLength, caps.OutputReportByteLength, canLong, canShort);
        }
        finally
        {
            HidNative.HidD_FreePreparsedData(pp);
        }
    }

    /// <summary>
    /// LIGHTSPEED 接收器空闲后会吞掉第一帧，先发两帧不会被回复的占位帧（设备索引 0xFF、特性 0x7F）。
    /// </summary>
    public void SendDummy()
    {
        bool useLong = PreferredReportId == 0x11;
        for (int i = 0; i < 2; i++)
            SendRaw(0xFF, 0x7F, 0x00, null, useLong);
    }

    private void SendRaw(byte devIndex, byte featureIndex, byte function, byte[]? parameters, bool useLong)
    {
        int sendLen = useLong ? 20 : 7;
        if (!useLong && !_canShort) return;
        if (useLong && !_canLong) return;
        var buf = new byte[sendLen];
        buf[0] = useLong ? (byte)0x11 : (byte)0x10;
        buf[1] = devIndex;
        buf[2] = featureIndex;
        buf[3] = (byte)(((function & 0x0F) << 4) | SwId);
        if (parameters != null)
        {
            int n = Math.Min(parameters.Length, sendLen - 4);
            Array.Copy(parameters, 0, buf, 4, n);
        }
        WriteOverlapped(buf, sendLen, 150);
    }

    /// <summary>按当前首选报文类型发起请求；没有回复时换另一种报文类型再试一次。</summary>
    public HidppReply? RequestWithFallback(byte devIndex, byte featureIndex, byte function, byte[]? parameters = null, int timeoutMs = 300)
    {
        bool useLong = PreferredReportId == 0x11;
        if (useLong && !_canLong) useLong = false;
        if (!useLong && !_canShort) useLong = true;

        var r = RequestRaw(devIndex, featureIndex, function, parameters, useLong, timeoutMs);
        if (r != null)
        {
            TransportKnown = true;
            return r;
        }
        if (TransportKnown) return null;

        bool otherLong = !useLong;
        if (otherLong && !_canLong) return null;
        if (!otherLong && !_canShort) return null;

        r = RequestRaw(devIndex, featureIndex, function, parameters, otherLong, timeoutMs);
        if (r != null)
        {
            TransportKnown = true;
            PreferredReportId = (byte)(otherLong ? 0x11 : 0x10);
        }
        return r;
    }

    private HidppReply? RequestRaw(byte devIndex, byte featureIndex, byte function, byte[]? parameters, bool useLong, int timeoutMs)
    {
        int sendLen = useLong ? 20 : 7;
        byte reportId = useLong ? (byte)0x11 : (byte)0x10;
        var buf = new byte[sendLen];
        buf[0] = reportId;
        buf[1] = devIndex;
        buf[2] = featureIndex;
        buf[3] = (byte)(((function & 0x0F) << 4) | SwId);
        if (parameters != null)
        {
            int n = Math.Min(parameters.Length, sendLen - 4);
            Array.Copy(parameters, 0, buf, 4, n);
        }
        if (!WriteOverlapped(buf, sendLen, 200)) return null;

        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int remain = (int)(deadline - Environment.TickCount64);
            if (remain <= 0) return null;
            byte[]? data = ReadOverlapped(remain);
            if (data == null || data.Length < 7) continue;
            if (data[0] != 0x10 && data[0] != 0x11 && data[0] != 0x12) continue;
            if (data[1] != devIndex) continue;

            byte fnSw = data[3];
            bool swOk = (fnSw & 0x0F) == SwId;
            // 正常响应：特性索引与功能号都回显
            if (data[2] == featureIndex && swOk && ((fnSw >> 4) & 0x0F) == (function & 0x0F))
            {
                return new HidppReply
                {
                    ReportId = data[0], DeviceIndex = data[1], FeatureIndex = data[2],
                    FunctionSw = fnSw, Raw = data, IsError = false,
                };
            }
            // 错误响应：特性索引 0xFF，或功能号高半字节为 0xF
            if (swOk && (data[2] == 0xFF || ((fnSw >> 4) & 0x0F) == 0x0F))
            {
                return new HidppReply
                {
                    ReportId = data[0], DeviceIndex = data[1], FeatureIndex = data[2],
                    FunctionSw = fnSw, Raw = data, IsError = true,
                    ErrorCode = data.Length > 5 ? data[5] : (data.Length > 4 ? data[4] : (byte)0),
                };
            }
        }
    }

    private bool WriteOverlapped(byte[] data, int length, int timeoutMs)
    {
        if (_disposed) return false;
        try
        {
            HidNative.ResetEvent(_writeEvent);
            var ov = new NativeOverlapped { EventHandle = _writeEvent };
            if (HidNative.WriteFile(_handle, data, length, out _, ref ov)) return true;
            if (Marshal.GetLastWin32Error() != HidNative.LastErrorIoPending) return false;
            uint w = HidNative.WaitForSingleObject(_writeEvent, (uint)Math.Max(1, timeoutMs));
            if (w != HidNative.WaitObject0)
            {
                HidNative.CancelIo(_handle);
                HidNative.GetOverlappedResult(_handle, ref ov, out _, true);
                return false;
            }
            return HidNative.GetOverlappedResult(_handle, ref ov, out _, false);
        }
        catch
        {
            return false;
        }
    }

    private byte[]? ReadOverlapped(int timeoutMs)
    {
        if (_disposed) return null;
        try
        {
            var buf = new byte[_inputLen];
            HidNative.ResetEvent(_readEvent);
            var ov = new NativeOverlapped { EventHandle = _readEvent };
            int read;
            if (!HidNative.ReadFile(_handle, buf, buf.Length, out read, ref ov))
            {
                if (Marshal.GetLastWin32Error() != HidNative.LastErrorIoPending) return null;
                uint w = HidNative.WaitForSingleObject(_readEvent, (uint)Math.Max(1, timeoutMs));
                if (w != HidNative.WaitObject0)
                {
                    HidNative.CancelIo(_handle);
                    HidNative.GetOverlappedResult(_handle, ref ov, out read, true);
                    return null;
                }
                if (!HidNative.GetOverlappedResult(_handle, ref ov, out read, false)) return null;
            }
            if (read <= 0) return null;
            var data = new byte[read];
            Array.Copy(buf, data, read);
            return data;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_readEvent != IntPtr.Zero) { HidNative.CloseHandle(_readEvent); _readEvent = IntPtr.Zero; }
        if (_writeEvent != IntPtr.Zero) { HidNative.CloseHandle(_writeEvent); _writeEvent = IntPtr.Zero; }
        if (_handle != IntPtr.Zero) { HidNative.CloseHandle(_handle); _handle = IntPtr.Zero; }
    }
}

/// <summary>
/// 罗技 HID++ 2.0 设备电量读取（不依赖 Logi Options+ / G HUB）。
/// 支持接收器（Unifying / Lightspeed / Bolt 等）后面的无线设备与 USB 有线设备。
/// </summary>
internal static class LogitechHidppService
{
    public const ushort LogitechVid = 0x046D;

    private const ushort FeatureRoot = 0x0000;
    private const ushort FeatureDeviceName = 0x0005;
    private const ushort FeatureBatteryLevelStatus = 0x1000;
    private const ushort FeatureBatteryVoltage = 0x1001;
    private const ushort FeatureUnifiedBattery = 0x1004;
    private const byte ReceiverSelfIndex = 0xFF;

    /// <summary>读取所有罗技无线/有线设备的电量。</summary>
    public static List<DeviceBattery> ReadAll(List<HidInterfaceInfo>? interfaces = null)
    {
        var result = new List<DeviceBattery>();
        try
        {
            interfaces ??= HidNative.Enumerate();
            var candidates = interfaces
                .Where(i => i.Opened && i.VendorId == LogitechVid && i.UsagePage == 0xFF00)
                .ToList();

            var doneReceivers = new HashSet<string>();
            foreach (var iface in candidates)
            {
                string key = iface.Identity;
                if (doneReceivers.Contains(key)) continue;
                using var session = HidppSession.TryOpen(iface.DevicePath);
                if (session == null) continue;
                var devices = ReadReceiverDevices(session, iface);
                if (devices.Count > 0)
                {
                    doneReceivers.Add(key);
                    result.AddRange(devices);
                }
            }
        }
        catch
        {
            // 任何异常都不影响其它来源的设备
        }
        return result;
    }

    private static List<DeviceBattery> ReadReceiverDevices(HidppSession session, HidInterfaceInfo iface)
    {
        var list = new List<DeviceBattery>();
        session.SendDummy();

        // 接收器通常在 0xC5xx 段（Unifying/Bolt/Lightspeed/Nano）；非接收器视为 USB 有线设备，设备自身在 0xFF
        bool isReceiver = iface.ProductId >= 0xC500 && iface.ProductId <= 0xC5FF;
        var slots = new List<byte> { 1, 2, 3, 4, 5, 6 };
        if (!isReceiver) slots.Add(ReceiverSelfIndex);

        foreach (byte slot in slots)
        {
            var battery = ReadSlotBattery(session, slot);
            if (battery == null) continue;

            string? queried = TryGetDeviceName(session, slot);
            bool isSelf = slot == ReceiverSelfIndex;
            string displayName = !string.IsNullOrWhiteSpace(queried)
                ? queried!.Trim()
                : (isSelf ? "罗技 USB 设备" : $"罗技无线设备 {slot}");

            list.Add(new DeviceBattery
            {
                Name = displayName,
                BatteryLevel = battery.Value.Level,
                IsCharging = battery.Value.Charging,
                Category = DeviceBattery.InferCategory(displayName),
                Brand = "罗技",
                Model = !string.IsNullOrWhiteSpace(queried) ? displayName : (isSelf ? "USB 设备" : $"无线设备 {slot}"),
                ConnectionType = isSelf ? "USB 有线" : "USB 接收器",
                Address = "—",
            });
        }
        return list;
    }

    private static (int Level, bool? Charging)? ReadSlotBattery(HidppSession session, byte slot)
    {
        // 0x1004 统一电池（新设备）：功能 1 getStatus → [电量%, 电量档位掩码, 充电状态, ...]
        byte? feat = GetFeature(session, slot, FeatureUnifiedBattery);
        if (feat is > 0)
        {
            var r = session.RequestWithFallback(slot, feat.Value, 0x01);
            if (r is { IsError: false } && r.Params.Length >= 3)
            {
                int level = r.Params[0];
                if (level >= 0 && level <= 100)
                    return (level, ChargingFromStatus(r.Params[2]));
            }
        }

        // 0x1000 电量状态（较旧设备）：功能 0 getBatteryLevelStatus → [电量%, 下一档电量, 充电状态]
        feat = GetFeature(session, slot, FeatureBatteryLevelStatus);
        if (feat is > 0)
        {
            var r = session.RequestWithFallback(slot, feat.Value, 0x00);
            if (r is { IsError: false } && r.Params.Length >= 3)
            {
                int level = r.Params[0];
                if (level >= 0 && level <= 100)
                    return (level, ChargingFromStatus(r.Params[2]));
            }
        }

        // 0x1001 只有电压（mV），需要按电池放电曲线换算，暂不使用
        return null;
    }

    /// <summary>充电状态码（0x1000 / 0x1004 通用）：0 放电，1 充电中，2 充电后期，3 已充满，4 慢速充电，其余为异常/未知。</summary>
    private static bool? ChargingFromStatus(byte status) => status switch
    {
        0 => false,
        1 or 2 or 4 => true,
        3 => false,
        _ => null,
    };

    private static byte? GetFeature(HidppSession session, byte slot, ushort featureId)
    {
        var r = session.RequestWithFallback(slot, 0x00, 0x00, new[] { (byte)(featureId >> 8), (byte)(featureId & 0xFF) });
        if (r is not { IsError: false } || r.Params.Length < 1) return null;
        byte index = r.Params[0];
        return index == 0 ? null : index;
    }

    /// <summary>特性 0x0005 Device Name：功能 0 getCount，功能 1 getName(起始字节索引) 分块读取。</summary>
    private static string? TryGetDeviceName(HidppSession session, byte slot)
    {
        try
        {
            byte? feat = GetFeature(session, slot, FeatureDeviceName);
            if (feat is not > 0) return null;

            var countReply = session.RequestWithFallback(slot, feat.Value, 0x00);
            if (countReply is not { IsError: false } || countReply.Params.Length < 1) return null;
            int length = countReply.Params[0];
            if (length <= 0 || length > 64) return null;

            var sb = new StringBuilder();
            int offset = 0;
            while (offset < length && sb.Length < length)
            {
                var r = session.RequestWithFallback(slot, feat.Value, 0x01, new[] { (byte)offset });
                if (r is not { IsError: false } || r.Params.Length == 0) break;
                int added = 0;
                foreach (byte b in r.Params)
                {
                    if (b == 0 || sb.Length >= length) break;
                    sb.Append((char)b);
                    added++;
                }
                if (added == 0) break;
                offset += added;
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>供 --probe-hid 使用：对罗技厂商接口做 HID++ 探测并返回原始报文。</summary>
    internal static string BuildProbe(HidInterfaceInfo iface)
    {
        var sb = new StringBuilder();
        using var session = HidppSession.TryOpen(iface.DevicePath);
        if (session == null)
        {
            sb.AppendLine("    [HID++] 无法以读写方式打开该接口（可能被其它程序独占）");
            return sb.ToString();
        }
        sb.AppendLine($"    [HID++] 首选报文 ID=0x{session.PreferredReportId:X2}");
        session.SendDummy();

        foreach (byte slot in new byte[] { 1, 2, 3, 4, 5, 6, 0xFF })
        {
            var rootReply = session.RequestWithFallback(slot, 0x00, 0x00, new byte[] { 0x10, 0x04 });
            if (rootReply == null)
            {
                sb.AppendLine($"    槽位 {slot}: 无回复");
                continue;
            }
            sb.AppendLine($"    槽位 {slot}: 有通讯（回报报文 ID=0x{session.PreferredReportId:X2}）");
            sb.AppendLine($"      root.getFeature(0x1004) -> {(rootReply.IsError ? $"错误码=0x{rootReply.ErrorCode:X2}" : $"featureIndex=0x{rootReply.Params.ElementAtOrDefault(0):X2}")} 原始: {rootReply.RawHex}");

            ProbeFeatureCall(session, slot, FeatureUnifiedBattery, 0x01, null, "0x1004 getStatus", sb);
            ProbeFeatureCall(session, slot, FeatureBatteryLevelStatus, 0x00, null, "0x1000 getStatus", sb);
            ProbeFeatureCall(session, slot, FeatureBatteryVoltage, 0x00, null, "0x1001 getVoltage", sb);
            ProbeFeatureCall(session, slot, FeatureDeviceName, 0x00, null, "0x0005 getNameLength", sb);
            ProbeFeatureCall(session, slot, FeatureDeviceName, 0x01, new byte[] { 0x00 }, "0x0005 getName(0)", sb);
            ProbeFeatureCall(session, slot, 0x0003, 0x00, null, "0x0003 getDeviceInfo", sb);
            ProbeFeatureCall(session, slot, 0x0002, 0x00, null, "0x0002 getCount", sb);
        }
        return sb.ToString();
    }

    private static void ProbeFeatureCall(HidppSession session, byte slot, ushort featureId, byte function, byte[]? parms, string label, StringBuilder sb)
    {
        byte? feat = GetFeature(session, slot, featureId);
        if (feat is not > 0)
        {
            sb.AppendLine($"      {label}: 特性不存在");
            return;
        }
        var r = session.RequestWithFallback(slot, feat.Value, function, parms);
        if (r == null)
        {
            sb.AppendLine($"      {label}: 无回复");
            return;
        }
        sb.AppendLine(r.IsError
            ? $"      {label}: 错误码=0x{r.ErrorCode:X2} 原始: {r.RawHex}"
            : $"      {label}: 原始: {r.RawHex}");
    }
}
