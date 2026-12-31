using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace BatteryDisplay.Services;

/// <summary>--probe-hid 命令行探测：枚举 HID 接口并生成诊断报告（只读）。</summary>
public static class HidProbeService
{
    public static string BuildReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine("设备电量 · HID 探测报告");
        sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("说明: 仅枚举与读取，不修改任何系统设置或设备状态。");
        sb.AppendLine();

        List<HidInterfaceInfo> list;
        try
        {
            list = HidNative.Enumerate();
        }
        catch (Exception ex)
        {
            sb.AppendLine("枚举 HID 接口失败: " + ex.Message);
            return sb.ToString();
        }

        sb.AppendLine($"共枚举到 {list.Count} 个 HID 接口");
        sb.AppendLine();

        int index = 0;
        foreach (var i in list)
        {
            index++;
            sb.AppendLine($"[{index}] {i.DevicePath}");
            if (!i.Opened)
            {
                sb.AppendLine($"    无法打开 (Win32 错误 {i.OpenError})");
                sb.AppendLine();
                continue;
            }
            sb.AppendLine($"    VID=0x{i.VendorId:X4} PID=0x{i.ProductId:X4} 版本=0x{i.Version:X4}");
            sb.AppendLine($"    厂商: {Fmt(i.Manufacturer)} | 产品: {Fmt(i.Product)} | 序列号: {Fmt(i.Serial)}");
            sb.AppendLine($"    顶层用法: UsagePage=0x{i.UsagePage:X4} Usage=0x{i.Usage:X4}");
            sb.AppendLine($"    报告长度: Input={i.InputReportByteLength} Output={i.OutputReportByteLength} Feature={i.FeatureReportByteLength}");

            var interesting = i.FeatureValueCaps.Concat(i.InputValueCaps)
                .Where(c => c.UsagePage == 0x85 || c.UsagePage == 0x06 || c.UsagePage == 0x0D || c.UsagePage >= 0xFF00)
                .ToList();
            if (interesting.Count > 0)
            {
                sb.AppendLine("    相关值字段 (电池页/厂商页):");
                foreach (var c in interesting.Take(48))
                {
                    string type = c.ReportType == HidNative.HidpFeature ? "Feature" : "Input";
                    sb.AppendLine($"      {type} page=0x{c.UsagePage:X4} usage=0x{c.Usage:X4} reportId=0x{c.ReportId:X2} bits={c.BitSize} min={c.LogicalMin} max={c.LogicalMax}");
                }
            }

            if (i.BatteryReadOk || i.BatteryDetail.Length > 0)
            {
                sb.AppendLine($"    标准 HID 电池读取: {(i.BatteryReadOk ? $"成功 {i.BatteryPercent}%" : "未读到")}");
                sb.AppendLine($"      详情: {i.BatteryDetail}");
            }

            if (i.VendorId == LogitechHidppService.LogitechVid && i.UsagePage == 0xFF00)
                sb.Append(LogitechHidppService.BuildProbe(i));

            if (i.VendorId == 0x1532 && i.FeatureReportByteLength >= 91)
                sb.Append(RazerHidBatteryService.BuildProbe(i));

            if (AsusRogHidService.IsCandidate(i))
                sb.Append(AsusRogHidService.BuildProbe(i));

            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string Fmt(string s) => string.IsNullOrEmpty(s) ? "(空)" : s;
}
