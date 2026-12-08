using System;
using Microsoft.Win32;

namespace BatteryDisplay.Services;

/// <summary>
/// 开机自启动：通过注册表 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 实现（当前用户，无需管理员）。
/// </summary>
public static class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "BatteryDisplay";

    /// <summary>是否已开启开机自启动。</summary>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(ValueName) != null;
    }

    /// <summary>开启开机自启动（指向当前运行中的 exe，并带 --autostart 参数静默进托盘）。</summary>
    public static void Enable()
    {
        var exePath = Environment.ProcessPath ?? "";
        if (string.IsNullOrEmpty(exePath)) return;

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        key.SetValue(ValueName, $"\"{exePath}\" --autostart");
    }

    /// <summary>关闭开机自启动。</summary>
    public static void Disable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
