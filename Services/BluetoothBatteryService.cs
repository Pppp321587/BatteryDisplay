using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BatteryDisplay.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BatteryDisplay.Services;

/// <summary>
/// 枚举已连接的蓝牙 LE 设备，读取其电量、外观类型、制造商/型号与蓝牙地址。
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

    /// <summary>返回所有已连接的蓝牙 LE 设备及其电量、类型、品牌型号、地址。</summary>
    public async Task<List<DeviceBattery>> GetDevicesAsync(CancellationToken ct = default)
    {
        var result = new List<DeviceBattery>();

        // 只枚举「已连接」的 BLE 设备，未连接的设备不显示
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

            result.Add(new DeviceBattery
            {
                Name = name,
                BatteryLevel = battery,
                Category = category ?? DeviceBattery.InferCategory(name),
                Brand = string.IsNullOrWhiteSpace(manufacturer) ? parsedBrand : manufacturer,
                Model = string.IsNullOrWhiteSpace(model) ? parsedModel : model,
                ConnectionType = "蓝牙 BLE",
                Address = address
            });
        }

        return result;
    }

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
