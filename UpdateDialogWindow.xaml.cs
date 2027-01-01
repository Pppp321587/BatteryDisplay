using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BatteryDisplay.Services;

namespace BatteryDisplay;

/// <summary>
/// 发现新版本的确认弹窗（WPF 自绘，跟随 ThemeService 浅色/深色主题与配色）：
/// 标题 + 更新说明（只读滚动）+ [立即更新] [以后再说] [忽略此版本]；
/// 下载中显示进度条与「取消」，更新成功后启动独立更新器并退出主程序。
/// </summary>
public partial class UpdateDialogWindow : Window
{
    private readonly UpdateInfo _info;
    private CancellationTokenSource? _cts;
    private bool _downloading;

    public UpdateDialogWindow(UpdateInfo info, string currentVersionText)
    {
        InitializeComponent();
        _info = info;
        TitleText.Text = $"发现新版本 v{info.Version}（当前 v{currentVersionText}）";
        NotesText.Text = FormatReleaseNotes(info.Notes);
        IgnoredBanner.Visibility = info.IsIgnored ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>把 Release Notes 的简单 Markdown 转成便于阅读的纯文本（去 # 标题标记、** 加粗、- 列表转圆点）。</summary>
    private static string FormatReleaseNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return "（此版本未提供更新说明）";
        var lines = notes.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new System.Text.StringBuilder();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("### ")) line = line[4..];
            else if (line.StartsWith("## ")) line = line[3..];
            else if (line.StartsWith("# ")) line = line[2..];
            if (line.StartsWith("- ") || line.StartsWith("* ")) line = "• " + line[2..];
            line = line.Replace("**", "").Replace("`", "");
            if (line.Length == 0)
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n")) sb.Append('\n');
            }
            else
            {
                sb.AppendLine(line);
            }
        }
        return sb.ToString().Trim();
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) return;
        _ = StartDownloadAsync();
    }

    private async Task StartDownloadAsync()
    {
        _downloading = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        UpdateService.Log($"[UI] 用户选择立即更新 v{_info.Version}，开始下载");
        ActionsPanel.Visibility = Visibility.Collapsed;
        DownloadPanel.Visibility = Visibility.Visible;
        CancelDownloadButton.IsEnabled = true;
        DownloadProgress.Value = 0;
        DownloadStatusText.Text = $"正在下载 v{_info.Version}… 0%";
        StatusText.Visibility = Visibility.Collapsed;

        var progress = new Progress<double>(p =>
        {
            if (!_downloading) return;
            DownloadProgress.Value = p;
            DownloadStatusText.Text = p >= 100
                ? "下载完成，正在校验并启动更新器…"
                : $"正在下载 v{_info.Version}… {p:0}%";
        });

        UpdateService.UpdateInstallResult result;
        try
        {
            result = await UpdateService.DownloadAndStartUpdaterAsync(_info, progress, token);
        }
        catch (Exception ex)
        {
            UpdateService.Log("[UI] 更新流程异常：" + ex.GetType().Name + ": " + ex.Message);
            result = new UpdateService.UpdateInstallResult { Error = "更新异常：" + ex.Message };
        }

        _downloading = false;
        if (result.Success)
        {
            UpdateService.Log("[UI] 更新器已启动，主程序退出以完成替换");
            System.Windows.Application.Current?.Shutdown();
            return;
        }

        // 失败/取消：恢复按钮区，允许重试或稍后再处理
        ActionsPanel.Visibility = Visibility.Visible;
        DownloadPanel.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Visible;
        StatusText.Text = result.Canceled ? "已取消下载。" : "更新失败：" + result.Error;
        UpdateService.Log("[UI] 更新未完成：" + (result.Canceled ? "用户取消下载" : result.Error));
    }

    private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        CancelDownloadButton.IsEnabled = false;
        DownloadStatusText.Text = "正在取消…";
        try { _cts?.Cancel(); } catch { }
    }

    private void LaterButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateSettings.DismissVersion(_info.Version, DateTime.UtcNow);
        UpdateService.ClearPendingUpdate();
        UpdateService.Log($"[UI] 用户选择以后再说 v{_info.Version}（24 小时内自动检查不再提示该版本）");
        Close();
    }

    private void IgnoreButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateSettings.IgnoreVersion(_info.Version);
        UpdateService.ClearPendingUpdate();
        UpdateService.Log($"[UI] 用户忽略版本 v{_info.Version}（发布更高版本后恢复自动提示）");
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_downloading)
        {
            // 下载中关闭窗口视为取消下载，窗口保留到下载任务收尾显示「已取消下载」
            e.Cancel = true;
            CancelDownloadButton.IsEnabled = false;
            DownloadStatusText.Text = "正在取消…";
            try { _cts?.Cancel(); } catch { }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _cts?.Dispose();
        base.OnClosed(e);
    }
}
