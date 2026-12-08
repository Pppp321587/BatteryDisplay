using System.Runtime.InteropServices;
using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BatteryDisplay;

public partial class App : System.Windows.Application
{
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;
    private BatteryPopupWindow? _popup;
    private DateTime _popupDeactivatedAt = DateTime.MinValue;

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

    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;

    private LowLevelMouseProc? _mouseProc;
    private IntPtr _mouseHook = IntPtr.Zero;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mainWindow = new MainWindow();
        InitTrayIcon();

        // 开机自启动时只进托盘，不显示主窗口
        if (!e.Args.Contains("--autostart"))
            _mainWindow.Show();

        _mouseProc = MouseHookProc;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, GetModuleHandle(null), 0);
    }

    private void InitTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "设备电量",
            Visible = true
        };
        _trayIcon.Click += (_, _) => TogglePopup();
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowMainWindow());
        menu.Items.Add("刷新", null, (_, _) => _mainWindow?.RefreshDevices());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitApplication());
        _trayIcon.ContextMenuStrip = menu;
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
        _popup?.Hide();
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void TogglePopup()
    {
        if (_popup != null && _popup.IsVisible)
        {
            _popup.Hide();
            return;
        }
        // 若刚因失去焦点被隐藏，则忽略本次点击（避免点了托盘反而重新弹出）
        if (_popup != null && (DateTime.Now - _popupDeactivatedAt).TotalMilliseconds < 300)
            return;

        ShowPopup();
    }

    private void ShowPopup()
    {
        _popup?.Close();
        if (_mainWindow == null) return;

        _popup = new BatteryPopupWindow(_mainWindow.Devices)
        {
            Left = -10000,
            Top = -10000
        };
        _popup.Deactivated += (_, _) =>
        {
            _popupDeactivatedAt = DateTime.Now;
            _popup?.Hide();
        };
        _popup.Show();
        _popup.UpdateLayout();

        // 定位到托盘图标上方（用当前鼠标位置；注意物理像素 → WPF DIP 换算，否则高 DPI 缩放下会错位）
        var wa = System.Windows.SystemParameters.WorkArea;
        var cursor = Forms.Cursor.Position; // 屏幕物理像素
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(_popup);
        double cursorX = cursor.X / dpi.DpiScaleX;
        double cursorY = cursor.Y / dpi.DpiScaleY;
        double width = _popup.ActualWidth;
        double height = _popup.ActualHeight;
        double x = Math.Clamp(cursorX - width / 2.0, wa.Left + 8.0, wa.Right - width - 8.0);
        double y = Math.Clamp(cursorY - height - 12.0, wa.Top + 8.0, wa.Bottom - height - 8.0);
        _popup.Left = x;
        _popup.Top = y;
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        int msg = wParam.ToInt32();
        if (nCode >= 0 && (msg == WmLButtonDown || msg == WmRButtonDown || msg == WmMButtonDown))
        {
            var popup = _popup;
            if (popup != null && popup.IsVisible)
            {
                var pos = Forms.Cursor.Position;
                if (!IsPointInPopup(popup, pos.X, pos.Y))
                {
                    popup.Hide();
                    _popupDeactivatedAt = DateTime.Now;
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static bool IsPointInPopup(System.Windows.Window popup, int screenX, int screenY)
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(popup);
        double left = popup.Left * dpi.DpiScaleX;
        double top = popup.Top * dpi.DpiScaleY;
        double right = left + popup.ActualWidth * dpi.DpiScaleX;
        double bottom = top + popup.ActualHeight * dpi.DpiScaleY;
        return screenX >= left && screenX <= right && screenY >= top && screenY <= bottom;
    }

    public void ShowNotification(string title, string message)
    {
        _trayIcon?.ShowBalloonTip(5000, title, message, Forms.ToolTipIcon.Warning);
    }

    public void UpdateTrayTooltip(string text)
    {
        if (_trayIcon != null)
            _trayIcon.Text = text;
    }

    private void ExitApplication()
    {
        if (_mainWindow != null) _mainWindow.ForceClose = true;
        _trayIcon?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _trayIcon?.Dispose();
        base.OnExit(e);
    }
}
