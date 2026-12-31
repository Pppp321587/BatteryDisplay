using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using BatteryDisplay.Models;

namespace BatteryDisplay.Services;

/// <summary>
/// 雷蛇鼠标/键盘：直接通过接收器（或设备）的 90 字节 HID Feature 报文读取电量与充电状态，
/// 不需要安装或运行 Synapse。
/// 报文结构（报告 ID 0 + 90 字节）：status, txnId, remaining(2), proto, dataSize, class, cmd, args..., CRC(XOR).
/// </summary>
internal static class RazerHidBatteryService
{
    private const ushort RazerVid = 0x1532;
    private const int ReportBufferLength = 91; // 报告 ID(0x00) + 90 字节

    private const byte CmdClassPower = 0x07;
    private const byte CmdGetBattery = 0x80;
    private const byte CmdGetCharging = 0x84;
    private const byte StatusBusy = 0x01;
    private const byte StatusSuccess = 0x02;

    /// <summary>不同型号鼠标/键盘使用不同事务号，依次尝试。</summary>
    private static readonly byte[] TransactionIds = { 0x1F, 0x3F, 0x9F, 0xFF };

    public static List<DeviceBattery> ReadAll(List<HidInterfaceInfo>? interfaces = null)
    {
        var result = new List<DeviceBattery>();
        try
        {
            interfaces ??= HidNative.Enumerate();
            var candidates = interfaces
                .Where(i => i.Opened && i.VendorId == RazerVid && i.FeatureReportByteLength >= ReportBufferLength)
                .ToList();

            foreach (var iface in candidates)
            {
                try
                {
                    var (level, charging) = ReadDevice(iface);
                    if (level == null) continue;

                    string name = BuildName(iface);
                    var (brand, model) = DeviceBattery.ParseBrandModel(name);
                    if (string.IsNullOrEmpty(brand)) brand = "Razer";
                    if (string.IsNullOrEmpty(model)) model = "无线设备";

                    result.Add(new DeviceBattery
                    {
                        Name = name,
                        BatteryLevel = level,
                        IsCharging = charging,
                        Category = DeviceBattery.InferCategory(name),
                        Brand = brand,
                        Model = model,
                        ConnectionType = "USB 接收器",
                        Address = "—",
                    });
                }
                catch
                {
                    // 单个接口失败不影响其它接口
                }
            }
        }
        catch
        {
            // 忽略异常
        }
        return result;
    }

    private static string BuildName(HidInterfaceInfo iface)
    {
        string product = iface.Product.Trim();
        if (!string.IsNullOrWhiteSpace(product)) return product;
        return "Razer 无线设备";
    }

    private static (int? Level, bool? Charging) ReadDevice(HidInterfaceInfo iface)
    {
        IntPtr h = HidNative.Open(iface.DevicePath, readWrite: false);
        if (!HidNative.IsValidHandle(h)) return (null, null);
        try
        {
            foreach (byte txn in TransactionIds)
            {
                var (status, resp) = Query(h, txn, CmdGetBattery, 420);
                if (status == StatusSuccess)
                {
                    byte raw = resp[10];
                    int level = (int)Math.Round(raw * 100.0 / 255.0);
                    level = Math.Clamp(level, 0, 100);

                    bool? charging = null;
                    var (cStatus, cResp) = Query(h, txn, CmdGetCharging, 380);
                    if (cStatus == StatusSuccess)
                        charging = cResp[10] != 0;

                    return (level, charging);
                }
                if (status == 0x05) break; // 不支持该命令，换事务号也无意义
            }
            return (null, null);
        }
        finally
        {
            HidNative.CloseHandle(h);
        }
    }

    /// <summary>发送一条命令并轮询响应；返回状态码与响应原始报文。</summary>
    private static (byte Status, byte[] Raw) Query(IntPtr h, byte txn, byte cmdId, int timeoutMs)
    {
        var req = BuildReport(txn, cmdId);
        var empty = new byte[ReportBufferLength];
        if (!HidNative.HidD_SetFeature(h, req, ReportBufferLength)) return (0, empty);

        long deadline = Environment.TickCount64 + timeoutMs;
        var resp = new byte[ReportBufferLength];
        while (true)
        {
            Thread.Sleep(50);
            Array.Clear(resp, 0, resp.Length);
            if (HidNative.HidD_GetFeature(h, resp, ReportBufferLength))
            {
                byte status = resp[1];
                bool echo = resp[7] == CmdClassPower && resp[8] == cmdId;
                if (echo && status == StatusSuccess)
                    return (status, (byte[])resp.Clone());
                if (echo && status != 0 && status != StatusBusy)
                    return (status, (byte[])resp.Clone());
            }
            if (Environment.TickCount64 >= deadline) break;
        }
        return (0, empty);
    }

    private static byte[] BuildReport(byte txn, byte cmdId)
    {
        var buf = new byte[ReportBufferLength];
        buf[0] = 0x00; // 报告 ID
        buf[1] = 0x00; // status
        buf[2] = txn;
        // buf[3..4] remaining packets = 0
        buf[5] = 0x00; // protocol type
        buf[6] = 0x02; // data size
        buf[7] = CmdClassPower;
        buf[8] = cmdId;
        buf[9] = 0x00; // arg[0] reserved
        buf[10] = 0x00; // arg[1] value
        byte crc = 0;
        for (int i = 3; i <= 88; i++) crc ^= buf[i];
        buf[89] = crc;
        buf[90] = 0x00;
        return buf;
    }

    /// <summary>供 --probe-hid 使用：尝试雷蛇 Feature 协议并返回原始报文。</summary>
    internal static string BuildProbe(HidInterfaceInfo iface)
    {
        var sb = new StringBuilder();
        IntPtr h = HidNative.Open(iface.DevicePath, readWrite: false);
        if (!HidNative.IsValidHandle(h))
        {
            sb.AppendLine("    [Razer HID] 无法打开接口");
            return sb.ToString();
        }
        try
        {
            foreach (byte txn in TransactionIds)
            {
                var (status, resp) = Query(h, txn, CmdGetBattery, 380);
                string hex = BitConverter.ToString(resp).Replace("-", " ");
                if (status == StatusSuccess)
                {
                    int level = (int)Math.Round(resp[10] * 100.0 / 255.0);
                    sb.AppendLine($"    [Razer HID] 事务号 0x{txn:X2} 电量成功: raw={resp[10]} → {level}%");
                    sb.AppendLine($"      原始: {hex}");
                    var (cStatus, cResp) = Query(h, txn, CmdGetCharging, 380);
                    sb.AppendLine(cStatus == StatusSuccess
                        ? $"      充电查询: raw={cResp[10]} ({(cResp[10] != 0 ? "充电中" : "未充电")}) 原始: {BitConverter.ToString(cResp).Replace("-", " ")}"
                        : $"      充电查询: 状态=0x{cStatus:X2}");
                    break;
                }
                sb.AppendLine($"    [Razer HID] 事务号 0x{txn:X2} 电量查询: 状态=0x{status:X2} 原始: {hex}");
            }
        }
        finally
        {
            HidNative.CloseHandle(h);
        }
        return sb.ToString();
    }
}
