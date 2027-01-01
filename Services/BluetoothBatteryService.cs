using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BatteryDisplay.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BatteryDisplay.Services;

/// <summary>
/// 枚举已连接的蓝牙设备：
/// - 蓝牙 LE：通过 GATT Battery Service 读取电量、外观类型、制造商/型号与蓝牙地址；
/// - 经典蓝牙：WinRT BluetoothDevice 枚举名称/连接状态/类型，PnP 属性 DEVPKEY_Bluetooth_Battery 读取电量
///   （与 Windows 设置页显示的值一致，取不到时显示「—」）。
/// </summary>
public class BluetoothBatteryService
{
    private static readonly Guid BatteryServiceUuid = new("0000180f-0000-1000-8000-00805f9b34fb");
    private static readonly Guid BatteryLevelUuid = new("00002a19-0000-1000-8000-00805f9b34fb");
    private static readonly Guid GapServiceUuid = new("00001800-0000-1000-8000-00805f9b34fb");
    private static readonly Guid AppearanceUuid = new("00002a01-0000-1000-8000-00805f9b34fb");
    private static readonly Guid DeviceInfoServiceUuid = new("0000180a-0000-1000-8000-00805f9b34fb");
    private static readonly Guid ManufacturerNameUuid = new("00002a29-0000-1000-8000-00805f9b34fb");
    private static readonly Guid ModelNumberUuid = new("00002a24-0000-1000-8000-00805f9b34fb");

    private static readonly TimeSpan DeviceTimeout = TimeSpan.FromSeconds(10);

    // PnP 实例 ID 中的 MAC：BTHENUM\DEV_<MAC> 或 ...&0&<MAC>[_C00000000]
    private static readonly Regex MacInInstanceIdRegex = new(@"(?:DEV_|&0&)([0-9A-Fa-f]{12})", RegexOptions.Compiled);

    // 经典蓝牙空窗期缓存：MAC → (上次读到的电量, 时间)
    private static readonly Dictionary<string, (int Level, DateTime Time)> ClassicBatteryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ClassicCacheLock = new();

    /// <summary>返回所有已连接的蓝牙设备（BLE + 经典蓝牙）及其电量、类型、品牌型号、地址。</summary>
    public async Task<List<DeviceBattery>> GetDevicesAsync(CancellationToken ct = default)
    {
        var result = new List<DeviceBattery>();
        var bleByMac = new Dictionary<string, DeviceBattery>(StringComparer.OrdinalIgnoreCase);

        // 1) 蓝牙 LE：只枚举「已连接」设备，未连接的设备不显示
        var selector = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
        var devices = await DeviceInformation.FindAllAsync(selector);

        foreach (var info in devices)
        {
            ct.ThrowIfCancellationRequested();

            var name = string.IsNullOrWhiteSpace(info.Name) ? "(未命名设备)" : info.Name;
            var read = await ReadDeviceInfoAsync(info.Id, ct);
            if (read == null) continue; // 未连接或超时，跳过

            var (battery, category, manufacturer, model, address) = read.Value;
            var (parsedBrand, parsedModel) = DeviceBattery.ParseBrandModel(name);

            var item = new DeviceBattery
            {
                Name = name,
                BatteryLevel = battery,
                Category = category ?? DeviceBattery.InferCategory(name),
                Brand = string.IsNullOrWhiteSpace(manufacturer) ? parsedBrand : manufacturer,
                Model = string.IsNullOrWhiteSpace(model) ? parsedModel : model,
                ConnectionType = "蓝牙 BLE",
                Address = address,
                Identity = address
            };
            result.Add(item);
            if (!string.IsNullOrEmpty(address)) bleByMac[address] = item;
        }

        // 2) 经典蓝牙：WinRT 列表 + PnP 电量属性；即使读不到电量也列出（显示 —）
        List<DeviceBattery> classicList;
        try
        {
            classicList = await ReadClassicDevicesAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            classicList = new List<DeviceBattery>();
        }

        foreach (var c in classicList)
        {
            var mac = c.Identity;
            if (!string.IsNullOrEmpty(mac) && bleByMac.TryGetValue(mac, out var ble))
            {
                // 双模设备同时出现在 BLE 与经典蓝牙：保留 BLE 条目与 GATT 实时值；
                // BLE 没读到电量时，用经典蓝牙(PnP)的值补上
                if (!ble.BatteryLevel.HasValue && c.BatteryLevel.HasValue)
                {
                    ble.BatteryLevel = c.BatteryLevel;
                    ble.IsStale = c.IsStale;
                }
                continue;
            }
            result.Add(c);
        }

        return result;
    }

