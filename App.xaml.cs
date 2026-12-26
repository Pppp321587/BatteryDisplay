using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using BatteryDisplay.Services;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BatteryDisplay;

public partial class App : System.Windows.Application
{
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;
    private BatteryPopupWindow? _popup;
    private DateTime _popupDeactivatedAt = DateTime.MinValue;
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;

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

    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;

    private LowLevelMouseProc? _mouseProc;
    private IntPtr _mouseHook = IntPtr.Zero;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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
        ThemeService.Apply();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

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
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                TogglePopup();
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new RoundedMenuRenderer(new WhiteMenuColorTable(), 14),
            Padding = new Forms.Padding(8),
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Font = new Drawing.Font("Microsoft YaHei UI", 9f),
            ForeColor = Drawing.Color.FromArgb(0x33, 0x33, 0x33)
        };
        menu.Opened += (_, _) =>
        {
            // 横向拉长：固定宽度 200，高度取自动计算值
            var pref = menu.GetPreferredSize(Drawing.Size.Empty);
            var newSize = new Drawing.Size(200, pref.Height);
            menu.AutoSize = false;
            menu.Size = newSize;

            using var path = RoundedMenuRenderer.CreateRoundedPath(new Drawing.Rectangle(0, 0, newSize.Width, newSize.Height), 14);
            menu.Region = new Drawing.Region(path);
        };

        var itemPadding = new Forms.Padding(12, 7, 12, 7);
        var m1 = menu.Items.Add("显示主窗口", null, (_, _) => ShowMainWindow());
        m1.Padding = itemPadding;
        var m2 = menu.Items.Add("刷新", null, (_, _) => _mainWindow?.RefreshDevices());
        m2.Padding = itemPadding;
        menu.Items.Add(new Forms.ToolStripSeparator());
        var m3 = menu.Items.Add("退出", null, (_, _) => ExitApplication());
        m3.Padding = itemPadding;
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

    /// <summary>更新托盘图标为数字徽章（单设备=电量，多设备=设备数）。</summary>
    public void UpdateTrayIcon(int number, int argb)
    {
        if (_trayIcon == null) return;

        var newIcon = GenerateNumberIcon(number, Drawing.Color.FromArgb(argb));
        var oldIcon = _trayIcon.Icon;
        _trayIcon.Icon = newIcon;
        oldIcon?.Dispose();
    }

    private static Drawing.Icon GenerateNumberIcon(int number, Drawing.Color color)
    {
        const int size = 32;
        using var bmp = new Drawing.Bitmap(size, size);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Drawing.Color.Transparent);

            // 圆角胶囊背景
            var rect = new Drawing.RectangleF(2, 2, size - 4, size - 4);
            using var pill = new Drawing.Drawing2D.GraphicsPath();
            float r = 10f;
            float d = r * 2;
            pill.AddArc(rect.X, rect.Y, d, d, 180, 90);
            pill.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            pill.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            pill.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            pill.CloseFigure();
            using var bg = new Drawing.SolidBrush(color);
            g.FillPath(bg, pill);

            // 白色加粗数字
            using var font = new Drawing.Font("Segoe UI", 15f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var format = new Drawing.StringFormat
            {
                Alignment = Drawing.StringAlignment.Center,
                LineAlignment = Drawing.StringAlignment.Center
            };
            using var brush = new Drawing.SolidBrush(Drawing.Color.White);
            g.DrawString(number.ToString(), font, brush, rect, format);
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

    protected override void OnExit(ExitEventArgs e)
    {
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

    /// <summary>托盘菜单配色：白底、浅灰悬停。</summary>
    private sealed class WhiteMenuColorTable : Forms.ProfessionalColorTable
    {
        public override Drawing.Color ToolStripDropDownBackground => Drawing.Color.White;
        public override Drawing.Color ImageMarginGradientBegin => Drawing.Color.White;
        public override Drawing.Color ImageMarginGradientMiddle => Drawing.Color.White;
        public override Drawing.Color ImageMarginGradientEnd => Drawing.Color.White;
        public override Drawing.Color MenuBorder => Drawing.Color.FromArgb(0xE0, 0xE0, 0xE0);
        public override Drawing.Color MenuItemBorder => Drawing.Color.Transparent;
        public override Drawing.Color MenuItemSelected => Drawing.Color.FromArgb(0xF0, 0xF0, 0xF0);
        public override Drawing.Color MenuItemSelectedGradientBegin => Drawing.Color.FromArgb(0xF0, 0xF0, 0xF0);
        public override Drawing.Color MenuItemSelectedGradientEnd => Drawing.Color.FromArgb(0xF0, 0xF0, 0xF0);
        public override Drawing.Color MenuItemPressedGradientBegin => Drawing.Color.FromArgb(0xE8, 0xE8, 0xE8);
        public override Drawing.Color MenuItemPressedGradientMiddle => Drawing.Color.FromArgb(0xE8, 0xE8, 0xE8);
        public override Drawing.Color MenuItemPressedGradientEnd => Drawing.Color.FromArgb(0xE8, 0xE8, 0xE8);
        public override Drawing.Color SeparatorDark => Drawing.Color.FromArgb(0xE0, 0xE0, 0xE0);
        public override Drawing.Color SeparatorLight => Drawing.Color.FromArgb(0xE0, 0xE0, 0xE0);
    }

    /// <summary>托盘菜单渲染器：圆角白底 + 浅灰边框。</summary>
    private sealed class RoundedMenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        private readonly int _radius;
        private int _textLeftX = 24;

        public RoundedMenuRenderer(Forms.ProfessionalColorTable table, int radius) : base(table)
        {
            _radius = radius;
        }

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            // 计算最长文字宽度，据此确定统一左缩进（让最长文字居中、其余左对齐）
            var menu = e.ToolStrip;
            if (menu != null)
            {
                int maxWidth = 0;
                foreach (Forms.ToolStripItem item in menu.Items)
                {
                    if (string.IsNullOrEmpty(item.Text)) continue;
                    var sz = Forms.TextRenderer.MeasureText(item.Text, item.Font);
                    maxWidth = Math.Max(maxWidth, sz.Width);
                }
                _textLeftX = maxWidth > 0 ? Math.Max(24, (menu.Width - maxWidth) / 2) : 24;
            }

            e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var path = CreateRoundedPath(e.AffectedBounds, _radius);
            using var brush = new Drawing.SolidBrush(Drawing.Color.White);
            e.Graphics.FillPath(brush, path);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var rect = new Drawing.Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            using var path = CreateRoundedPath(rect, _radius);
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(0xE0, 0xE0, 0xE0));
            e.Graphics.DrawPath(pen, path);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            // 悬停/按下用浅灰高亮，覆盖默认蓝色
            if (e.Item.Selected || e.Item.Pressed)
            {
                e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var rect = new Drawing.Rectangle(2, 1, e.Item.Width - 5, e.Item.Height - 3);
                using var path = CreateRoundedPath(rect, 5);
                var c = e.Item.Pressed ? Drawing.Color.FromArgb(0xE5, 0xE5, 0xE5) : Drawing.Color.FromArgb(0xF0, 0xF0, 0xF0);
                using var brush = new Drawing.SolidBrush(c);
                e.Graphics.FillPath(brush, path);
            }
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            // 统一左缩进 + 垂直居中：最长文字居中，其余文字左端与它平齐
            if (e.Item == null || string.IsNullOrEmpty(e.Text)) return;

            var font = e.TextFont ?? e.Item.Font;
            var rect = new Drawing.Rectangle(_textLeftX, 0, e.Item.Width - _textLeftX, e.Item.Height);
            Forms.TextRenderer.DrawText(
                e.Graphics,
                e.Text,
                font,
                rect,
                e.TextColor,
                Forms.TextFormatFlags.Left | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.NoPadding);
        }

        public static Drawing.Drawing2D.GraphicsPath CreateRoundedPath(Drawing.Rectangle bounds, int radius)
        {
            var path = new Drawing.Drawing2D.GraphicsPath();
            int d = radius * 2;
            if (d <= 0 || bounds.Width < d || bounds.Height < d)
            {
                path.AddRectangle(bounds);
                return path;
            }
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
