using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BatteryDisplay.Models;
using BatteryDisplay.Services;

namespace BatteryDisplay;

public partial class MainWindow : Window
{
    private readonly BluetoothBatteryService _bluetooth = new();
    private readonly DispatcherTimer _timer;
    private readonly HashSet<string> _lowNotified = new();
    private bool _startupLowCheckPending = true;
    private ICollectionView? _view;
    private DeviceCategory? _filterCategory; // null = 全部
    private bool _isRefreshing;
    private bool _enterFromRight;
    private bool _syncingSettings;
    private bool _darkBgRowShown;
    private bool _lowThresholdRowShown;
    private readonly Dictionary<DeviceBattery, FrameworkElement> _cardElements = new();

    public ObservableCollection<DeviceBattery> Devices { get; } = new();

    /// <summary>true 时关闭窗口才真正退出（由托盘「退出」设置）。</summary>
    public bool ForceClose { get; set; }

    public MainWindow()
    {
        InitializeComponent();

        // 状态栏左侧：第一行「上次更新」，第二行当前版本号（左对齐，便于反馈问题时报版本）
        StatusBar.Text = "上次更新：--";
        VersionText.Text = "v" + UpdateService.GetCurrentVersionText();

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

    private async Task<bool> RefreshDevicesAsync()
    {
        if (_isRefreshing) return false;
        _isRefreshing = true;
        RefreshButton.IsEnabled = false;

        if (Devices.Count == 0)
        {
            EmptyHint.Text = "正在读取设备电量…";
            EmptyHint.Visibility = Visibility.Visible;
        }

        try
        {
            // USB HID 设备（标准 HID 电池 + 罗技 HID++）在后台并行读取，避免拖慢刷新
            var hidTask = Task.Run(() => HidDeviceBatteryService.ReadAll());

            // 构建新的完整设备列表（BLE + 雷蛇 + USB HID）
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

            // 等待 USB HID 读取结果（最多等 8 秒，超时则本次跳过）
            if (await Task.WhenAny(hidTask, Task.Delay(TimeSpan.FromSeconds(8))) == hidTask)
            {
                try
                {
                    foreach (var d in hidTask.Result)
                    {
                        string key = DeviceKey(d);
                        var existing = newList.FirstOrDefault(x => DeviceKey(x) == key);
                        if (existing == null)
                        {
                            newList.Add(d);
                        }
                        else if (d.BatteryLevel.HasValue)
                        {
                            // 同一设备有更实时的读数（如雷蛇 HID 直读）时覆盖日志/旧值，保留原分类/品牌信息
                            existing.BatteryLevel = d.BatteryLevel;
                            existing.IsStale = d.IsStale;
                            if (d.IsCharging.HasValue) existing.IsCharging = d.IsCharging;
                        }
                    }
                }
                catch { }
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

        return true;
    }

    /// <summary>合并/去重键：Identity 非空时用 Identity（MAC / HID 标识），否则退回 Name。</summary>
    private static string DeviceKey(DeviceBattery d) =>
        string.IsNullOrEmpty(d.Identity) ? d.Name : d.Identity;

    private void ReconcileDevices(List<DeviceBattery> newList)
    {
        var newKeys = new HashSet<string>(newList.Select(DeviceKey));

        // 移除已断开的设备
        for (int i = Devices.Count - 1; i >= 0; i--)
            if (!newKeys.Contains(DeviceKey(Devices[i])))
                Devices.RemoveAt(i);

        // 已存在→原地更新；新增→加入
        foreach (var nd in newList)
        {
            string key = DeviceKey(nd);
            var existing = Devices.FirstOrDefault(d => DeviceKey(d) == key);
            if (existing != null)
            {
                existing.BatteryLevel = nd.BatteryLevel;
                existing.IsCharging = nd.IsCharging;
                existing.IsStale = nd.IsStale;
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
        VersionText.Text = "v" + UpdateService.GetCurrentVersionText();
    }

    private void UpdateTrayTooltip()
    {
        var app = (App)System.Windows.Application.Current;

        if (Devices.Count == 0)
        {
            // 无设备：灰色描边「0」
            app.UpdateTrayTooltip("设备电量");
            app.UpdateTrayIcon(0, ToArgb(PaletteService.UnknownColor), TrayIconKind.NoDevice);
        }
        else if (Devices.Count == 1)
        {
            // 单设备：实心胶囊，显示电量百分比，颜色随电量绿/橙/红/灰
            int? battery = Devices[0].BatteryLevel;
            int argb = battery.HasValue
                ? ToArgb(battery.Value > 60 ? PaletteService.HighColor
                    : battery.Value >= 20 ? PaletteService.MidColor
                    : PaletteService.LowColor)
                : ToArgb(PaletteService.UnknownColor);
            app.UpdateTrayTooltip(string.Join("\n", Devices.Select(d => d.Name + " " + d.DisplayText)));
            app.UpdateTrayIcon(battery ?? 0, argb, TrayIconKind.Battery);
        }
        else
        {
            // 多设备：白底蓝框，显示设备数量
            app.UpdateTrayTooltip(string.Join("\n", Devices.Select(d => d.Name + " " + d.DisplayText)));
            app.UpdateTrayIcon(Devices.Count, ToArgb(PaletteService.AccentColor), TrayIconKind.DeviceCount);
        }
    }

    private static int ToArgb(System.Windows.Media.Color c) =>
        (c.A << 24) | (c.R << 16) | (c.G << 8) | c.B;

    private void CheckLowBattery()
    {
        if (!ThemeService.LowBatteryNotifyEnabled)
        {
            _lowNotified.Clear();
            return;
        }
        int threshold = ThemeService.LowBatteryThreshold;
        var app = (App)System.Windows.Application.Current;

        // 每次启动后的首次刷新：清空运行期记忆，低于阈值的设备全部提醒一次
        bool isStartupCheck = _startupLowCheckPending;
        if (isStartupCheck)
        {
            _startupLowCheckPending = false;
            _lowNotified.Clear();
        }

        var lowDevices = new List<DeviceBattery>();
        foreach (var d in Devices)
        {
            string key = DeviceKey(d);
            if (d.BatteryLevel.HasValue && d.BatteryLevel.Value < threshold)
            {
                // 同一轮运行中只在首次低于阈值时提醒一次，避免每 60 秒重复弹
                if (_lowNotified.Add(key))
                    lowDevices.Add(d);
            }
            else
            {
                _lowNotified.Remove(key);
            }
        }

        if (lowDevices.Count == 0) return;

        if (isStartupCheck)
        {
            // 启动时有几台低电量设备就合并成一条提示，避免后一条盖掉前一条
            string message = string.Join("\n", lowDevices.Select(d => $"{d.Name} 电量 {d.BatteryLevel!.Value}%"));
            app.ShowNotification("电量偏低提醒", message);
        }
        else
        {
            foreach (var d in lowDevices)
                app.ShowNotification("电量偏低", $"{d.Name} 电量 {d.BatteryLevel!.Value}%");
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        SpinRefreshIcon();
        if (await RefreshDevicesAsync())
            FlashStatusBar();
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButtonText.Text = "检查中…";
        try
        {
            if (System.Windows.Application.Current is App app)
                await app.CheckUpdatesManuallyAsync();
        }
        finally
        {
            CheckUpdateButtonText.Text = "检查更新";
            CheckUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>点击刷新时「↻」图标转一圈。</summary>
    private void SpinRefreshIcon()
    {
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(550))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        RefreshRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    /// <summary>刷新完成后「上次更新」短暂变成强调色再渐变回原色，提示已更新。</summary>
    private void FlashStatusBar()
    {
        if (TryFindResource("TabSelectedBrush") is not SolidColorBrush accent) return;
        if (TryFindResource("TextMutedBrush") is not SolidColorBrush muted) return;

        var brush = new SolidColorBrush(muted.Color);
        StatusBar.Foreground = brush;

        var flash = new ColorAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(1200),
            FillBehavior = FillBehavior.Stop
        };
        flash.KeyFrames.Add(new LinearColorKeyFrame(accent.Color, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        flash.KeyFrames.Add(new LinearColorKeyFrame(accent.Color, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(350))));
        flash.KeyFrames.Add(new LinearColorKeyFrame(muted.Color, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100))));
        brush.BeginAnimation(SolidColorBrush.ColorProperty, flash);
    }

    private void SettingsDone_Click(object sender, RoutedEventArgs e)
    {
        HideSettings();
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

        // 先把基础值设为起始状态（透明 + 偏移），再延迟播放；
        // 否则 BeginTime 延迟期间属性会先按基础值（不透明、原位）显示，第二张及之后的卡片会“闪一下”
        transform.X = fromX;
        element.Opacity = 0;

        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, dur) { BeginTime = delay, EasingFunction = ease });
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(1, dur) { BeginTime = delay });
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

            // 清除旧动画并把基础值固定为“当前可见状态”，延迟期间保持原位，避免先跳变
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            transform.X = 0;
            element.Opacity = 1;

            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(exitX, dur) { BeginTime = delay, EasingFunction = ease });
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, dur) { BeginTime = delay });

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

            // 清除旧动画并把基础值设为起始状态，延迟期间保持透明 + 偏移，避免第二张起“闪一下”
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            transform.X = -40;
            element.Opacity = 0;

            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, dur) { BeginTime = delay, EasingFunction = ease });
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(1, dur) { BeginTime = delay });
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
        // 打开面板前同步设置状态
        _syncingSettings = true;
        AutoStartToggle.IsChecked = AutoStartService.IsEnabled();
        ThemeCombo.SelectedIndex = (int)ThemeService.Mode;
        DarkBgCombo.SelectedIndex = (int)ThemeService.DarkBackground;
        FrostToggle.IsChecked = ThemeService.FrostedGlass;
        PaletteCombo.SelectedIndex = (int)ThemeService.Palette;
        LowBatteryToggle.IsChecked = ThemeService.LowBatteryNotifyEnabled;
        LowBatteryThresholdCombo.SelectedIndex = ThresholdIndex(ThemeService.LowBatteryThreshold);
        AutoCheckToggle.IsChecked = UpdateSettings.AutoCheckUpdates;
        UpdateDarkBgRowVisibility(false);
        UpdateLowThresholdRowVisibility(false);
        _syncingSettings = false;

        SettingsOverlay.Visibility = Visibility.Visible;
        UpdateFrostedBlur();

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
            MainContent.Effect = null;
            SettingsOverlay.BeginAnimation(OpacityProperty, null);
            SettingsScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        };
        SettingsOverlay.BeginAnimation(OpacityProperty, fade);

        var scale = new DoubleAnimation(1, 0, hideDur) { EasingFunction = ease };
        SettingsScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        SettingsScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    /// <summary>毛玻璃开启且设置面板打开时，模糊主内容形成毛玻璃观感。</summary>
    private void UpdateFrostedBlur()
    {
        if (SettingsOverlay.Visibility == Visibility.Visible && ThemeService.FrostedGlass)
            MainContent.Effect = new BlurEffect { Radius = 10, KernelType = KernelType.Gaussian };
        else
            MainContent.Effect = null;
    }

    private void AutoStartToggle_Click(object sender, RoutedEventArgs e)
    {
        if (AutoStartToggle.IsChecked == true)
            AutoStartService.Enable();
        else
            AutoStartService.Disable();
    }

    private static int ThresholdIndex(int threshold)
    {
        int idx = Array.IndexOf(ThemeService.LowBatteryThresholdOptions, threshold);
        return idx >= 0 ? idx : ThemeService.LowBatteryThresholdOptions.Length - 1;
    }

    private void LowBatteryToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        ThemeService.LowBatteryNotifyEnabled = LowBatteryToggle.IsChecked == true;
        ThemeService.Save();
        UpdateLowThresholdRowVisibility(true);
        if (ThemeService.LowBatteryNotifyEnabled)
            CheckLowBattery();
        else
            _lowNotified.Clear();
    }

    private void AutoCheckToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        UpdateSettings.AutoCheckUpdates = AutoCheckToggle.IsChecked == true;
        UpdateSettings.Save();
        UpdateService.Log("[设置] 自动检查更新已" + (UpdateSettings.AutoCheckUpdates ? "开启" : "关闭"));
    }

    private void LowBatteryThresholdCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingSettings || LowBatteryThresholdCombo.SelectedIndex < 0) return;
        int idx = LowBatteryThresholdCombo.SelectedIndex;
        if (idx >= ThemeService.LowBatteryThresholdOptions.Length) return;
        ThemeService.LowBatteryThreshold = ThemeService.LowBatteryThresholdOptions[idx];
        ThemeService.Save();
        // 阈值变化后重新评估：清空记忆，按新阈值立即检查一次
        _lowNotified.Clear();
        CheckLowBattery();
    }

    /// <summary>「提醒阈值」行只在低电量通知开启时显示；切换开关时带展开/收起动画。</summary>
    private void UpdateLowThresholdRowVisibility(bool animate)
    {
        bool show = LowBatteryToggle.IsChecked == true;
        if (show == _lowThresholdRowShown) return;
        _lowThresholdRowShown = show;

        if (show)
        {
            LowThresholdRow.Visibility = Visibility.Visible;
            LowThresholdSeparator.Visibility = Visibility.Visible;
            if (animate)
            {
                AnimateHeight(LowThresholdRow, 0, 44);
                AnimateHeight(LowThresholdSeparator, 0, 1);
            }
        }
        else if (animate)
        {
            AnimateHeight(LowThresholdRow, 44, 0, () =>
            {
                if (!_lowThresholdRowShown) { LowThresholdRow.Visibility = Visibility.Collapsed; LowThresholdRow.Height = 44; }
            });
            AnimateHeight(LowThresholdSeparator, 1, 0, () =>
            {
                if (!_lowThresholdRowShown) { LowThresholdSeparator.Visibility = Visibility.Collapsed; LowThresholdSeparator.Height = 1; }
            });
        }
        else
        {
            LowThresholdRow.Visibility = Visibility.Collapsed;
            LowThresholdSeparator.Visibility = Visibility.Collapsed;
        }
    }

    private void ThemeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingSettings || ThemeCombo.SelectedIndex < 0) return;
        ThemeService.Mode = (ThemeMode)ThemeCombo.SelectedIndex;
        ApplyThemeAndSave();
        UpdateDarkBgRowVisibility(true);
    }

    /// <summary>「深色背景」只在主题选为「深色」时显示；切换主题时带展开/收起动画。</summary>
    private void UpdateDarkBgRowVisibility(bool animate)
    {
        bool show = ThemeCombo.SelectedIndex == (int)ThemeMode.Dark;
        if (show == _darkBgRowShown) return;
        _darkBgRowShown = show;

        if (show)
        {
            DarkBgRow.Visibility = Visibility.Visible;
            DarkBgSeparator.Visibility = Visibility.Visible;
            if (animate)
            {
                AnimateHeight(DarkBgRow, 0, 44);
                AnimateHeight(DarkBgSeparator, 0, 1);
            }
        }
        else if (animate)
        {
            AnimateHeight(DarkBgRow, 44, 0, () =>
            {
                if (!_darkBgRowShown) { DarkBgRow.Visibility = Visibility.Collapsed; DarkBgRow.Height = 44; }
            });
            AnimateHeight(DarkBgSeparator, 1, 0, () =>
            {
                if (!_darkBgRowShown) { DarkBgSeparator.Visibility = Visibility.Collapsed; DarkBgSeparator.Height = 1; }
            });
        }
        else
        {
            DarkBgRow.Visibility = Visibility.Collapsed;
            DarkBgSeparator.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>高度渐变动画（结束后回落到基础值，由调用方保证基础值=终值）。</summary>
    private static void AnimateHeight(FrameworkElement element, double from, double to, Action? completed = null)
    {
        element.BeginAnimation(FrameworkElement.HeightProperty, null);
        element.Height = to;
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        if (completed != null) anim.Completed += (_, _) => completed();
        element.BeginAnimation(FrameworkElement.HeightProperty, anim);
    }

    private void DarkBgCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingSettings || DarkBgCombo.SelectedIndex < 0) return;
        ThemeService.DarkBackground = (DarkBackgroundMode)DarkBgCombo.SelectedIndex;
        ApplyThemeAndSave();
    }

    private void FrostToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        ThemeService.FrostedGlass = FrostToggle.IsChecked == true;
        ApplyThemeAndSave();
        UpdateFrostedBlur();
    }

    private void PaletteCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingSettings || PaletteCombo.SelectedIndex < 0) return;
        ThemeService.Palette = (PaletteMode)PaletteCombo.SelectedIndex;
        ApplyThemeAndSave();
    }

    private void ApplyThemeAndSave()
    {
        // 先给旧界面拍一张快照，主题切换后让快照淡出，形成平滑的颜色过渡
        var snapshot = CaptureRootSnapshot();

        ThemeService.Save();
        ThemeService.Apply();

        // 配色变化后刷新设备电量颜色与托盘图标颜色
        foreach (var d in Devices)
            d.RefreshLevelBrush();
        UpdateTrayTooltip();

        if (snapshot != null) PlayThemeFade(snapshot);
    }

    private RenderTargetBitmap? CaptureRootSnapshot()
    {
        if (RootBorder.ActualWidth <= 0 || RootBorder.ActualHeight <= 0) return null;
        var dpi = VisualTreeHelper.GetDpi(this);
        int width = (int)Math.Ceiling(RootBorder.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Ceiling(RootBorder.ActualHeight * dpi.DpiScaleY);
        var rtb = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rtb.Render(RootBorder);
        rtb.Freeze();
        return rtb;
    }

    private void PlayThemeFade(RenderTargetBitmap snapshot)
    {
        ThemeFadeImage.Source = snapshot;
        ThemeFadeImage.Opacity = 1;
        ThemeFadeImage.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            ThemeFadeImage.Visibility = Visibility.Collapsed;
            ThemeFadeImage.Source = null;
            ThemeFadeImage.BeginAnimation(OpacityProperty, null);
        };
        ThemeFadeImage.BeginAnimation(OpacityProperty, fade);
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
