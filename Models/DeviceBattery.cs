using System.ComponentModel;
using Media = System.Windows.Media;

namespace BatteryDisplay.Models;

/// <summary>设备类型分类。</summary>
public enum DeviceCategory
{
    Mouse,
    Keyboard,
    Headset,
    Gamepad,
    Other
}

/// <summary>
/// 一台设备及其电量信息。
/// BatteryLevel 为 null 表示电量未知（未读到）。
/// </summary>
public class DeviceBattery : INotifyPropertyChanged
{
    private static readonly Media.Brush GreenBrush = CreateBrush(0x4C, 0xAF, 0x50);
    private static readonly Media.Brush OrangeBrush = CreateBrush(0xFF, 0x98, 0x00);
    private static readonly Media.Brush RedBrush = CreateBrush(0xF4, 0x43, 0x36);
    private static readonly Media.Brush UnknownBrush = CreateBrush(0x9E, 0x9E, 0x9E);

    private string _name = "";
    private int? _batteryLevel;
    private bool? _isCharging;

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                OnPropertyChanged(nameof(Name));
            }
        }
    }

    /// <summary>设备类型分类。</summary>
    public DeviceCategory Category { get; set; } = DeviceCategory.Other;

    /// <summary>设备类型图标（emoji，由 Category 计算）。</summary>
    public string Icon => Category switch
    {
        DeviceCategory.Mouse => "🖱",
        DeviceCategory.Keyboard => "⌨",
        DeviceCategory.Headset => "🎧",
        DeviceCategory.Gamepad => "🎮",
        _ => "🔌",
    };

    /// <summary>电量百分比 0~100，null 表示未知。</summary>
    public int? BatteryLevel
    {
        get => _batteryLevel;
        set
        {
            if (_batteryLevel != value)
            {
                _batteryLevel = value;
                OnPropertyChanged(nameof(BatteryLevel));
                OnPropertyChanged(nameof(DisplayText));
                OnPropertyChanged(nameof(BarValue));
                OnPropertyChanged(nameof(LevelBrush));
            }
        }
    }

    /// <summary>是否在充电；null 表示未知。</summary>
    public bool? IsCharging
    {
        get => _isCharging;
        set
        {
            if (_isCharging != value)
            {
                _isCharging = value;
                OnPropertyChanged(nameof(IsCharging));
                OnPropertyChanged(nameof(DisplayText));
            }
        }
    }

    /// <summary>用于界面显示的文字：⚡85% 或 85% 或 —。</summary>
    public string DisplayText
    {
        get
        {
            if (!BatteryLevel.HasValue) return "—";
            return (IsCharging == true ? "⚡ " : "") + $"{BatteryLevel.Value}%";
        }
    }

    /// <summary>用于电量条的数值，未知时显示 0。</summary>
    public double BarValue => BatteryLevel ?? 0;

    /// <summary>电量条颜色：>60 绿、20~60 橙、<20 红、未知灰。</summary>
    public Media.Brush LevelBrush
    {
        get
        {
            if (!BatteryLevel.HasValue) return UnknownBrush;
            if (BatteryLevel.Value > 60) return GreenBrush;
            if (BatteryLevel.Value >= 20) return OrangeBrush;
            return RedBrush;
        }
    }

    /// <summary>根据设备名称推断类型（近似，兜底用）。</summary>
    public static DeviceCategory InferCategory(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return DeviceCategory.Other;
        var n = name.ToLowerInvariant();
        if (n.Contains("mouse") || n.Contains("鼠标")) return DeviceCategory.Mouse;
        if (n.Contains("keyboard") || n.Contains("键盘") || n.Contains("keypad")) return DeviceCategory.Keyboard;
        if (n.Contains("headset") || n.Contains("headphone") || n.Contains("earbud") || n.Contains("buds")
            || n.Contains("audio") || n.Contains("耳机") || n.Contains("耳塞")) return DeviceCategory.Headset;
        if (n.Contains("controller") || n.Contains("gamepad") || n.Contains("xbox")
            || n.Contains("手柄") || n.Contains("playstation") || n.Contains("dual")) return DeviceCategory.Gamepad;
        return DeviceCategory.Other;
    }

    /// <summary>根据蓝牙 Appearance 值返回类型；无法识别返回 null。</summary>
    public static DeviceCategory? AppearanceCategory(ushort appearance)
    {
        switch (appearance)
        {
            case 0x03C1: return DeviceCategory.Keyboard;
            case 0x03C2: return DeviceCategory.Mouse;
            case 0x03C3: return DeviceCategory.Gamepad;
            case 0x03C4: return DeviceCategory.Gamepad;
        }
        if (appearance >= 0x0940 && appearance <= 0x0947)
            return DeviceCategory.Headset;
        return null;
    }

    /// <summary>根据雷蛇 Synapse 的 category 字段推断类型。</summary>
    public static DeviceCategory RazerCategory(string? category)
    {
        return (category ?? "").ToUpperInvariant() switch
        {
            "MOUSE" => DeviceCategory.Mouse,
            "KEYBOARD" => DeviceCategory.Keyboard,
            "HEADSET" or "HEADPHONE" or "HEADSET_STAND" or "AUDIO" => DeviceCategory.Headset,
            "CONTROLLER" or "GAMEPAD" => DeviceCategory.Gamepad,
            _ => DeviceCategory.Other,
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static Media.Brush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new Media.SolidColorBrush(Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
