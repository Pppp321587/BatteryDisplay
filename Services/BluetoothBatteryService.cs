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
/// 枚举已连接的蓝牙 LE 设备，读取其标准「电池服务」电量与「外观(Appearance)」类型。
/// </summary>
public class BluetoothBatteryService
{
    // 标准蓝牙 UUID
    private static readonly Guid BatteryServiceUuid = new("0000180f-0000-1000-8000-00805f9b34fb");
    private static readonly Guid BatteryLevelUuid = new("00002a19-0000-1000-8000-00805f9b34fb");
    private static readonly Guid GapServiceUuid = new("00001800-0000-1000-8000-00805f9b34fb");
    private static readonly Guid AppearanceUuid = new("00002a01-0000-1000-8000-00805f9b34fb");

    private static readonly TimeSpan DeviceTimeout = TimeSpan.FromSeconds(10);

    /// <summary>返回所有已连接的蓝牙 LE 设备及其电量、类型；读不到的设备电量为 null。</summary>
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
            var (battery, category) = await ReadDeviceInfoAsync(info.Id, ct);

            result.Add(new DeviceBattery
            {
                Name = name,
                BatteryLevel = battery,
                Category = category ?? DeviceBattery.InferCategory(name)
            });
        }

        return result;
    }

    /// <summary>带超时地读取单台设备的电量与外观类型。</summary>
    private async Task<(int? Battery, DeviceCategory? Category)> ReadDeviceInfoAsync(string deviceId, CancellationToken ct)
    {
        var task = ReadDeviceInfoCoreAsync(deviceId, ct);
        var completed = await Task.WhenAny(task, Task.Delay(DeviceTimeout));

        if (completed != task)
            return (null, null); // 超时

        return await task;
    }

    private async Task<(int? Battery, DeviceCategory? Category)> ReadDeviceInfoCoreAsync(string deviceId, CancellationToken ct)
    {
        BluetoothLEDevice? device = null;
        try
        {
            device = await BluetoothLEDevice.FromIdAsync(deviceId);
            if (device == null) return (null, null);
            ct.ThrowIfCancellationRequested();

            int? battery = await ReadBatteryAsync(device);
            DeviceCategory? category = await ReadAppearanceCategoryAsync(device);

            return (battery, category);
        }
        catch
        {
            return (null, null);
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
}
