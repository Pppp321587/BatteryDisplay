using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace BatteryDisplay.Controls;

/// <summary>
/// 进度条：Value 变化时从旧值平滑过渡到新值（而不是一下子跳变）。
/// </summary>
public class AnimatedProgressBar : System.Windows.Controls.ProgressBar
{
    private bool _animating;

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);

        if (_animating || oldValue == newValue) return;

        _animating = true;
        var anim = new DoubleAnimation(oldValue, newValue, new Duration(TimeSpan.FromMilliseconds(400)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) => _animating = false;
        BeginAnimation(ValueProperty, anim);
    }
}
