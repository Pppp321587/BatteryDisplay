using System.Collections.Generic;
using System.Windows;
using BatteryDisplay.Models;

namespace BatteryDisplay;

/// <summary>
/// 单击托盘图标时弹出的小窗：显示已连接设备的电量。
/// </summary>
public partial class BatteryPopupWindow : Window
{
    public BatteryPopupWindow(IEnumerable<DeviceBattery> devices)
    {
        InitializeComponent();
        DeviceItems.ItemsSource = devices;
    }
}
