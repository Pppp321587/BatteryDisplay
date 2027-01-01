using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Updater;

/// <summary>
/// 独立更新器：等待主程序退出 → 确认目标可写 → 备份 target.bak → 用新 exe 原地替换 target →
/// 校正完整性标签 → 按需重启主程序（原进程带 --autostart 时继续带 --autostart）→ 清理新 exe 临时文件。
/// 参数：Updater.exe --pid &lt;主程序PID&gt; --target "&lt;当前exe路径&gt;" --source "&lt;新exe&gt;" --restart [--autostart]
/// 全程写 %LOCALAPPDATA%\BatteryDisplay\update.log。
/// </summary>
internal static class Program
{
    private static readonly object LogLock = new();
    private static bool _noUi;

    private const uint MbOk = 0x00000000;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbIconError = 0x00000010;
    private const uint MbTopmost = 0x00040000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static string LogPath
    {
        get
        {
            try
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BatteryDisplay",
                    "update.log");
            }
            catch
            {
                return Path.Combine(AppContext.BaseDirectory, "update.log");
            }
        }
    }

    private static void Log(string message)
    {
        try
        {
            var path = LogPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            lock (LogLock)
            {
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [Updater] {message}{Environment.NewLine}");
            }
        }
        catch { }
        try { Console.WriteLine(message); } catch { }
    }

    private static void Notify(string text, uint icon)
    {
        // --no-ui 仅用于自动化测试失败路径，避免弹窗阻塞；主程序启动更新器时不传该参数
        if (_noUi) return;
        try
        {
            MessageBoxW(IntPtr.Zero, text, "设备电量 - 更新", MbOk | icon | MbTopmost);
        }
        catch { }
    }

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        _noUi = args.Any(a => a.Equals("--no-ui", StringComparison.OrdinalIgnoreCase));
        int pid = 0;
        string target = "";
        string source = "";
        bool restart = false;
        bool autostart = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--pid":
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) { pid = p; i++; }
                    break;
                case "--target":
                    if (i + 1 < args.Length) target = args[++i];
                    break;
                case "--source":
                    if (i + 1 < args.Length) source = args[++i];
                    break;
                case "--restart":
                    restart = true;
                    break;
                case "--autostart":
                    autostart = true;
                    break;
                case "--no-ui":
                    break;
            }
        }

        Log("========== 更新器启动 ==========");
        Log($"参数：pid={pid} target=\"{target}\" source=\"{source}\" restart={restart} autostart={autostart}");

        if (pid <= 0 || string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(source))
        {
            Log("参数不完整：需要 --pid <PID> --target <target> --source <source> [--restart] [--autostart]");
            Notify("更新参数错误，无法执行更新。", MbIconError);
            return 1;
        }

        try
        {
            target = Path.GetFullPath(target);
            source = Path.GetFullPath(source);
        }
        catch (Exception ex)
        {
            Log("路径无效：" + ex.Message);
            Notify("更新失败：路径无效。", MbIconError);
            return 1;
        }

        if (!File.Exists(target))
        {
            Log("目标文件不存在：" + target);
            Notify("更新失败：未找到当前程序文件。", MbIconError);
            return 1;
        }
        if (!File.Exists(source))
        {
            Log("新版本文件不存在：" + source);
            Notify("更新失败：未找到已下载的新版本文件。", MbIconError);
            return 1;
        }

        // a) 等待主程序退出（最长 30 秒；超时不强杀，提示用户手动退出后重试）
        Log($"等待主程序退出（PID {pid}，最长 30 秒）…");
        bool exited = true;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                exited = proc.WaitForExit(30000);
            if (exited) Log("主程序已退出");
        }
        catch (ArgumentException)
        {
            Log("主程序进程已不存在，继续");
            exited = true;
        }
        catch (Exception ex)
        {
            Log("等待主程序退出异常：" + ex.GetType().Name + ": " + ex.Message);
            exited = false;
        }
        if (!exited)
        {
            Log("等待主程序退出超时（30 秒），终止更新（不强制结束进程）");
            Notify("更新未完成：原程序仍在运行。\n\n请手动退出「设备电量」程序后重试更新。", MbIconWarning);
            return 2;
        }

        // b) 确认目标文件可独占打开（10 次 × 500ms）
        bool available = false;
        for (int attempt = 1; attempt <= 10; attempt++)
        {
            try
            {
                using var fs = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                available = true;
                Log($"目标文件可独占打开（第 {attempt} 次尝试）");
                break;
            }
            catch (Exception ex)
            {
                if (attempt == 1 || attempt == 10)
                    Log($"目标文件暂不可写（第 {attempt} 次）：{ex.GetType().Name}: {ex.Message}");
                if (attempt < 10) Thread.Sleep(500);
            }
        }
        if (!available)
        {
            Log("目标文件仍被占用或没有写入权限，终止更新");
            Notify("更新未完成：无法写入当前程序文件（文件被占用或没有权限）。\n\n请退出「设备电量」及占用该文件的程序后重试。", MbIconWarning);
            return 3;
        }

        // c) 备份 target -> target.bak（已存在则覆盖）
        var backup = target + ".bak";
        try
        {
            File.Copy(target, backup, overwrite: true);
            Log($"已备份：{target} -> {backup}");
        }
        catch (Exception ex)
        {
            Log("备份失败：" + ex.GetType().Name + ": " + ex.Message);
            Notify("更新失败：无法备份当前程序文件，已取消更新。", MbIconError);
            return 4;
        }

        // d) 替换；失败则用 .bak 还原
        try
        {
            File.Copy(source, target, overwrite: true);
            Log($"已替换：{source} -> {target}");
        }
        catch (Exception ex)
        {
            Log("替换失败：" + ex.GetType().Name + ": " + ex.Message);
            try
            {
                File.Copy(backup, target, overwrite: true);
                Log("已从备份还原：" + backup + " -> " + target);
            }
            catch (Exception rex)
            {
                Log("从备份还原失败：" + rex.GetType().Name + ": " + rex.Message);
            }
            Notify("更新失败：无法写入新版本程序文件。\n\n已尝试恢复原版本；如程序无法启动，请把程序目录下的 BatteryDisplay.exe.bak 改名为 BatteryDisplay.exe。\n详情见 update.log。", MbIconError);
            return 5;
        }

        // 完整性标签：防 Low Mandatory Level 导致托盘图标不显示（幂等设置 Medium，避免依赖本地化输出判断）
        EnsureIntegrityLabel(target);

        // e) 启动新版（原进程带 --autostart 则继续带）
        if (restart)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = target,
                    WorkingDirectory = Path.GetDirectoryName(target) ?? "",
                    UseShellExecute = false,
                    Arguments = autostart ? "--autostart" : "",
                };
                var p = Process.Start(psi);
                if (p == null)
                {
                    Log("启动新版程序失败：Process.Start 返回 null");
                    Notify("程序文件已更新，但启动新版程序失败，请手动运行 BatteryDisplay.exe。", MbIconWarning);
                    CleanupSource(source);
                    return 6;
                }
                Log($"已启动新版程序：{target}{(autostart ? " --autostart" : "")}（PID {p.Id}）");
            }
            catch (Exception ex)
            {
                Log("启动新版程序失败：" + ex.GetType().Name + ": " + ex.Message);
                Notify("程序文件已更新，但启动新版程序失败，请手动运行 BatteryDisplay.exe。", MbIconWarning);
                CleanupSource(source);
                return 6;
            }
        }

        // f) 清理新 exe 临时文件（.bak 保留到下次成功更新覆盖，便于人工回滚）
        CleanupSource(source);
        Log("更新完成");
        return 0;
    }

    private static void CleanupSource(string source)
    {
        try
        {
            if (File.Exists(source))
            {
                File.Delete(source);
                Log("已清理临时文件：" + source);
            }
        }
        catch (Exception ex)
        {
            Log("清理临时文件失败：" + ex.Message);
        }
    }

    private static void EnsureIntegrityLabel(string target)
    {
        try
        {
            var before = RunProcess("icacls.exe", $"\"{target}\"", 10000);
            var low = before.IndexOf("Low Mandatory Level", StringComparison.OrdinalIgnoreCase) >= 0
                      || before.IndexOf("低强制", StringComparison.OrdinalIgnoreCase) >= 0;
            Log(low
                ? "检测到目标文件含 Low 完整性标签，执行 icacls /setintegritylevel Medium"
                : "未检测到 Low 完整性标签（仍幂等设置 Medium 完整性级别）");
            RunProcess("icacls.exe", $"\"{target}\" /setintegritylevel Medium", 10000);
            Log("已执行 icacls /setintegritylevel Medium（幂等，确保无 Low 完整性标签）");
        }
        catch (Exception ex)
        {
            Log("完整性标签处理异常（不影响更新结果）：" + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static string RunProcess(string fileName, string arguments, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi);
        if (p == null) return "";
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            Log($"{fileName} 执行超时（{timeoutMs}ms）");
        }
        return output;
    }
}
