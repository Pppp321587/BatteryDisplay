using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using BatteryDisplay.Services;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BatteryDisplay;

/// <summary>托盘数字徽章类型：单设备电量 / 多设备数量 / 无设备。</summary>
public enum TrayIconKind
{
    Battery,
    DeviceCount,
    NoDevice,
}

public partial class App : System.Windows.Application
{
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;
    private BatteryPopupWindow? _popup;
    private DateTime _popupDeactivatedAt = DateTime.MinValue;
    private TrayMenuWindow? _trayMenu;
    private DateTime _trayMenuClosedAt = DateTime.MinValue;
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private bool _startedWithAutostart;
    private UpdateDialogWindow? _updateDialog;
    private bool _manualCheckInProgress;

    // 全局鼠标钩子：点击弹窗外任意处时关闭弹窗
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    // 获取托盘图标在屏幕上的精确矩形（含溢出面板里的图标）
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeRect iconLocation);

    /// <summary>通过反射拿到 WinForms NotifyIcon 的隐藏窗口句柄和 uID，再向系统查询图标矩形（物理像素）。</summary>
    private bool TryGetTrayIconScreenRect(out NativeRect rect)
    {
        rect = default;
        if (_trayIcon == null) return false;
        try
        {
            IntPtr hwnd = IntPtr.Zero;
            uint uID = 1;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            foreach (var f in typeof(Forms.NotifyIcon).GetFields(flags))
            {
                object? v = f.GetValue(_trayIcon);
                if (v == null) continue;
                if (v is Forms.NativeWindow nw && hwnd == IntPtr.Zero)
                    hwnd = nw.Handle;
                else if ((f.Name.Equals("_id", StringComparison.OrdinalIgnoreCase) || f.Name.Equals("id", StringComparison.OrdinalIgnoreCase)) && v is int id)
                    uID = (uint)id;
            }
            if (hwnd == IntPtr.Zero) return false;

            var ident = new NotifyIconIdentifier
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
                hWnd = hwnd,
                uID = uID
            };
            int hr = Shell_NotifyIconGetRect(ref ident, out rect);
            return hr == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top;
        }
        catch
        {
            return false;
        }
    }

    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;

    private LowLevelMouseProc? _mouseProc;
    private IntPtr _mouseHook = IntPtr.Zero;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 命令行探测模式：枚举 HID 设备并把报告写到程序目录的 hid-probe.txt 后退出（不影响正在运行的实例）
        if (e.Args.Contains("--probe-hid"))
        {
            RunHidProbe();
            Shutdown();
            return;
        }

        _startedWithAutostart = e.Args.Contains("--autostart");

        // 单实例：若已在运行，通知已有实例显示主窗口，本实例退出
        _mutex = new Mutex(true, "BatteryDisplay_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            try { EventWaitHandle.OpenExisting("BatteryDisplay_ShowEvent")?.Set(); } catch { }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "BatteryDisplay_ShowEvent");
        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    _showEvent.WaitOne();
                    Dispatcher.Invoke(ShowMainWindow);
                }
            }
            catch { }
        });

        // 主题：加载并应用（浅色/深色/跟随系统）
        ThemeService.Load();
        UpdateSettings.Load();
        ThemeService.Apply();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // 先初始化托盘图标，再创建主窗口（主窗口构造时立即开始刷新，低电量提醒需要托盘已就绪）
        InitTrayIcon();
        _mainWindow = new MainWindow();

        // 开机自启动时只进托盘，不显示主窗口
        if (!_startedWithAutostart)
            _mainWindow.Show();

        // 自动更新：启动延迟 30 秒首次检查，之后每 6 小时（后台任务，不阻塞界面）
        UpdateService.UpdateAvailable += OnUpdateAvailable;
        UpdateService.StartAutoCheck();

        _mouseProc = MouseHookProc;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, GetModuleHandle(null), 0);
    }

    private static void RunHidProbe()
    {
        try
        {
            string report = HidProbeService.BuildReport();
            string dir = System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            string path = System.IO.Path.Combine(dir, "hid-probe.txt");
            try
            {
                System.IO.File.WriteAllText(path, report, System.Text.Encoding.UTF8);
            }
            catch
            {
                path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "hid-probe.txt");
                System.IO.File.WriteAllText(path, report, System.Text.Encoding.UTF8);
            }
            System.Windows.MessageBox.Show("HID 探测完成，报告已保存到：\n" + path, "设备电量 - HID 探测");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("HID 探测失败：" + ex.Message, "设备电量 - HID 探测");
        }
    }

    private void InitTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "设备电量",
            Visible = true
        };
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                TogglePopup();
            else if (e.Button == Forms.MouseButtons.Right)
                ShowTrayMenu();
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
        // 点击「发现新版本」气泡：打开主窗口并弹出更新确认窗口（若仍有待处理更新）
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (UpdateService.PendingUpdate != null)
                ShowMainWindow();
        };

        // 托盘就绪前产生的通知（如启动后立刻完成首次刷新触发的低电量提醒）现在补发
        foreach (var (title, message, icon) in _pendingNotifications)
            _trayIcon.ShowBalloonTip(5000, title, message, icon);
        _pendingNotifications.Clear();
    }

    private static Drawing.Icon LoadIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/icon.ico");
            var info = System.Windows.Application.GetResourceStream(uri);
            if (info != null)
                return new Drawing.Icon(info.Stream);
        }
        catch
        {
            // 图标加载失败则使用系统默认图标
        }
        return Drawing.SystemIcons.Application;
    }

    private void ShowMainWindow()
    {
        HidePopup();
        CloseTrayMenu();
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();

        // 静默自启时延迟的更新提示：用户打开主窗口时再弹出确认窗口
        var pending = UpdateService.PendingUpdate;
        if (pending != null)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(UpdateService.PendingUpdate, pending))
                    ShowUpdateDialog(pending);
            }));
        }
    }

    private void TogglePopup()
    {
        if (_trayMenu != null)
        {
            CloseTrayMenu();
            return;
        }
        if (_popup != null)
        {
            HidePopup();
            return;
        }
        // 若刚因失去焦点被隐藏，则忽略本次点击（避免点了托盘反而重新弹出）
        if ((DateTime.Now - _popupDeactivatedAt).TotalMilliseconds < 300)
            return;

        ShowPopup();
    }

    private void ShowPopup()
    {
        if (_mainWindow == null) return;
        HidePopup(immediate: true);
        CloseTrayMenu(immediate: true);

        var popup = new BatteryPopupWindow(_mainWindow.Devices)
        {
            Left = -10000,
            Top = -10000
        };
        _popup = popup;
        popup.Deactivated += (_, _) =>
        {
            if (ReferenceEquals(_popup, popup))
                HidePopup();
        };
        popup.Show();
        popup.UpdateLayout();

        // 定位到托盘图标上方（用当前鼠标位置；注意物理像素 → WPF DIP 换算，否则高 DPI 缩放下会错位）
        var wa = System.Windows.SystemParameters.WorkArea;
        var cursor = Forms.Cursor.Position; // 屏幕物理像素
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(popup);
        double cursorX = cursor.X / dpi.DpiScaleX;
        double cursorY = cursor.Y / dpi.DpiScaleY;
        double width = popup.ActualWidth;
        double height = popup.ActualHeight;
        double x = Math.Clamp(cursorX - width / 2.0, wa.Left + 8.0, wa.Right - width - 8.0);
        // 窗口底部有 RiseOffset 留白：窗口顶部 = 光标Y - 窗口高，卡片最终底边在光标上方 12px；
        // 动画开始时卡片下移 12px（底边刚好贴近光标），再向上滑入
        double y = Math.Clamp(cursorY - height, wa.Top + 8.0, wa.Bottom - height);
        popup.Left = x;
        popup.Top = y;
        popup.PlayShowAnimation();
        popup.Activate();
    }

    private void HidePopup(bool immediate = false)
    {
        var popup = _popup;
        if (popup == null) return;
        _popup = null;
        _popupDeactivatedAt = DateTime.Now;
        if (immediate || !popup.IsVisible)
        {
            try { popup.Close(); } catch { }
            return;
        }
        popup.PlayHideAnimation(() => { try { popup.Close(); } catch { } });
    }

    private void ShowTrayMenu()
    {
        if (_trayMenu != null)
        {
            CloseTrayMenu();
            return;
        }
        // 右键菜单刚因点击托盘关闭时，忽略紧随其后的开启请求，避免重复弹出
        if ((DateTime.Now - _trayMenuClosedAt).TotalMilliseconds < 220)
            return;

        HidePopup();

        // 定位（参照 Telegram）：以隐藏托盘图标的中心为锚点，菜单从图标右下侧向右下方展开
        //（优先用系统 API 拿到图标精确矩形；拿不到时退回鼠标位置）
        // 必须在 Show 之前算好并设置 Left/Top：否则窗口会先在默认位置显示一帧再跳过来，产生闪烁
        var wa = System.Windows.SystemParameters.WorkArea;
        var cursor = Forms.Cursor.Position;
        double scaleX = 1.0, scaleY = 1.0;
        if (_mainWindow != null)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(_mainWindow);
            scaleX = dpi.DpiScaleX;
            scaleY = dpi.DpiScaleY;
        }

        double anchorX, anchorY;
        if (TryGetTrayIconScreenRect(out var iconRect))
        {
            anchorX = (iconRect.Left + iconRect.Right) / 2.0 / scaleX;
            anchorY = (iconRect.Top + iconRect.Bottom) / 2.0 / scaleY;
        }
        else
        {
            anchorX = cursor.X / scaleX;
            anchorY = cursor.Y / scaleY;
        }

        double boxW = TrayMenuWindow.BoxWidth;
        double boxH = TrayMenuWindow.BoxHeight;
        // 左缘在图标中心偏右约 6px、上缘贴着图标中心，向右下方展开；超出屏幕时夹回工作区
        double boxLeft = Math.Clamp(anchorX + 6.0, wa.Left + 8.0, Math.Max(wa.Left + 8.0, wa.Right - boxW - 8.0));
        double boxTop = Math.Clamp(anchorY, wa.Top + 8.0, Math.Max(wa.Top + 8.0, wa.Bottom - boxH - 8.0));

        var menu = new TrayMenuWindow(UpdateService.PendingUpdate != null)
        {
            Left = boxLeft - TrayMenuWindow.ShadowMarginLeft,
            Top = boxTop - TrayMenuWindow.ShadowMarginTop
        };
        _trayMenu = menu;
        menu.ShowMainRequested += () => ShowMainWindow();
        menu.RefreshRequested += () =>
        {
            CloseTrayMenu();
            _mainWindow?.RefreshDevices();
        };
        menu.CheckUpdateRequested += () =>
        {
            CloseTrayMenu();
            _ = CheckUpdatesManuallyAsync();
        };
        menu.ExitRequested += () =>
        {
            CloseTrayMenu(immediate: true);
            ExitApplication();
        };
        menu.Deactivated += (_, _) =>
        {
            if (ReferenceEquals(_trayMenu, menu))
                CloseTrayMenu();
        };
        menu.Show();
        menu.UpdateLayout();
        menu.PlayShowAnimation();
        menu.Activate();
    }

    private void CloseTrayMenu(bool immediate = false)
    {
        var menu = _trayMenu;
        if (menu == null) return;
        _trayMenu = null;
        _trayMenuClosedAt = DateTime.Now;
        if (immediate || !menu.IsVisible)
        {
            try { menu.Close(); } catch { }
            return;
        }
        // 关闭淡出（约 100ms）后再关闭窗口
        menu.PlayHideAnimation(() => { try { menu.Close(); } catch { } });
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        int msg = wParam.ToInt32();
        if (nCode >= 0 && (msg == WmLButtonDown || msg == WmRButtonDown || msg == WmMButtonDown))
        {
            var pos = Forms.Cursor.Position;
            var popup = _popup;
            if (popup != null && popup.IsVisible && !IsPointInWindow(popup, pos.X, pos.Y))
                HidePopup();
            var menu = _trayMenu;
            if (menu != null && menu.IsVisible && !IsPointInWindow(menu, pos.X, pos.Y))
                CloseTrayMenu();
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static bool IsPointInWindow(System.Windows.Window window, int screenX, int screenY)
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
        double left = window.Left * dpi.DpiScaleX;
        double top = window.Top * dpi.DpiScaleY;
        double right = left + window.ActualWidth * dpi.DpiScaleX;
        double bottom = top + window.ActualHeight * dpi.DpiScaleY;
        return screenX >= left && screenX <= right && screenY >= top && screenY <= bottom;
    }

    private readonly List<(string Title, string Message, Forms.ToolTipIcon Icon)> _pendingNotifications = new();

    public void ShowNotification(string title, string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Warning)
    {
        if (_trayIcon == null)
        {
            _pendingNotifications.Add((title, message, icon));
            return;
        }
        _trayIcon.ShowBalloonTip(5000, title, message, icon);
    }

    public void UpdateTrayTooltip(string text)
    {
        if (_trayIcon != null)
            _trayIcon.Text = text;
    }

    /// <summary>更新托盘图标为数字徽章（单设备=实心电量胶囊；多设备=白底蓝框数量；无设备=灰框 0）。</summary>
    public void UpdateTrayIcon(int number, int argb, TrayIconKind kind)
    {
        if (_trayIcon == null) return;

        var newIcon = GenerateNumberIcon(number, Drawing.Color.FromArgb(argb), kind);
        var oldIcon = _trayIcon.Icon;
        _trayIcon.Icon = newIcon;
        oldIcon?.Dispose();
    }

    private static Drawing.Icon GenerateNumberIcon(int number, Drawing.Color color, TrayIconKind kind)
    {
        const int size = 32;
        string text = number.ToString();
        bool threeDigits = text.Length >= 3;

        using var bmp = new Drawing.Bitmap(size, size);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            // 圆角胶囊背景：三位数（如 100）时用满整格宽度，避免数字贴边变形
            var rect = threeDigits
                ? new Drawing.RectangleF(1, 2, size - 2, size - 4)
                : new Drawing.RectangleF(2, 2, size - 4, size - 4);
            using var pill = new Drawing.Drawing2D.GraphicsPath();
            float r = 10f;
            float d = r * 2;
            pill.AddArc(rect.X, rect.Y, d, d, 180, 90);
            pill.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            pill.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            pill.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            pill.CloseFigure();

            Drawing.Color textColor;
            if (kind == TrayIconKind.Battery)
            {
                // 单设备电量：实心胶囊 + 白字（颜色随电量绿/橙/红/灰）
                using var bg = new Drawing.SolidBrush(color);
                g.FillPath(bg, pill);
                textColor = Drawing.Color.White;
            }
            else
            {
                // 多设备数量：白底 + 蓝色描边 + 蓝字；无设备：透明底 + 灰框灰字
                if (kind == TrayIconKind.DeviceCount)
                {
                    using var bg = new Drawing.SolidBrush(Drawing.Color.White);
                    g.FillPath(bg, pill);
                }
                using var pen = new Drawing.Pen(color, 2f) { LineJoin = Drawing.Drawing2D.LineJoin.Round };
                g.DrawPath(pen, pill);
                textColor = color;
            }

            // 加粗数字：三位数用小一号字；用排版格式实测文字尺寸后精确水平/垂直居中
            float fontSize = threeDigits ? 13f : 15f;
            using var font = new Drawing.Font("Segoe UI", fontSize, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var format = new Drawing.StringFormat(Drawing.StringFormat.GenericTypographic)
            {
                Alignment = Drawing.StringAlignment.Near,
                LineAlignment = Drawing.StringAlignment.Near
            };
            format.FormatFlags |= Drawing.StringFormatFlags.NoWrap | Drawing.StringFormatFlags.NoClip;
            using var brush = new Drawing.SolidBrush(textColor);
            var textSize = g.MeasureString(text, font, 256, format);
            float tx = rect.X + (rect.Width - textSize.Width) / 2f;
            float ty = rect.Y + (rect.Height - textSize.Height) / 2f;
            g.DrawString(text, font, brush, tx, ty, format);
        }

        IntPtr hicon = bmp.GetHicon();
        try
        {
            return (Drawing.Icon)Drawing.Icon.FromHandle(hicon).Clone();
        }
        finally
        {
            DestroyIcon(hicon);
        }
    }

    private void ExitApplication()
    {
        if (_mainWindow != null) _mainWindow.ForceClose = true;
        _trayIcon?.Dispose();
        Shutdown();
    }

    private void OnUpdateAvailable(UpdateInfo info)
    {
        UpdateService.Log(
            $"[UI] 收到新版本通知：v{info.Version}（当前 v{UpdateService.GetCurrentVersionText()}，" +
            $"IsIgnored={info.IsIgnored}，UI线程={Dispatcher.CheckAccess()}）");

        // 静默自启（--autostart 且主窗口未显示）时不直接弹窗，先以托盘气泡提醒；
        // 用户打开主窗口或手动「检查更新」时再弹出更新确认窗口
        bool silentAutostart = _startedWithAutostart && (_mainWindow == null || !_mainWindow.IsVisible);
        if (silentAutostart)
        {
            UpdateService.Log("[UI] 静默自启模式：改用托盘气泡提醒，暂不弹更新窗口");
            ShowNotification(
                "发现新版本",
                $"设备电量 v{info.Version} 已发布（当前 v{UpdateService.GetCurrentVersionText()}），打开主窗口或右键托盘「发现新版本」即可更新。",
                Forms.ToolTipIcon.Info);
            return;
        }

        ShowUpdateDialog(info);
    }

    private void ShowUpdateDialog(UpdateInfo info)
    {
        if (_updateDialog != null)
        {
            try { _updateDialog.Activate(); } catch { }
            return;
        }
        HidePopup();
        CloseTrayMenu();

        var dialog = new UpdateDialogWindow(info, UpdateService.GetCurrentVersionText());
        _updateDialog = dialog;
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_updateDialog, dialog)) _updateDialog = null;
        };
        // 不使用 CenterOwner：主窗口位置可能偏下，会把弹窗带到屏幕外；统一居中于屏幕工作区
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowDialog();
    }

    public async Task CheckUpdatesManuallyAsync()
    {
        if (_manualCheckInProgress) return;
        _manualCheckInProgress = true;
        try
        {
            var info = await UpdateService.CheckManualAsync();
            if (info != null)
            {
                UpdateService.SetPendingUpdate(info);
                ShowUpdateDialog(info);
                return;
            }

            var message = UpdateService.LastCheckMessage;
            UpdateService.Log("[UI] 手动检查无更新可提示：" + message);
            bool rateLimited = message.StartsWith("GitHub 接口暂时限流", StringComparison.Ordinal);
            bool failed = message.Contains("失败") || message.Contains("异常") || message.Contains("无法") || message.Contains("解析");
            ShowNotification(
                "检查更新",
                rateLimited ? message
                    : failed ? "检查更新失败，请稍后重试（详情见 update.log）"
                    : (string.IsNullOrEmpty(message) ? "当前已是最新版本" : message),
                Forms.ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            UpdateService.Log("[UI] 手动检查异常：" + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _manualCheckInProgress = false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_updateDialog != null)
        {
            try { _updateDialog.Close(); } catch { }
        }
        UpdateService.StopAutoCheck();
        UpdateService.UpdateAvailable -= OnUpdateAvailable;
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _trayIcon?.Dispose();
        _showEvent?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.General)
            ThemeService.Apply();
    }

}
