using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private bool _enterFromRight;
    private readonly Dictionary<DeviceBattery, FrameworkElement> _cardElements = new();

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

        // 窗口从隐藏变为显示时，重新从左边滑入
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                _enterFromRight = false;
                AnimateAllIn();
            }
        };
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
            // 构建新的完整设备列表（BLE + 雷蛇）
            var newList = new List<DeviceBattery>(await _bluetooth.GetDevicesAsync());

            var razer = RazerSynapseBatteryService.ReadLatest();
            if (razer?.IsConnected == true && razer.Value.Battery != null)
            {
                var razerName = razer.Value.Name ?? "雷蛇设备";
                var (rBrand, rModel) = DeviceBattery.ParseBrandModel(razerName);
                newList.Add(new DeviceBattery
                {
                    Name = razerName,
                    BatteryLevel = razer.Value.Battery,
                    IsCharging = razer.Value.IsCharging,
                    Category = DeviceBattery.RazerCategory(razer.Value.Category),
                    Brand = rBrand,
                    Model = rModel,
                    ConnectionType = "USB 接收器",
                    Address = "—"
                });
            }

            // 已存在→原地更新（不动画）；新增→加入（滑入）；消失→移除
            _enterFromRight = false;
            ReconcileDevices(newList);
        }
        catch
        {
            Devices.Clear();
            _cardElements.Clear();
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

    private void ReconcileDevices(List<DeviceBattery> newList)
    {
        var newNames = new HashSet<string>(newList.Select(d => d.Name));

        // 移除已断开的设备
        for (int i = Devices.Count - 1; i >= 0; i--)
            if (!newNames.Contains(Devices[i].Name))
                Devices.RemoveAt(i);

        // 已存在→原地更新；新增→加入
        foreach (var nd in newList)
        {
            var existing = Devices.FirstOrDefault(d => d.Name == nd.Name);
            if (existing != null)
            {
                existing.BatteryLevel = nd.BatteryLevel;
                existing.IsCharging = nd.IsCharging;
            }
            else
            {
                Devices.Add(nd);
            }
        }
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.RadioButton rb) return;
        var newCategory = rb.Tag as DeviceCategory?;
        if (newCategory == _filterCategory) return;

        // 根据点击的类别在左还是右，决定动画方向
        bool moveRight = CategoryOrder(newCategory) > CategoryOrder(_filterCategory);
        _enterFromRight = moveRight;

        AnimateOut(moveRight, () =>
        {
            _filterCategory = newCategory;
            _view?.Refresh();
            UpdateEmptyHint();
        });
    }

    private static int CategoryOrder(DeviceCategory? category)
    {
        return category switch
        {
            null => 0,
            DeviceCategory.Mouse => 1,
            DeviceCategory.Keyboard => 2,
            DeviceCategory.Headset => 3,
            DeviceCategory.Gamepad => 4,
            _ => 5, // Other
        };
    }

    private void UpdateStatusBar()
    {
        StatusBar.Text = "上次更新：" + DateTime.Now.ToString("HH:mm:ss");
    }

    private void UpdateTrayTooltip()
    {
        var app = (App)System.Windows.Application.Current;

        int number;
        int argb;
        if (Devices.Count == 0)
        {
            number = 0;
            argb = unchecked((int)0xFF9E9E9E); // 灰
            app.UpdateTrayTooltip("设备电量");
        }
        else if (Devices.Count == 1)
        {
            int level = Devices[0].BatteryLevel ?? 0;
            number = level;
            argb = unchecked((int)(level > 60 ? 0xFF4CAF50 : (level >= 20 ? 0xFFFF9800 : 0xFFF44336))); // 绿/橙/红
            app.UpdateTrayTooltip(string.Join("\n", Devices.Select(d => d.Name + " " + d.DisplayText)));
        }
        else
        {
            number = Devices.Count;
            argb = unchecked((int)0xFF42A5F5); // 蓝（设备数量）
            app.UpdateTrayTooltip(string.Join("\n", Devices.Select(d => d.Name + " " + d.DisplayText)));
        }

        app.UpdateTrayIcon(number, argb);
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

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close(); // 触发 OnClosing → 隐藏到托盘
    }

    private void DeviceCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DeviceBattery device)
            device.IsExpanded = !device.IsExpanded;
    }

    private void DeviceCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (element.DataContext is not DeviceBattery device) return;

        // 用新的、可动画的 TranslateTransform（模板里的 Freezable 会被冻结，无法动画）
        var transform = new TranslateTransform();
        element.RenderTransform = transform;
        _cardElements[device] = element;

        // 计算展示索引（错峰用）
        int index = 0;
        if (_view != null)
        {
            var list = _view.Cast<DeviceBattery>().ToList();
            index = list.IndexOf(device);
        }
        if (index < 0) index = 0;

        double fromX = _enterFromRight ? 40 : -40;
        var delay = TimeSpan.FromMilliseconds(index * 40);
        var dur = TimeSpan.FromMilliseconds(250);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, dur) { BeginTime = delay, EasingFunction = ease });
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { BeginTime = delay });
    }

    private async void AnimateOut(bool moveRight, Action onCompleted)
    {
        if (_view == null || _view.IsEmpty)
        {
            onCompleted();
            return;
        }

        var visible = _view.Cast<DeviceBattery>().ToList();
        double exitX = moveRight ? -40 : 40;
        double stagger = 30;
        double duration = 180;
        int count = 0;

        foreach (var device in visible)
        {
            if (!_cardElements.TryGetValue(device, out var element)) continue;
            if (element.RenderTransform is not TranslateTransform transform) continue;

            var delay = TimeSpan.FromMilliseconds(count * stagger);
            var dur = TimeSpan.FromMilliseconds(duration);
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, exitX, dur) { BeginTime = delay, EasingFunction = ease });
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, dur) { BeginTime = delay });

            count++;
        }

        var totalMs = count > 0 ? (count - 1) * stagger + duration + 40 : 0;
        await Task.Delay(TimeSpan.FromMilliseconds(totalMs));

        onCompleted();
    }

    private void AnimateAllIn()
    {
        if (_view == null) return;

        var visible = _view.Cast<DeviceBattery>().ToList();
        int index = 0;
        var dur = TimeSpan.FromMilliseconds(250);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        foreach (var device in visible)
        {
            if (!_cardElements.TryGetValue(device, out var element)) continue;
            if (element.RenderTransform is not TranslateTransform transform) continue;

            var delay = TimeSpan.FromMilliseconds(index * 40);
            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-40, 0, dur) { BeginTime = delay, EasingFunction = ease });
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { BeginTime = delay });
            index++;
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsOverlay.Visibility == Visibility.Visible)
            HideSettings();
        else
            ShowSettings();
    }

    private void SettingsOverlay_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        HideSettings();
    }

    private void ShowSettings()
    {
        // 打开面板前同步开关状态
        AutoStartToggle.IsChecked = AutoStartService.IsEnabled();
        ThemeCombo.SelectedIndex = (int)ThemeService.Mode;
        SettingsOverlay.Visibility = Visibility.Visible;

        var showDur = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        SettingsOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, showDur));

        var scale = new DoubleAnimation(0, 1, showDur) { EasingFunction = ease };
        SettingsScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        SettingsScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void HideSettings()
    {
        var hideDur = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

        var fade = new DoubleAnimation(1, 0, hideDur);
        fade.Completed += (_, _) =>
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            SettingsOverlay.BeginAnimation(OpacityProperty, null);
            SettingsScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        };
        SettingsOverlay.BeginAnimation(OpacityProperty, fade);

        var scale = new DoubleAnimation(1, 0, hideDur) { EasingFunction = ease };
        SettingsScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        SettingsScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void AutoStartToggle_Click(object sender, RoutedEventArgs e)
    {
        if (AutoStartToggle.IsChecked == true)
            AutoStartService.Enable();
        else
            AutoStartService.Disable();
    }

    private void ThemeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ThemeCombo.SelectedIndex < 0) return;
        ThemeService.Mode = (ThemeMode)ThemeCombo.SelectedIndex;
        ThemeService.Save();
        ThemeService.Apply();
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
