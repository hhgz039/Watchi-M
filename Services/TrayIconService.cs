using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace WatchiM.Services;

/// <summary>
/// Manages the Windows system tray icon and theme-aware quick context menu ("云璃" Light / "墨璃" Dark).
/// </summary>
public sealed class TrayIconService : IDisposable
{
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _topmostItem;
    private readonly ThemedGlowMenuRenderer _lightRenderer = new(isDark: false);
    private readonly ThemedGlowMenuRenderer _darkRenderer = new(isDark: true);
    private IntPtr _fallbackHicon;
    private bool _isDarkTheme;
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
        _menu = new ContextMenuStrip
        {
            Renderer = _lightRenderer,
            ShowImageMargin = false,
            Font = new Font("Microsoft YaHei UI", 9.5f)
        };
        _menu.Opening += (_, _) => ApplyThemeCore(_isDarkTheme);

        _toggleWindowItem = new ToolStripMenuItem(LocalizationService.Instance.GetString("StrTray_ToggleWindow"));
        _toggleWindowItem.Click += (_, _) => ToggleWindowRequested?.Invoke(this, EventArgs.Empty);

        var openFilesItem = new ToolStripMenuItem(LocalizationService.Instance.GetString("StrTray_OpenFiles"));
        openFilesItem.Click += (_, _) => OpenFilesRequested?.Invoke(this, EventArgs.Empty);

        var openFolderItem = new ToolStripMenuItem(LocalizationService.Instance.GetString("StrTray_OpenFolder"));
        openFolderItem.Click += (_, _) => OpenFolderRequested?.Invoke(this, EventArgs.Empty);

        var openPanelItem = new ToolStripMenuItem(LocalizationService.Instance.GetString("StrTray_OpenPanel"));
        openPanelItem.Click += (_, _) => OpenPanelRequested?.Invoke(this, EventArgs.Empty);

        _topmostItem = new ToolStripMenuItem(LocalizationService.Instance.GetString("StrTray_Topmost"));
        _topmostItem.Click += (_, _) => ToggleTopmostRequested?.Invoke(this, EventArgs.Empty);

