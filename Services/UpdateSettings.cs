using System;
using Microsoft.Win32;

namespace BatteryDisplay.Services;

/// <summary>
/// 自动更新相关设置（与 ThemeService 共用 HKCU\Software\BatteryDisplay，值均为字符串，风格一致）：
/// - AutoCheckUpdates："True"/"False"，默认 true
/// - IgnoredUpdateVersion：被忽略的版本号（如 "1.0.1"），默认空
/// - DismissedVersion / DismissedAtUtc：「以后再说」的版本与时间（同版本 24 小时内自动检查不提示）
/// - LastAutoCheckUtc：上次自动检查发起时间（跨重启保证自动检查间隔 ≥ 4 小时，遵守 GitHub 匿名 API 限额）
/// </summary>
public static class UpdateSettings
{
    private const string RegPath = @"Software\BatteryDisplay";
    private const string RegAutoCheck = "AutoCheckUpdates";
    private const string RegIgnored = "IgnoredUpdateVersion";
    private const string RegDismissedVersion = "DismissedVersion";
    private const string RegDismissedAt = "DismissedAtUtc";
    private const string RegLastAutoCheck = "LastAutoCheckUtc";

    public static bool AutoCheckUpdates { get; set; } = true;
    public static string IgnoredUpdateVersion { get; set; } = "";
    public static string DismissedVersion { get; set; } = "";
    public static string DismissedAtUtc { get; set; } = "";
    public static string LastAutoCheckUtc { get; set; } = "";

    public static void Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath);
            AutoCheckUpdates = (key?.GetValue(RegAutoCheck) as string) switch
            {
                "False" => false,
                _ => true,
            };
            IgnoredUpdateVersion = key?.GetValue(RegIgnored) as string ?? "";
            DismissedVersion = key?.GetValue(RegDismissedVersion) as string ?? "";
            DismissedAtUtc = key?.GetValue(RegDismissedAt) as string ?? "";
            LastAutoCheckUtc = key?.GetValue(RegLastAutoCheck) as string ?? "";
        }
        catch
        {
            AutoCheckUpdates = true;
            IgnoredUpdateVersion = "";
            DismissedVersion = "";
            DismissedAtUtc = "";
            LastAutoCheckUtc = "";
        }
    }

    public static void Save()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
            key.SetValue(RegAutoCheck, AutoCheckUpdates ? "True" : "False");
            key.SetValue(RegIgnored, IgnoredUpdateVersion);
            key.SetValue(RegDismissedVersion, DismissedVersion);
            key.SetValue(RegDismissedAt, DismissedAtUtc);
            key.SetValue(RegLastAutoCheck, LastAutoCheckUtc);
        }
        catch { }
    }

    /// <summary>忽略指定版本（只影响该版本号；更新版本发布后自动恢复提示）。</summary>
    public static void IgnoreVersion(string version)
    {
        IgnoredUpdateVersion = NormalizeVersion(version);
        Save();
    }

    /// <summary>「以后再说」：同版本 24 小时内自动检查不再提示（手动检查不受影响）。</summary>
    public static void DismissVersion(string version, DateTime utcNow)
    {
        DismissedVersion = NormalizeVersion(version);
        DismissedAtUtc = utcNow.ToString("o");
        Save();
    }

    private static string NormalizeVersion(string version)
    {
        var s = (version ?? "").Trim();
        if (UpdateService.TryParseVersion(s, out var parsed))
            return UpdateService.FormatVersion(parsed);
        return s.TrimStart('v', 'V');
    }
}
