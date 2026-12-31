using System.Collections.Generic;
using BatteryDisplay.Models;

namespace BatteryDisplay.Services;

/// <summary>
/// USB HID 设备电量读取：
/// 1) 标准 HID 电池用法（任意品牌，只要设备按标准上报即可读到）；
/// 2) 罗技 HID++ 2.0（Unifying / Lightspeed / Bolt 接收器后面的无线设备与有线设备）。
/// 不依赖任何厂商驱动或 App。
/// </summary>
public static class HidDeviceBatteryService
{
    /// <summary>常见 USB 厂商 ID → 品牌名（仅用于显示）。</summary>
    private static readonly Dictionary<ushort, string> VendorNames = new()
    {
        [0x046D] = "罗技",
        [0x045E] = "Microsoft",
        [0x413C] = "Dell",
        [0x03F0] = "HP",
        [0x17EF] = "Lenovo",
        [0x0B05] = "ASUS",
        [0x3434] = "Keychron",
        [0x24AE] = "雷柏",
        [0x05AC] = "Apple",
        [0x0951] = "HyperX",
        [0x1038] = "SteelSeries",
        [0x1B1C] = "Corsair",
        [0x046A] = "Cherry",
        [0x0C45] = "Sonix",
        [0x04D9] = "Holtek",
    };

    /// <summary>读取所有 USB HID 设备电量。</summary>
    public static List<DeviceBattery> ReadAll()
    {
        var result = new List<DeviceBattery>();
        try
        {
            List<HidInterfaceInfo> interfaces = HidNative.Enumerate();

            // 1) 罗技 HID++（接收器后面的无线设备、USB 有线设备）
            var logitech = LogitechHidppService.ReadAll(interfaces);
            bool logitechFound = logitech.Count > 0;
            result.AddRange(logitech);

            // 2) 雷蛇（90 字节 Feature 报文直读，不依赖 Synapse）
            var razerHid = RazerHidBatteryService.ReadAll(interfaces);
            bool razerHidFound = razerHid.Count > 0;
            result.AddRange(razerHid);

            // 3) 华硕 ROG 无线鼠标（Output 报文直读，不依赖 Armoury Crate）
            var rog = AsusRogHidService.ReadAll(interfaces);
            bool rogFound = rog.Count > 0;
            result.AddRange(rog);

            // 4) 标准 HID 电池用法（与品牌无关）
            var seenNames = new HashSet<string>();
            foreach (var d in result)
                seenNames.Add(d.Name);

            var seenDevices = new HashSet<string>();
            foreach (var i in interfaces)
            {
                if (!i.Opened || !i.BatteryReadOk) continue;
                if (i.VendorId == 0x1532) continue; // 雷蛇已由专用 HID 协议读取，避免重复
                if (logitechFound && i.VendorId == LogitechHidppService.LogitechVid) continue; // 罗技已由 HID++ 读出
                if (rogFound && i.VendorId == 0x0B05) continue; // ROG 已由专用 HID 协议读取
                if (!seenDevices.Add(i.Identity)) continue; // 同一物理设备只取一个顶层集合

                string name = BuildName(i);
                if (!seenNames.Add(name)) continue;

                string brand = VendorNames.TryGetValue(i.VendorId, out var v) ? v : "USB";
                string model = string.IsNullOrWhiteSpace(i.Product) ? "HID 设备" : i.Product.Trim();
                result.Add(new DeviceBattery
                {
                    Name = name,
                    BatteryLevel = i.BatteryPercent,
                    IsCharging = null,
                    Category = DeviceBattery.InferCategory(name),
                    Brand = brand,
                    Model = model,
                    ConnectionType = "USB HID",
                    Address = "—",
                });
            }
        }
        catch
        {
            // 忽略异常，保证其它设备来源正常工作
        }
        return result;
    }

    private static string BuildName(HidInterfaceInfo i)
    {
        string product = i.Product.Trim();
        if (!string.IsNullOrWhiteSpace(product)) return product;
        string brand = VendorNames.TryGetValue(i.VendorId, out var v) ? v + " " : "";
        return $"{brand}USB 设备 ({i.VendorId:X4}:{i.ProductId:X4})";
    }
}
