using Media = System.Windows.Media;

namespace BatteryDisplay.Services;

/// <summary>电量分色配色方案：苹果系统色 / 现有 Material 色。</summary>
public enum PaletteMode { Apple, Material }

/// <summary>
/// 电量分色与强调色管理（可在设置里切换 Apple / Material）。
/// </summary>
public static class PaletteService
{
    public static PaletteMode Mode { get; private set; } = PaletteMode.Apple;

    public static Media.Color HighColor { get; private set; }
    public static Media.Color MidColor { get; private set; }
    public static Media.Color LowColor { get; private set; }
    public static Media.Color UnknownColor { get; private set; }
    public static Media.Color AccentColor { get; private set; }

    public static Media.Brush HighBrush { get; private set; } = Media.Brushes.Gray;
    public static Media.Brush MidBrush { get; private set; } = Media.Brushes.Gray;
    public static Media.Brush LowBrush { get; private set; } = Media.Brushes.Gray;
    public static Media.Brush UnknownBrush { get; private set; } = Media.Brushes.Gray;

    static PaletteService()
    {
        SetMode(PaletteMode.Apple);
    }

    public static void SetMode(PaletteMode mode, bool dark = false)
    {
        Mode = mode;
        if (mode == PaletteMode.Apple)
        {
            // 苹果系统色
            HighColor = Media.Color.FromRgb(0x34, 0xC7, 0x59); // systemGreen
            MidColor = Media.Color.FromRgb(0xFF, 0x95, 0x00);  // systemOrange
            LowColor = Media.Color.FromRgb(0xFF, 0x3B, 0x30);  // systemRed
            UnknownColor = Media.Color.FromRgb(0x8E, 0x8E, 0x93); // systemGray
            AccentColor = dark
                ? Media.Color.FromRgb(0x0A, 0x84, 0xFF)  // 深色模式 systemBlue
                : Media.Color.FromRgb(0x00, 0x7A, 0xFF); // 浅色模式 systemBlue
        }
        else
        {
            // 现有 Material 色
            HighColor = Media.Color.FromRgb(0x4C, 0xAF, 0x50);
            MidColor = Media.Color.FromRgb(0xFF, 0x98, 0x00);
            LowColor = Media.Color.FromRgb(0xF4, 0x43, 0x36);
            UnknownColor = Media.Color.FromRgb(0x9E, 0x9E, 0x9E);
            AccentColor = Media.Color.FromRgb(0x21, 0x96, 0xF3);
        }

        HighBrush = Freeze(HighColor);
        MidBrush = Freeze(MidColor);
        LowBrush = Freeze(LowColor);
        UnknownBrush = Freeze(UnknownColor);
    }

    private static Media.Brush Freeze(Media.Color color)
    {
        var brush = new Media.SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
