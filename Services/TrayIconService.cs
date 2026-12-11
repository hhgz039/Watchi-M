using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace WatchiM.Services;

/// <summary>
/// Manages the Windows system tray icon and dark-styled quick context menu.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _topmostItem;
    private IntPtr _fallbackHicon;
    private volatile bool _disposed;
    private readonly ToolStripMenuItem _toggleWindowItem;

    public event EventHandler? ToggleWindowRequested;
    public event EventHandler? OpenFilesRequested;
    public event EventHandler? OpenFolderRequested;
    public event EventHandler? OpenPanelRequested;
    public event EventHandler? ToggleTopmostRequested;
    public event EventHandler? MinimizeToTrayRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new DarkGlowMenuRenderer(),
            ShowImageMargin = false,
            Font = new Font("Microsoft YaHei UI", 9.5f),
            BackColor = Color.FromArgb(20, 26, 46),
            ForeColor = Color.FromArgb(232, 241, 255)
        };

        _toggleWindowItem = new ToolStripMenuItem("显示 / 隐藏主窗口");
        _toggleWindowItem.Click += (_, _) => ToggleWindowRequested?.Invoke(this, EventArgs.Empty);

        var openFilesItem = new ToolStripMenuItem("打开文件...");
        openFilesItem.Click += (_, _) => OpenFilesRequested?.Invoke(this, EventArgs.Empty);

        var openFolderItem = new ToolStripMenuItem("打开文件夹...");
        openFolderItem.Click += (_, _) => OpenFolderRequested?.Invoke(this, EventArgs.Empty);

        var openPanelItem = new ToolStripMenuItem("播放列表与音效浮窗");
        openPanelItem.Click += (_, _) => OpenPanelRequested?.Invoke(this, EventArgs.Empty);

        _topmostItem = new ToolStripMenuItem("窗口置顶");
        _topmostItem.Click += (_, _) => ToggleTopmostRequested?.Invoke(this, EventArgs.Empty);

        var minimizeItem = new ToolStripMenuItem("最小化到托盘");
        minimizeItem.Click += (_, _) => MinimizeToTrayRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new ToolStripMenuItem("退出 Watchi M");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        menu.Items.AddRange([
            _toggleWindowItem,
            new ToolStripSeparator(),
            openFilesItem,
            openFolderItem,
            openPanelItem,
            new ToolStripSeparator(),
            _topmostItem,
            minimizeItem,
            new ToolStripSeparator(),
            exitItem
        ]);

        _notifyIcon = new NotifyIcon
        {
            Text = "Watchi M - 桌面悬浮音乐播放器",
            Icon = LoadTrayIcon(out _fallbackHicon),
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ToggleWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateTopmostState(bool isTopmost)
    {
        if (_disposed)
            return;

        try { _topmostItem.Checked = isTopmost; } catch { }
    }

    public void UpdateTooltip(string text)
    {
        if (_disposed)
            return;

        try
        {
            // NotifyIcon.Text is limited to 63 characters on Windows.
            _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
        }
        catch
        {
        }
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed)
            return;

        try { _notifyIcon.ShowBalloonTip(3000, title, message, ToolTipIcon.Info); } catch { }
    }

    public static void ApplyWindowIcon(System.Windows.Window window)
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "watchi_m.ico");
            if (File.Exists(iconPath))
            {
                window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
                    new Uri(iconPath, UriKind.Absolute),
                    System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            }
        }
        catch
        {
            // Keep default Win32 executable icon if external ico is unavailable.
        }
    }

    private static Icon LoadTrayIcon(out IntPtr hIconToDestroy)
    {
        hIconToDestroy = IntPtr.Zero;
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "watchi_m.ico");
            if (File.Exists(iconPath))
            {
                return new Icon(iconPath);
            }

            var uri = new Uri("pack://application:,,,/Assets/watchi_m.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo != null)
            {
                using Stream stream = streamInfo.Stream;
                return new Icon(stream);
            }
        }
        catch
        {
            // Fall back to generated vinyl disc icon below.
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var outerBrush = new SolidBrush(Color.FromArgb(18, 22, 34));
            g.FillEllipse(outerBrush, 2, 2, 28, 28);
            using var rimPen = new Pen(Color.FromArgb(184, 216, 255), 1.6f);
            g.DrawEllipse(rimPen, 2, 2, 28, 28);
            using var centerBrush = new SolidBrush(Color.FromArgb(135, 185, 255));
            g.FillEllipse(centerBrush, 10, 10, 12, 12);
        }

        hIconToDestroy = bmp.GetHicon();
        return Icon.FromHandle(hIconToDestroy);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try { _notifyIcon.Visible = false; } catch { }
        try { _notifyIcon.ContextMenuStrip?.Dispose(); } catch { }
        try { _notifyIcon.Dispose(); } catch { }
        IntPtr hIcon = Interlocked.Exchange(ref _fallbackHicon, IntPtr.Zero);
        if (hIcon != IntPtr.Zero)
        {
            try { DestroyIcon(hIcon); } catch { }
        }
    }

    private sealed class DarkGlowMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkGlowMenuRenderer() : base(new DarkGlowColorTable()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected
                ? Color.FromArgb(255, 255, 255)
                : Color.FromArgb(224, 234, 250);
            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkGlowColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(20, 26, 46);
        public override Color MenuBorder => Color.FromArgb(75, 184, 216, 255);
        public override Color MenuItemSelected => Color.FromArgb(55, 130, 175, 255);
        public override Color MenuItemBorder => Color.FromArgb(90, 184, 216, 255);
        public override Color SeparatorDark => Color.FromArgb(50, 184, 216, 255);
        public override Color SeparatorLight => Color.Transparent;
        public override Color CheckBackground => Color.FromArgb(65, 184, 216, 255);
        public override Color CheckSelectedBackground => Color.FromArgb(95, 184, 216, 255);
    }
}
