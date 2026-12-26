using System;
using System.Windows;
using System.Windows.Media.Animation;
using Media = System.Windows.Media;

namespace BatteryDisplay.Controls;

/// <summary>
/// 电池图标：外框 + 正极凸起，内部填充按电量(Level 0~100)水平缩放，变化时平滑过渡。
/// </summary>
public partial class BatteryIcon : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.Register(nameof(Level), typeof(double), typeof(BatteryIcon),
            new PropertyMetadata(0.0, OnLevelChanged));

    public static readonly DependencyProperty FillProperty =
        DependencyProperty.Register(nameof(Fill), typeof(Media.Brush), typeof(BatteryIcon),
            new PropertyMetadata(Media.Brushes.Gray, OnFillChanged));

    private bool _animating;

    public BatteryIcon()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyLevel(Level, animate: false);
    }

    public double Level
    {
        get => (double)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    public Media.Brush Fill
    {
        get => (Media.Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    private static void OnLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((BatteryIcon)d).ApplyLevel((double)e.NewValue, animate: true);
    }

    private static void OnFillChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var icon = (BatteryIcon)d;
        if (icon.FillRect != null)
            icon.FillRect.Background = (Media.Brush)e.NewValue;
    }

    private void ApplyLevel(double level, bool animate)
    {
        if (FillScale == null) return;
        double target = Math.Clamp(level, 0, 100) / 100.0;

        if (!animate || !IsLoaded || _animating)
        {
            FillScale.BeginAnimation(Media.ScaleTransform.ScaleXProperty, null);
            FillScale.ScaleX = target;
            return;
        }

        _animating = true;
        double from = FillScale.ScaleX;
        var anim = new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(400))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) => _animating = false;
        FillScale.BeginAnimation(Media.ScaleTransform.ScaleXProperty, anim);
    }
}
