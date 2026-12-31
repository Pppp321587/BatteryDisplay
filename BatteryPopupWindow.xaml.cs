using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media.Animation;
using BatteryDisplay.Models;

namespace BatteryDisplay;

/// <summary>
/// 单击托盘图标时弹出的小窗：显示已连接设备的电量。
/// 打开动效：从托盘方向向上滑入 + 淡入 + 轻微放大；关闭：快速淡出并缩小。
/// </summary>
public partial class BatteryPopupWindow : Window
{
    /// <summary>上滑位移（需与 XAML 根 Grid 底部留白一致）。</summary>
    public const double RiseOffset = 12.0;

    public BatteryPopupWindow(IEnumerable<DeviceBattery> devices)
    {
        InitializeComponent();
        DeviceItems.ItemsSource = devices;
        // 初始为起始状态，等待 PlayShowAnimation 播放
        Opacity = 0;
        PopupTranslate.Y = RiseOffset;
        PopupScale.ScaleX = PopupScale.ScaleY = 0.96;
    }

    /// <summary>打开动效：从下方 12px 处上滑到位，同时淡入并从 0.96 放大到 1。</summary>
    public void PlayShowAnimation()
    {
        var dur = TimeSpan.FromMilliseconds(180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        PopupTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(RiseOffset, 0, dur) { EasingFunction = ease });
        var scale = new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease };
        PopupScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scale);
        PopupScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scale);
    }

    /// <summary>关闭动效：快速淡出 + 轻微缩小（向下回落一点），结束后回调。</summary>
    public void PlayHideAnimation(Action onCompleted)
    {
        var dur = TimeSpan.FromMilliseconds(120);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

        double curOpacity = Opacity;
        double curY = PopupTranslate.Y;
        double curScale = PopupScale.ScaleX;

        var fade = new DoubleAnimation(curOpacity, 0, dur) { EasingFunction = ease };
        fade.Completed += (_, _) => onCompleted();
        BeginAnimation(OpacityProperty, fade);

        PopupTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(curY, 6, dur) { EasingFunction = ease });
        var scale = new DoubleAnimation(curScale, curScale * 0.97, dur) { EasingFunction = ease };
        PopupScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scale);
        PopupScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scale);
    }
}
