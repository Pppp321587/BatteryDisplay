using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BatteryDisplay.Models;

namespace BatteryDisplay.Services;

/// <summary>
/// 华硕 ROG 无线鼠标：通过接收器的 HID Output Report 读取电量与充电状态，不需要 Armoury Crate。
/// - 普通 ROG 接收器：报告 ID 0，发送 00 12 07 + 补零（65 字节），回复 12 07 帧头，电量 +4、充电 +9；
/// - ROG OMNI / SpeedNova 8K 接收器：鼠标通道报告 ID 3（64 字节），发送 03 12 07 + 补零，解析偏移相同。
/// </summary>
internal static class AsusRogHidService
{
    private const ushort AsusVid = 0x0B05;
    private const ushort PidRogOmni = 0x1ACE;
    private const ushort PidSpeedNova8K = 0x1AD0;

    /// <summary>旧款设备电量是 0-4 档位（×25）的型号。</summary>
    private static readonly HashSet<ushort> OldLevelModels = new() { 0x1947, 0x1949 };

    public static List<DeviceBattery> ReadAll(List<HidInterfaceInfo>? interfaces = null)
    {
        var result = new List<DeviceBattery>();
        try
        {
            interfaces ??= HidNative.Enumerate();
            var candidates = interfaces
                .Where(IsCandidate)
                .OrderByDescending(i => i.DevicePath.Contains("col03", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var done = new HashSet<string>();
            foreach (var iface in candidates)
            {
                if (done.Contains(iface.Identity)) continue;
                try
                {
                    var battery = ReadMouseBattery(iface);
                    if (battery == null) continue;
                    done.Add(iface.Identity);
                    result.Add(BuildDevice(iface, battery.Value.Level, battery.Value.Charging));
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

    internal static bool IsCandidate(HidInterfaceInfo i) =>
        i.Opened && i.VendorId == AsusVid
        && i.InputReportByteLength >= 63 && i.OutputReportByteLength >= 63
        && (i.UsagePage >= 0xFF00 || LooksLikeRog(i));

    private static bool LooksLikeRog(HidInterfaceInfo i)
    {
        string text = (i.Manufacturer + " " + i.Product).ToUpperInvariant();
        return text.Contains("ASUS") || text.Contains("ROG") || text.Contains("TUF") || text.Contains("REPUBLIC OF GAMERS");
    }

    private static bool IsOmni(HidInterfaceInfo i) =>
        i.ProductId == PidRogOmni || i.ProductId == PidSpeedNova8K || i.UsagePage == 0xFF01;

    private static (int Level, bool? Charging)? ReadMouseBattery(HidInterfaceInfo iface)
    {
        using var ch = HidOverlappedChannel.Open(iface.DevicePath);
        if (ch == null) return null;

        // OMNI 先试报告 ID 3（鼠标通道）；普通接收器先试报告 ID 0（65 字节）
        byte[] reportIds = IsOmni(iface) ? new byte[] { 0x03, 0x00 } : new byte[] { 0x00, 0x03 };
        foreach (byte rid in reportIds)
        {
            var parsed = TryExchange(ch, iface, rid);
            if (parsed != null) return parsed;
        }
        return null;
    }

    private static (int Level, bool? Charging)? TryExchange(HidOverlappedChannel ch, HidInterfaceInfo iface, byte reportId)
    {
        var variants = new List<(byte[] Buf, int Len)>();
        if (reportId == 0)
        {
            if (ch.OutputReportByteLength == 64)
            {
                // 报告长度 64：分别尝试“带报告 ID 0 的 64 字节”和“不带报告 ID 的 64 字节”
                var b1 = new byte[64];
                b1[1] = 0x12; b1[2] = 0x07;
                variants.Add((b1, 64));
                var b2 = new byte[64];
                b2[0] = 0x12; b2[1] = 0x07;
                variants.Add((b2, 64));
            }
            else
            {
                var b = new byte[65];
                b[0] = 0x00;
                b[1] = 0x12; b[2] = 0x07;
                variants.Add((b, 65));
            }
        }
        else
        {
            int len = ch.OutputReportByteLength >= 64 ? 64 : ch.OutputReportByteLength;
            if (len < 7) return null;
            var b = new byte[len];
            b[0] = reportId;
            b[1] = 0x12; b[2] = 0x07;
            variants.Add((b, len));
        }

        foreach (var (buf, len) in variants)
        {
            if (!ch.Write(buf, len, 200)) continue;
            var parsed = WaitReply(ch, iface, 450);
            if (parsed != null) return parsed;
        }
        return null;
    }

    private static (int Level, bool? Charging)? WaitReply(HidOverlappedChannel ch, HidInterfaceInfo iface, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int remain = (int)(deadline - Environment.TickCount64);
            if (remain <= 0) return null;
            byte[]? data = ch.Read(remain);
            if (data == null) return null;

            // 查找帧头 12 07（可能在索引 0 或 1：有无报告 ID 字节）
            int magic = -1;
            for (int i = 0; i <= 1 && i + 1 < data.Length; i++)
            {
                if (data[i] == 0x12 && data[i + 1] == 0x07) { magic = i; break; }
            }
            if (magic < 0) continue; // 其它报告，继续等待

            int batteryIdx = magic + 4;
            int chargeIdx = magic + 9;
            if (data.Length <= chargeIdx) continue;

            byte b = data[batteryIdx];
            byte next = data[magic + 5];
            byte charge = data[chargeIdx];

            if (b == 0xFF && next == 0xAA) return null; // 鼠标休眠 / 不支持
            if (b == 0 && charge == 0) return null;      // 无效读数

            int level = OldLevelModels.Contains(iface.ProductId) ? b * 25 : b;
            if (level < 0 || level > 100) return null;

            return (level, charge != 0);
        }
    }

    private static DeviceBattery BuildDevice(HidInterfaceInfo iface, int level, bool? charging)
    {
        bool omni = iface.ProductId == PidRogOmni || iface.ProductId == PidSpeedNova8K;
        string product = iface.Product.Trim();
        bool genericName = omni || string.IsNullOrWhiteSpace(product)
            || product.Contains("Receiver", StringComparison.OrdinalIgnoreCase)
            || product.Contains("Dongle", StringComparison.OrdinalIgnoreCase);
        string name = genericName ? "ROG 无线鼠标" : product;

        var cat = DeviceBattery.InferCategory(name);
        if (cat == DeviceCategory.Other) cat = DeviceCategory.Mouse;

        return new DeviceBattery
        {
            Name = name,
            BatteryLevel = level,
            IsCharging = charging,
            Category = cat,
            Brand = "ASUS ROG",
            Model = genericName ? "无线鼠标" : name,
            ConnectionType = "USB 接收器",
            Address = "—",
        };
    }

    /// <summary>供 --probe-hid 使用：尝试 ROG 协议并输出原始请求/回复。</summary>
    internal static string BuildProbe(HidInterfaceInfo iface)
    {
        var sb = new StringBuilder();
        using var ch = HidOverlappedChannel.Open(iface.DevicePath);
        if (ch == null)
        {
            sb.AppendLine("    [ROG HID] 无法以读写方式打开该接口");
            return sb.ToString();
        }
        sb.AppendLine($"    [ROG HID] 报告长度 Input={ch.InputReportByteLength} Output={ch.OutputReportByteLength} UsagePage=0x{iface.UsagePage:X4}");

        foreach (byte rid in new[] { (byte)0x00, (byte)0x03 })
        {
            var buf = new byte[65];
            buf[0] = rid;
            buf[1] = 0x12; buf[2] = 0x07;
            int sendLen = rid == 0 ? (ch.OutputReportByteLength == 64 ? 64 : 65) : (ch.OutputReportByteLength >= 64 ? 64 : ch.OutputReportByteLength);
            if (sendLen < 7) continue;
            if (!ch.Write(buf, sendLen, 200))
            {
                sb.AppendLine($"    [ROG HID] 报告ID 0x{rid:X2} 写入失败 (Win32 {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
                continue;
            }
            sb.AppendLine($"    [ROG HID] 报告ID 0x{rid:X2} 已发送 {sendLen} 字节，等待回复…");
            long deadline = Environment.TickCount64 + 600;
            bool got = false;
            while (Environment.TickCount64 < deadline)
            {
                int remain = (int)(deadline - Environment.TickCount64);
                if (remain <= 0) break;
                var data = ch.Read(remain);
                if (data == null) break;
                got = true;
                sb.AppendLine($"      收到 {data.Length} 字节: {BitConverter.ToString(data).Replace("-", " ")}");
                break;
            }
            if (!got) sb.AppendLine("      无回复");
        }
        return sb.ToString();
    }
}
