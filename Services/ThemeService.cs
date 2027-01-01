using System;
using System.Windows;
using Microsoft.Win32;
using Media = System.Windows.Media;

namespace BatteryDisplay.Services;

/// <summary>主题模式：浅色 / 深色 / 跟随系统。</summary>
public enum ThemeMode { Light, Dark, System }

/// <summary>深色模式背景：苹果纯黑 / 当前深灰。</summary>
public enum DarkBackgroundMode { AppleBlack, Gray }

/// <summary>
/// 主题切换与外观/提醒设置：
/// - 主题：浅色 / 深色 / 跟随系统
/// - 深色背景：苹果纯黑 / 当前深灰
/// - 毛玻璃：半透明近似毛玻璃 / 纯色
/// - 配色：苹果系统色 / 现有 Material 色
/// - 低电量通知开关与提醒阈值（5 / 10 / 15 / 20）
/// 全部持久化到注册表。
/// </summary>
public static class ThemeService
{
    private const string RegPath = @"Software\BatteryDisplay";
    private const string RegTheme = "ThemeMode";
    private const string RegDarkBg = "DarkBackground";
    private const string RegFrosted = "FrostedGlass";
    private const string RegPalette = "PaletteMode";
    private const string RegLowBatteryEnabled = "LowBatteryNotifyEnabled";
    private const string RegLowBatteryThreshold = "LowBatteryThreshold";

    /// <summary>低电量提醒阈值可选档位（%）。</summary>
    public static readonly int[] LowBatteryThresholdOptions = { 5, 10, 15, 20 };

    public static ThemeMode Mode { get; set; } = ThemeMode.Light;
    public static DarkBackgroundMode DarkBackground { get; set; } = DarkBackgroundMode.AppleBlack;
    public static bool FrostedGlass { get; set; } = true;
    public static PaletteMode Palette { get; set; } = PaletteMode.Apple;
    public static bool LowBatteryNotifyEnabled { get; set; } = true;
    public static int LowBatteryThreshold { get; set; } = 20;

