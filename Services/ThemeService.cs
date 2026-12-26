using System;
using System.Windows;
using Microsoft.Win32;

namespace BatteryDisplay.Services;

/// <summary>主题模式：浅色 / 深色 / 跟随系统。</summary>
public enum ThemeMode { Light, Dark, System }

/// <summary>主题切换：通过替换 Application 合并字典实现；模式持久化到注册表。</summary>
public static class ThemeService
{
    private const string RegPath = @"Software\BatteryDisplay";
    private const string RegValue = "ThemeMode";

    public static ThemeMode Mode { get; set; } = ThemeMode.Light;

    public static void Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath);
            Mode = (key?.GetValue(RegValue) as string) switch
            {
                "Dark" => ThemeMode.Dark,
                "System" => ThemeMode.System,
                _ => ThemeMode.Light,
            };
        }
        catch
        {
            Mode = ThemeMode.Light;
        }
    }

    public static void Save()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
            key.SetValue(RegValue, Mode.ToString());
        }
        catch { }
    }

    /// <summary>按当前模式应用主题（浅色/深色字典二选一）。</summary>
    public static void Apply()
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;

        bool dark = Mode == ThemeMode.Dark || (Mode == ThemeMode.System && IsSystemDark());

        var dict = new ResourceDictionary
        {
            Source = new Uri(dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative)
        };
        app.Resources.MergedDictionaries.Clear();
        app.Resources.MergedDictionaries.Add(dict);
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
