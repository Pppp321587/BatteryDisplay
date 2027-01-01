using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace BatteryDisplay;

/// <summary>
/// 托盘图标右键菜单（参照 Telegram 托盘的紧凑圆角菜单）：
/// 图标 + 文字、32px 行高、整行浅灰悬停高亮；打开淡入、关闭淡出（不做展开/缩放动效）。
/// </summary>
public partial class TrayMenuWindow : Window
{
    // 阴影外边距，需与 XAML 中根 Grid 的 Margin 保持一致
    public const double ShadowMarginLeft = 12;
    public const double ShadowMarginTop = 10;
    public const double ShadowMarginRight = 12;
    public const double ShadowMarginBottom = 14;

    // 可见菜单框尺寸（与 XAML 的 Border 宽 160、高 8+4×32+8=144 一致），用于显示前就计算好窗口位置
    public const double BoxWidth = 160;
    public const double BoxHeight = 144;

    public event Action? ShowMainRequested;
    public event Action? RefreshRequested;
    public event Action? CheckUpdateRequested;
    public event Action? ExitRequested;

    public TrayMenuWindow(bool hasUpdate = false)
    {
        InitializeComponent();
        if (hasUpdate) CheckUpdateText.Text = "发现新版本";
        // 显示并定位完成前保持透明，由 PlayShowAnimation 淡入，避免先闪一帧
        Opacity = 0;
    }

    /// <summary>打开动效：约 120ms 淡入（不做展开/缩放动效）。</summary>
    public void PlayShowAnimation()
    {
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>关闭动效：约 100ms 淡出，结束后回调（用于 Close 窗口）。</summary>
    public void PlayHideAnimation(Action onCompleted)
    {
        double cur = Opacity;
        var fade = new DoubleAnimation(cur, 0, TimeSpan.FromMilliseconds(100))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) => onCompleted();
        BeginAnimation(OpacityProperty, fade);
    }

    private void ShowMain_Click(object sender, RoutedEventArgs e) => ShowMainRequested?.Invoke();

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();

    private void CheckUpdate_Click(object sender, RoutedEventArgs e) => CheckUpdateRequested?.Invoke();

    private void Exit_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();
}