    // ==================== 经典蓝牙（WinRT + PnP 混合） ====================

    private async Task<List<DeviceBattery>> ReadClassicDevicesAsync(CancellationToken ct)
    {
        var list = new List<DeviceBattery>();

        // PnP 枚举/属性读取是同步 P/Invoke，放到后台线程，避免阻塞 UI
        var pnpBatteryByMac = await Task.Run(ReadClassicPnpBattery, ct);

        var selector = BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
        var infos = await DeviceInformation.FindAllAsync(selector);

        foreach (var info in infos)
        {
            ct.ThrowIfCancellationRequested();

            BluetoothDevice? device = null;
            try
            {
                device = await BluetoothDevice.FromIdAsync(info.Id);
                if (device == null) continue;

                // 连接状态以 WinRT 为准（HFP 节点 IsConnected 在 A2DP 播放音频时可能为 false，不能用它判断在线）
                if (device.ConnectionStatus != BluetoothConnectionStatus.Connected) continue;

                string address = FormatMac(device.BluetoothAddress);
                string name = !string.IsNullOrWhiteSpace(device.Name)
                    ? device.Name
                    : (!string.IsNullOrWhiteSpace(info.Name) ? info.Name : "(未命名设备)");
                var category = CategoryFromClassOfDevice(device.ClassOfDevice);
                var (brand, model) = DeviceBattery.ParseBrandModel(name);

                int? battery = null;
                bool stale = false;
                if (pnpBatteryByMac.TryGetValue(address, out var pnp) && pnp.HasValue && pnp.Value >= 0 && pnp.Value <= 100)
                {
                    battery = pnp.Value;
                    lock (ClassicCacheLock)
                        ClassicBatteryCache[address] = (battery.Value, DateTime.Now);
                }
                else
                {
                    // 空窗期：Windows 刚连接耳机需要几秒才采样，本次读不到但设备在线时用缓存值
                    lock (ClassicCacheLock)
                    {
                        if (ClassicBatteryCache.TryGetValue(address, out var cached))
                        {
                            battery = cached.Level;
                            stale = true;
                        }
                    }
                }

                list.Add(new DeviceBattery
                {
                    Name = name,
                    BatteryLevel = battery,
                    Category = category ?? DeviceBattery.InferCategory(name),
                    Brand = brand,
                    Model = model,
                    ConnectionType = "经典蓝牙",
                    Address = address,
                    Identity = address,
                    IsStale = stale
                });
            }
            catch
            {
                // 单台设备失败不影响其它设备
            }
            finally
            {
                device?.Dispose();
            }
        }

        // 仅对仍在线设备保留缓存；已断开的设备不显示缓存值
        var online = new HashSet<string>(list.Select(d => d.Identity), StringComparer.OrdinalIgnoreCase);
        lock (ClassicCacheLock)
        {
            foreach (var key in ClassicBatteryCache.Keys.Where(k => !online.Contains(k)).ToList())
                ClassicBatteryCache.Remove(key);
        }

        return list;
    }

