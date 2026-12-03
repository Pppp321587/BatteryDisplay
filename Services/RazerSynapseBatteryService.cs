using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BatteryDisplay.Services;

/// <summary>
/// 从雷蛇 Synapse 4 的日志文件中读取设备电量、充电状态与连接状态。
/// 需要 Synapse 在运行。
/// </summary>
public static class RazerSynapseBatteryService
{
    // 电量字段有两种写法：旧 "batteryLevel":N，新 "level":N / level: N
    private static readonly Regex BatteryRegex = new("\"?(?:batteryLevel|level)\"?\\s*:\\s*(\\d+)", RegexOptions.Compiled);
    private static readonly Regex ChargingRegex = new("\"chargingStatus\":\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex CategoryRegex = new("\"category\":\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex NameRegex = new("\"name\":\\{\"en\":\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex DisconnectRegex = new("device disconnected", RegexOptions.Compiled);
    private static readonly Regex TimestampRegex = new("\\[(\\d{4}/\\d{2}/\\d{2} \\d{2}:\\d{2}:\\d{2}(?:\\.\\d{3})?)\\]", RegexOptions.Compiled);

    /// <summary>读取最新的雷蛇设备名称、电量、充电状态、是否仍连接与设备类型。</summary>
    public static (string? Name, int? Battery, bool? IsCharging, bool IsConnected, string? Category)? ReadLatest()
    {
        string? dir = GetLogDir();
        if (dir == null) return null;

        var files = Directory.GetFiles(dir, "*.log")
                             .OrderByDescending(f => new FileInfo(f).LastWriteTime)
                             .ToList();

        foreach (var file in files)
        {
            string? tail = ReadTail(file, 256 * 1024);
            if (tail == null) continue;

            var parsed = ParseTail(tail);
            if (parsed != null) return parsed;
        }

        return null;
    }

    private static (string? Name, int? Battery, bool? IsCharging, bool IsConnected, string? Category)? ParseTail(string tail)
    {
        int? battery = null;
        DateTime? lastBatteryTime = null;
        DateTime? lastDisconnectTime = null;

        foreach (var line in tail.Split('\n'))
        {
            DateTime? ts = ParseTimestamp(line);

            var bm = BatteryRegex.Match(line);
            if (bm.Success && int.TryParse(bm.Groups[1].Value, out int v))
            {
                battery = v;
                if (ts.HasValue) lastBatteryTime = ts;
            }

            if (DisconnectRegex.IsMatch(line) && ts.HasValue)
                lastDisconnectTime = ts;
        }

        if (!battery.HasValue) return null;

        bool? charging = null;
        var cm = ChargingRegex.Matches(tail);
        if (cm.Count > 0)
            charging = cm[cm.Count - 1].Groups[1].Value == "Charging";

        string? name = null;
        var nm = NameRegex.Match(tail);
        if (nm.Success) name = nm.Groups[1].Value;

        // 连接判定：有电池上报，且断开事件不在其后，且电池上报不超过 5 分钟（Synapse 约每 2.5 分钟上报一次）
        bool connected = lastBatteryTime.HasValue
                         && (!lastDisconnectTime.HasValue || lastBatteryTime > lastDisconnectTime)
                         && (DateTime.Now - lastBatteryTime.Value) < TimeSpan.FromMinutes(5);

        string? category = null;
        var catm = CategoryRegex.Match(tail);
        if (catm.Success) category = catm.Groups[1].Value;

        return (name, battery, charging, connected, category);
    }

    private static DateTime? ParseTimestamp(string line)
    {
        var m = TimestampRegex.Match(line);
        if (!m.Success) return null;
        return DateTime.TryParseExact(m.Groups[1].Value, "yyyy/MM/dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t : null;
    }

    private static string? GetLogDir()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(baseDir, "Razer", "RazerAppEngine", "User Data", "Logs");
        return Directory.Exists(dir) ? dir : null;
    }

    private static string? ReadTail(string path, int maxBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int tailSize = (int)Math.Min(fs.Length, maxBytes);
            if (tailSize <= 0) return null;
            fs.Seek(fs.Length - tailSize, SeekOrigin.Begin);
            var buf = new byte[tailSize];
            int read = fs.Read(buf, 0, tailSize);
            return Encoding.UTF8.GetString(buf, 0, read);
        }
        catch
        {
            return null;
        }
    }
}