    public static void Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath);

            Mode = (key?.GetValue(RegTheme) as string) switch
            {
                "Dark" => ThemeMode.Dark,
                "System" => ThemeMode.System,
                _ => ThemeMode.Light,
            };

            DarkBackground = (key?.GetValue(RegDarkBg) as string) switch
            {
                "Gray" => DarkBackgroundMode.Gray,
                _ => DarkBackgroundMode.AppleBlack,
            };

            FrostedGlass = (key?.GetValue(RegFrosted) as string) switch
            {
                "False" => false,
                _ => true,
            };

            Palette = (key?.GetValue(RegPalette) as string) switch
            {
                "Material" => PaletteMode.Material,
                _ => PaletteMode.Apple,
            };

            LowBatteryNotifyEnabled = (key?.GetValue(RegLowBatteryEnabled) as string) switch
            {
                "False" => false,
                _ => true,
            };

            LowBatteryThreshold = 20;
            if (int.TryParse(key?.GetValue(RegLowBatteryThreshold) as string, out int threshold)
                && Array.IndexOf(LowBatteryThresholdOptions, threshold) >= 0)
                LowBatteryThreshold = threshold;
        }
        catch
        {
            Mode = ThemeMode.Light;
            DarkBackground = DarkBackgroundMode.AppleBlack;
            FrostedGlass = true;
            Palette = PaletteMode.Apple;
            LowBatteryNotifyEnabled = true;
            LowBatteryThreshold = 20;
        }
    }

    public static void Save()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
            key.SetValue(RegTheme, Mode.ToString());
            key.SetValue(RegDarkBg, DarkBackground.ToString());
            key.SetValue(RegFrosted, FrostedGlass ? "True" : "False");
            key.SetValue(RegPalette, Palette.ToString());
            key.SetValue(RegLowBatteryEnabled, LowBatteryNotifyEnabled ? "True" : "False");
            key.SetValue(RegLowBatteryThreshold, LowBatteryThreshold.ToString());
        }
        catch { }
    }

    /// <summary>当前是否生效深色（跟随系统时看系统设置）。</summary>
    public static bool IsDarkNow =>
        Mode == ThemeMode.Dark || (Mode == ThemeMode.System && IsSystemDark());

    /// <summary>应用主题：加载对应字典 + 覆盖强调色与毛玻璃表面。</summary>
    public static void Apply()
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;

        bool dark = IsDarkNow;

        string themePath = !dark
            ? "Themes/LightTheme.xaml"
            : (DarkBackground == DarkBackgroundMode.AppleBlack ? "Themes/DarkThemeApple.xaml" : "Themes/DarkTheme.xaml");

        // 电量分色/强调色跟随配色方案
        PaletteService.SetMode(Palette, dark);

        var themeDict = new ResourceDictionary
        {
            Source = new Uri(themePath, UriKind.Relative)
        };

        // 覆盖字典：强调色（选中标签）+ 毛玻璃表面
        var overrides = new ResourceDictionary();

        var accent = new Media.SolidColorBrush(PaletteService.AccentColor);
        accent.Freeze();
        overrides["TabSelectedBrush"] = accent;

        Media.Color cardColor = dark
            ? (DarkBackground == DarkBackgroundMode.AppleBlack
                ? Media.Color.FromRgb(0x1C, 0x1C, 0x1E)
                : Media.Color.FromRgb(0x2A, 0x2A, 0x2A))
            : Media.Color.FromRgb(0xFF, 0xFF, 0xFF);

        // 毛玻璃开启：卡片表面半透明（近似毛玻璃）；关闭：纯色
        Media.Color surfaceColor = FrostedGlass
            ? Media.Color.FromArgb(0xCC, cardColor.R, cardColor.G, cardColor.B)
            : cardColor;
        var surface = new Media.SolidColorBrush(surfaceColor);
        surface.Freeze();
        overrides["FrostedSurfaceBrush"] = surface;

        // 设置面板底色（iOS 分组列表风格：页面底色 + 白色/深色分组卡片）
        Media.Color pageColor = dark
            ? (DarkBackground == DarkBackgroundMode.AppleBlack
                ? Media.Color.FromRgb(0x00, 0x00, 0x00)
                : Media.Color.FromRgb(0x1E, 0x1E, 0x1E))
            : Media.Color.FromRgb(0xF2, 0xF2, 0xF7);
        // 设置面板本身保持不透明（避免半透明底色透出后面的模糊内容，导致面板发灰/文字发虚）；
        // 「毛玻璃」只影响毛玻璃表面（托盘弹窗）与打开设置时对主内容的模糊。
        var panelBrush = new Media.SolidColorBrush(pageColor);
        panelBrush.Freeze();
        overrides["SettingsPanelBrush"] = panelBrush;

        // 托盘右键菜单整行悬停高亮（浅色 #F1F1F1 贴近 Telegram；深色用略亮于卡片的中性色）
        Media.Color menuHoverColor = dark
            ? (DarkBackground == DarkBackgroundMode.AppleBlack
                ? Media.Color.FromRgb(0x2C, 0x2C, 0x2E)
                : Media.Color.FromRgb(0x38, 0x38, 0x38))
            : Media.Color.FromRgb(0xF1, 0xF1, 0xF1);
        var menuHover = new Media.SolidColorBrush(menuHoverColor);
        menuHover.Freeze();
        overrides["MenuHoverBrush"] = menuHover;

        app.Resources.MergedDictionaries.Clear();
        app.Resources.MergedDictionaries.Add(themeDict);
        app.Resources.MergedDictionaries.Add(overrides);
    }

    /// <summary>Windows 当前是否为深色模式。</summary>
    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return (int?)key?.GetValue("AppsUseLightTheme") == 0;
        }
        catch
        {
            return false;
        }
    }
}