        var minimizeItem = new ToolStripMenuItem(LocalizationService.Instance.GetString("StrTray_Minimize"));
        minimizeItem.Click += (_, _) => MinimizeToTrayRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new ToolStripMenuItem(LocalizationService.Instance.GetString("StrTray_Exit"));
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _menu.Items.AddRange([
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

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            if (_disposed)
                return;
            var loc = LocalizationService.Instance;
            _toggleWindowItem.Text = loc.GetString("StrTray_ToggleWindow");
            openFilesItem.Text = loc.GetString("StrTray_OpenFiles");
            openFolderItem.Text = loc.GetString("StrTray_OpenFolder");
            openPanelItem.Text = loc.GetString("StrTray_OpenPanel");
            _topmostItem.Text = loc.GetString("StrTray_Topmost");
            minimizeItem.Text = loc.GetString("StrTray_Minimize");
            exitItem.Text = loc.GetString("StrTray_Exit");
        };

        ApplyThemeCore(isDark: false);

        _notifyIcon = new NotifyIcon
        {
            Text = LocalizationService.Instance.GetString("StrApp_Tooltip"),
            Icon = LoadTrayIcon(out _fallbackHicon),
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ToggleWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyTheme(bool isDark)
    {
        _isDarkTheme = isDark;
        if (_disposed)
            return;

        try
        {
            if (_menu.IsHandleCreated && _menu.InvokeRequired)
            {
                _menu.BeginInvoke(() => ApplyThemeCore(isDark));
            }
            else
            {
                ApplyThemeCore(isDark);
            }
        }
        catch
        {
        }
    }

    private void ApplyThemeCore(bool isDark)
    {
        if (_disposed)
            return;

        _isDarkTheme = isDark;
        ThemedMenuPalette palette = isDark ? ThemedMenuPalette.Dark : ThemedMenuPalette.Light;
        _menu.Renderer = isDark ? _darkRenderer : _lightRenderer;
        _menu.BackColor = palette.Background;
        _menu.ForeColor = palette.TextNormal;
        foreach (ToolStripItem item in _menu.Items)
        {
            item.ForeColor = palette.TextNormal;
            item.BackColor = palette.Background;
        }
        _menu.Invalidate();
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

    private readonly record struct ThemedMenuPalette(
        Color Background,
        Color Border,
        Color ItemSelectedFill,
        Color ItemSelectedBorder,
        Color Separator,
        Color TextNormal,
        Color TextSelected,
        Color CheckFill,
        Color CheckSelectedFill,
        Color CheckMark)
    {
        public static readonly ThemedMenuPalette Dark = new(
            Background: Color.FromArgb(22, 27, 38),
            Border: Color.FromArgb(58, 72, 98),
            ItemSelectedFill: Color.FromArgb(46, 62, 94),
            ItemSelectedBorder: Color.FromArgb(91, 141, 239),
            Separator: Color.FromArgb(46, 55, 74),
            TextNormal: Color.FromArgb(232, 240, 252),
            TextSelected: Color.FromArgb(255, 255, 255),
            CheckFill: Color.FromArgb(46, 62, 94),
            CheckSelectedFill: Color.FromArgb(62, 84, 126),
            CheckMark: Color.FromArgb(139, 184, 255));

        public static readonly ThemedMenuPalette Light = new(
            Background: Color.FromArgb(247, 250, 253),
            Border: Color.FromArgb(209, 219, 232),
            ItemSelectedFill: Color.FromArgb(224, 236, 254),
            ItemSelectedBorder: Color.FromArgb(147, 189, 252),
            Separator: Color.FromArgb(225, 231, 240),
            TextNormal: Color.FromArgb(30, 41, 59),
            TextSelected: Color.FromArgb(15, 23, 42),
            CheckFill: Color.FromArgb(219, 234, 254),
            CheckSelectedFill: Color.FromArgb(191, 219, 254),
            CheckMark: Color.FromArgb(37, 99, 235));
    }

    private sealed class ThemedGlowMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly ThemedMenuPalette _palette;

        public ThemedGlowMenuRenderer(bool isDark)
            : base(new ThemedGlowColorTable(isDark ? ThemedMenuPalette.Dark : ThemedMenuPalette.Light))
        {
            _palette = isDark ? ThemedMenuPalette.Dark : ThemedMenuPalette.Light;
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var bgBrush = new SolidBrush(_palette.Background);
            e.Graphics.FillRectangle(bgBrush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Rectangle rect = new(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            using var pen = new Pen(_palette.Border);
            e.Graphics.DrawRectangle(pen, rect);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Rectangle bounds = new(4, 1, Math.Max(0, e.Item.Width - 8), Math.Max(0, e.Item.Height - 2));
            if (e.Item.Selected)
            {
                using var fillBrush = new SolidBrush(_palette.ItemSelectedFill);
                using var borderPen = new Pen(_palette.ItemSelectedBorder);
                e.Graphics.FillRectangle(fillBrush, bounds);
                e.Graphics.DrawRectangle(borderPen, bounds);
            }
            else
            {
                using var bgBrush = new SolidBrush(_palette.Background);
                e.Graphics.FillRectangle(bgBrush, bounds);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(_palette.Separator);
            e.Graphics.DrawLine(pen, 10, y, Math.Max(10, e.Item.Width - 10), y);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle box = new(e.ImageRectangle.X, e.ImageRectangle.Y, e.ImageRectangle.Width, e.ImageRectangle.Height);
            using var fillBrush = new SolidBrush(e.Item.Selected ? _palette.CheckSelectedFill : _palette.CheckFill);
            e.Graphics.FillRectangle(fillBrush, box);

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var checkPen = new Pen(_palette.CheckMark, 1.8f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            float cx = box.X + box.Width * 0.25f;
            float cy = box.Y + box.Height * 0.52f;
            float mx = box.X + box.Width * 0.44f;
            float my = box.Y + box.Height * 0.72f;
            float rx = box.X + box.Width * 0.78f;
            float ry = box.Y + box.Height * 0.30f;
            e.Graphics.DrawLines(checkPen, [new PointF(cx, cy), new PointF(mx, my), new PointF(rx, ry)]);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? _palette.TextSelected : _palette.TextNormal;
            base.OnRenderItemText(e);
        }
    }

    private sealed class ThemedGlowColorTable : ProfessionalColorTable
    {
        private readonly ThemedMenuPalette _palette;

        public ThemedGlowColorTable(ThemedMenuPalette palette)
        {
            _palette = palette;
            UseSystemColors = false;
        }

        public override Color ToolStripDropDownBackground => _palette.Background;
        public override Color MenuBorder => _palette.Border;
        public override Color MenuItemSelected => _palette.ItemSelectedFill;
        public override Color MenuItemSelectedGradientBegin => _palette.ItemSelectedFill;
        public override Color MenuItemSelectedGradientEnd => _palette.ItemSelectedFill;
        public override Color MenuItemPressedGradientBegin => _palette.ItemSelectedFill;
        public override Color MenuItemPressedGradientEnd => _palette.ItemSelectedFill;
        public override Color MenuItemBorder => _palette.ItemSelectedBorder;
        public override Color SeparatorDark => _palette.Separator;
        public override Color SeparatorLight => Color.Transparent;
        public override Color CheckBackground => _palette.CheckFill;
        public override Color CheckSelectedBackground => _palette.CheckSelectedFill;
        public override Color CheckPressedBackground => _palette.CheckSelectedFill;
        public override Color ImageMarginGradientBegin => _palette.Background;
        public override Color ImageMarginGradientMiddle => _palette.Background;
        public override Color ImageMarginGradientEnd => _palette.Background;
    }
}
