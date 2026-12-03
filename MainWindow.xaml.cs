using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using BatteryDisplay.Models;
using BatteryDisplay.Services;

namespace BatteryDisplay;

public partial class MainWindow : Window
{
    private readonly BluetoothBatteryService _bluetooth = new();
    private readonly DispatcherTimer _timer;
    private readonly HashSet<string> _lowNotified = new();
    private ICollectionView? _view;
    private DeviceCategory? _filterCategory; // null = 全部
    private bool _isRefreshing;

    public ObservableCollection<DeviceBattery> Devices { get; } = new();

    /// <summary>true 时关闭窗口才真正退出（由托盘「退出」设置）。</summary>
    public bool ForceClose { get; set; }

    public MainWindow()
    {
        InitializeComponent();

        // 分类标签对应的筛选值
        TabAll.Tag = null;
        TabMouse.Tag = DeviceCategory.Mouse;
        TabKeyboard.Tag = DeviceCategory.Keyboard;
        TabHeadset.Tag = DeviceCategory.Headset;
        TabGamepad.Tag = DeviceCategory.Gamepad;
        TabOther.Tag = DeviceCategory.Other;

        // 用集合视图做分类筛选
        _view = CollectionViewSource.GetDefaultView(Devices);
        _view.Filter = d => _filterCategory == null || ((DeviceBattery)d).Category == _filterCategory.Value;
        DeviceList.ItemsSource = _view;

        UpdateEmptyHint();

        // 每 60 秒自动刷新一次
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _timer.Tick += (_, _) => _ = RefreshDevicesAsync();
        _timer.Start();

        // 启动时先读取一次
        _ = RefreshDevicesAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 默认点关闭 = 隐藏到托盘，不退出。
        if (!ForceClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    /// <summary>刷新设备电量（供托盘菜单调用）。</summary>
    public async void RefreshDevices()
    {
        await RefreshDevicesAsync();
    }

    private async Task RefreshDevicesAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        RefreshButton.IsEnabled = false;

        if (Devices.Count == 0)
        {
            EmptyHint.Text = "正在读取设备电量…";
            EmptyHint.Visibility = Visibility.Visible;
        }

        try
        {
            var devices = await _bluetooth.GetDevicesAsync();

            Devices.Clear();
            foreach (var d in devices)
                Devices.Add(d);

            // 雷蛇设备：仅在其仍连接时显示（从 Synapse 日志读取电量与连接状态）
            var razer = RazerSynapseBatteryService.ReadLatest();
            if (razer?.IsConnected == true && razer.Value.Battery != null)
                Devices.Add(new DeviceBattery
                {
                    Name = razer.Value.Name ?? "雷蛇设备",
                    BatteryLevel = razer.Value.Battery,
                    IsCharging = razer.Value.IsCharging,
                    Category = DeviceBattery.RazerCategory(razer.Value.Category)
                });
        }
        catch
        {
            Devices.Clear();
        }
        finally
        {
            _isRefreshing = false;
            RefreshButton.IsEnabled = true;
            UpdateEmptyHint();
            UpdateStatusBar();
            UpdateTrayTooltip();
            CheckLowBattery();
        }
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb)
            _filterCategory = rb.Tag as DeviceCategory?;
        _view?.Refresh();
        UpdateEmptyHint();
    }

    private void UpdateStatusBar()
    {
        StatusBar.Text = "上次更新：" + DateTime.Now.ToString("HH:mm:ss");
    }

    private void UpdateTrayTooltip()
    {
        var app = (App)System.Windows.Application.Current;
        if (Devices.Count == 0)
        {
            app.UpdateTrayTooltip("设备电量");
            return;
        }
        app.UpdateTrayTooltip(string.Join("\n", Devices.Select(d => d.Name + " " + d.DisplayText)));
    }

    private void CheckLowBattery()
    {
        const int threshold = 20;
        var app = (App)System.Windows.Application.Current;
        foreach (var d in Devices)
        {
            if (d.BatteryLevel.HasValue && d.BatteryLevel.Value < threshold)
            {
                // 只在首次低于阈值时提醒一次，避免每 60 秒重复弹
                if (_lowNotified.Add(d.Name))
                    app.ShowNotification("电量偏低", $"{d.Name} 电量 {d.BatteryLevel.Value}%");
            }
            else
            {
                _lowNotified.Remove(d.Name);
            }
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RefreshDevicesAsync();
    }

    private void UpdateEmptyHint()
    {
        // 界面初始化阶段（Tab_Checked 触发时）部分元素可能还没创建
        if (EmptyHint == null) return;

        if (Devices.Count == 0)
        {
            EmptyHint.Text = "暂无已连接的设备";
            EmptyHint.Visibility = Visibility.Visible;
        }
        else if (_view != null && _view.IsEmpty)
        {
            EmptyHint.Text = "该分类暂无设备";
            EmptyHint.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyHint.Visibility = Visibility.Collapsed;
        }
    }
}