    /// <summary>扫描 BTHENUM / BTHHFENUM 下所有节点，按 MAC 聚合 DEVPKEY_Bluetooth_Battery，读不到时查注册表兜底。</summary>
    private static Dictionary<string, int?> ReadClassicPnpBattery()
    {
        var map = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var enumerator in new[] { "BTHENUM", "BTHHFENUM" })
        {
            List<HidNative.PnpDeviceNode> nodes;
            try
            {
                nodes = HidNative.EnumeratePnpBluetoothNodes(enumerator);
            }
            catch
            {
                continue;
            }

            foreach (var node in nodes)
            {
                string? mac = ExtractMac(node.InstanceId);
                if (mac == null) continue;

                int? level = node.BatteryLevel;
                if (level == null) level = ReadBatteryFromRegistry(node.InstanceId);
                if (level == null || level.Value < 0 || level.Value > 100) continue;

                if (!map.TryGetValue(mac, out var existing) || !existing.HasValue)
                    map[mac] = level;
            }
        }
        return map;
    }

    private static string? ExtractMac(string instanceId)
    {
        var m = MacInInstanceIdRegex.Match(instanceId);
        if (!m.Success) return null;
        return FormatMacFromHex(m.Groups[1].Value);
    }

    private static string FormatMacFromHex(string hex)
    {
        hex = hex.ToUpperInvariant();
        if (hex.Length != 12) return hex;
        var parts = new string[6];
        for (int i = 0; i < 6; i++)
            parts[i] = hex.Substring(i * 2, 2);
        return string.Join(":", parts);
    }

    /// <summary>注册表兜底：HKLM\SYSTEM\CurrentControlSet\Enum\&lt;实例ID&gt;\Device Parameters 下的 BatteryLevel / BatteryPercent。</summary>
    private static int? ReadBatteryFromRegistry(string instanceId)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters");
            if (key == null) return null;

            foreach (var valueName in new[] { "BatteryLevel", "BatteryPercent" })
            {
                object? v = key.GetValue(valueName);
                if (v == null) continue;
                switch (v)
                {
                    case int i: return i;
                    case byte b: return b;
                    case long l when l >= 0 && l <= 100: return (int)l;
                    case string s when int.TryParse(s, out int parsed): return parsed;
                }
            }
        }
        catch
        {
            // 属性不存在或无权限时静默跳过
        }
        return null;
    }

    /// <summary>按蓝牙 Class of Device 推断类型：AudioVideo→耳机，Peripheral 按 Minor 区分键盘/鼠标/手柄。</summary>
    private static DeviceCategory? CategoryFromClassOfDevice(BluetoothClassOfDevice? cod)
    {
        if (cod == null) return null;
        uint raw = cod.RawValue;
        uint major = (raw >> 8) & 0x1F;
        uint minor = (raw >> 2) & 0x3F;

        switch (major)
        {
            case 0x04: // Audio/Video（耳机、音箱等）
                return DeviceCategory.Headset;
            case 0x05: // Peripheral
                uint top = minor & 0x30;
                if (top == 0x10 || top == 0x30) return DeviceCategory.Keyboard;
                if (top == 0x20) return DeviceCategory.Mouse;
                if (minor == 0x01 || minor == 0x02) return DeviceCategory.Gamepad; // joystick / gamepad
                return null;
            default:
                return null;
        }
    }

    // ==================== 蓝牙 LE（GATT） ====================

    /// <summary>带超时地读取单台设备的电量、外观类型、制造商、型号、地址。</summary>
    private async Task<(int? Battery, DeviceCategory? Category, string? Manufacturer, string? Model, string Address)?> ReadDeviceInfoAsync(string deviceId, CancellationToken ct)
    {
        var task = ReadDeviceInfoCoreAsync(deviceId, ct);
        var completed = await Task.WhenAny(task, Task.Delay(DeviceTimeout));

        if (completed != task)
            return null; // 超时

        return await task;
    }

    private async Task<(int? Battery, DeviceCategory? Category, string? Manufacturer, string? Model, string Address)?> ReadDeviceInfoCoreAsync(string deviceId, CancellationToken ct)
    {
        BluetoothLEDevice? device = null;
        try
        {
            device = await BluetoothLEDevice.FromIdAsync(deviceId);
            if (device == null) return null;
            ct.ThrowIfCancellationRequested();

            // 在做任何 GATT 读取之前检测连接状态（GATT 读取会主动触发连接）
            if (device.ConnectionStatus != BluetoothConnectionStatus.Connected)
                return null;

            int? battery = await ReadBatteryAsync(device);
            DeviceCategory? category = await ReadAppearanceCategoryAsync(device);
            var (manufacturer, model) = await ReadManufacturerModelAsync(device);
            string address = FormatMac(device.BluetoothAddress);

            return (battery, category, manufacturer, model, address);
        }
        catch
        {
            return null;
        }
        finally
        {
            device?.Dispose();
        }
    }

    private static async Task<int?> ReadBatteryAsync(BluetoothLEDevice device)
    {
        var serviceResult = await device.GetGattServicesForUuidAsync(
            BatteryServiceUuid, BluetoothCacheMode.Uncached);
        if (serviceResult.Status != GattCommunicationStatus.Success) return null;
        var service = serviceResult.Services.FirstOrDefault();
        if (service == null) return null;

        var charResult = await service.GetCharacteristicsForUuidAsync(
            BatteryLevelUuid, BluetoothCacheMode.Uncached);
        if (charResult.Status != GattCommunicationStatus.Success) return null;
        var characteristic = charResult.Characteristics.FirstOrDefault();
        if (characteristic == null) return null;

        var readResult = await characteristic.ReadValueAsync();
        if (readResult.Status != GattCommunicationStatus.Success) return null;
        if (readResult.Value == null || readResult.Value.Length < 1) return null;

        var reader = DataReader.FromBuffer(readResult.Value);
        int level = reader.ReadByte();
        return Math.Clamp(level, 0, 100);
    }

    private static async Task<DeviceCategory?> ReadAppearanceCategoryAsync(BluetoothLEDevice device)
    {
        var serviceResult = await device.GetGattServicesForUuidAsync(
            GapServiceUuid, BluetoothCacheMode.Uncached);
        if (serviceResult.Status != GattCommunicationStatus.Success) return null;
        var service = serviceResult.Services.FirstOrDefault();
        if (service == null) return null;

        var charResult = await service.GetCharacteristicsForUuidAsync(
            AppearanceUuid, BluetoothCacheMode.Uncached);
        if (charResult.Status != GattCommunicationStatus.Success) return null;
        var characteristic = charResult.Characteristics.FirstOrDefault();
        if (characteristic == null) return null;

        var readResult = await characteristic.ReadValueAsync();
        if (readResult.Status != GattCommunicationStatus.Success) return null;
        if (readResult.Value == null || readResult.Value.Length < 2) return null;

        var reader = DataReader.FromBuffer(readResult.Value);
        reader.ByteOrder = ByteOrder.LittleEndian;
        ushort appearance = reader.ReadUInt16();
        return DeviceBattery.AppearanceCategory(appearance);
    }

    private static async Task<(string? Manufacturer, string? Model)> ReadManufacturerModelAsync(BluetoothLEDevice device)
    {
        try
        {
            var serviceResult = await device.GetGattServicesForUuidAsync(
                DeviceInfoServiceUuid, BluetoothCacheMode.Uncached);
            if (serviceResult.Status != GattCommunicationStatus.Success) return (null, null);
            var service = serviceResult.Services.FirstOrDefault();
            if (service == null) return (null, null);

            string? manufacturer = await ReadStringCharacteristicAsync(service, ManufacturerNameUuid);
            string? model = await ReadStringCharacteristicAsync(service, ModelNumberUuid);
            return (manufacturer, model);
        }
        catch
        {
            return (null, null);
        }
    }

    private static async Task<string?> ReadStringCharacteristicAsync(GattDeviceService service, Guid characteristicUuid)
    {
        try
        {
            var charResult = await service.GetCharacteristicsForUuidAsync(
                characteristicUuid, BluetoothCacheMode.Uncached);
            if (charResult.Status != GattCommunicationStatus.Success) return null;
            var characteristic = charResult.Characteristics.FirstOrDefault();
            if (characteristic == null) return null;

            var readResult = await characteristic.ReadValueAsync();
            if (readResult.Status != GattCommunicationStatus.Success) return null;
            if (readResult.Value == null || readResult.Value.Length < 1) return null;

            var reader = DataReader.FromBuffer(readResult.Value);
            var bytes = new byte[readResult.Value.Length];
            reader.ReadBytes(bytes);
            return System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string FormatMac(ulong address)
    {
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
            bytes[i] = (byte)((address >> (8 * (5 - i))) & 0xFF);
        return string.Join(":", bytes.Select(b => b.ToString("X2")));
    }
}
