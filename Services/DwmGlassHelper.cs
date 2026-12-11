using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WatchiM.Services;

/// <summary>
/// Manages window DWM attributes, rendering tier diagnostics, and explicit Win32 Topmost z-order enforcement.
/// On Windows 10 layered cutout/rounded windows (AllowsTransparency=True), Win32 SetWindowRgn produces
/// 1-bit jagged edges and DwmExtendFrameIntoClientArea adds a rectangular DWM frame around irregular vinyl
/// or CornerRadius=20 popups, so pure WPF 8-bit layered alpha with GPU BitmapCache + ps_2_0 ShaderEffect is used.
/// </summary>
public static class DwmGlassHelper
{
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const uint DWMWCP_DONOTROUND = 1;
    private const uint DWMWCP_ROUND = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint dwAttribute, ref uint pvAttribute, int cbAttribute);

    public static int HardwareRenderTier => (int)(RenderCapability.Tier >> 16);

    public static string GetRenderTierDiagnostic(Window? window = null)
    {
        int tier = HardwareRenderTier;
        RenderMode procMode = RenderOptions.ProcessRenderMode;
        string targetMode = "N/A";
        if (window != null && PresentationSource.FromVisual(window) is HwndSource hs && hs.CompositionTarget != null)
        {
            targetMode = hs.CompositionTarget.RenderMode.ToString();
        }
        return $"RenderCapability.Tier={tier} (0x{RenderCapability.Tier:X}), ProcessRenderMode={procMode}, HwndTarget.RenderMode={targetMode}";
    }

    public static void UpdateWindowGlass(Window window, bool enableGlass, double marginDip, double cornerRadiusDip)
    {
        if (window == null)
            return;

        _ = marginDip;
        // For AllowsTransparency=True layered windows, WPF renders anti-aliased per-pixel alpha directly;
        // on non-layered Windows 11 WindowChrome windows, optionally hint DWM rounded corners.
        if (!window.AllowsTransparency)
        {
            var helper = new WindowInteropHelper(window);
            if (helper.Handle != IntPtr.Zero)
            {
                uint pref = enableGlass && cornerRadiusDip > 0 ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
                _ = DwmSetWindowAttribute(helper.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(uint));
            }
        }

        Trace.WriteLine($"[DwmGlassHelper] {window.GetType().Name}: {GetRenderTierDiagnostic(window)}");
    }

    /// <summary>
    /// Enforces Win32 Topmost z-order reliably for floating transparent windows without stealing focus.
    /// </summary>
    public static void ApplyTopmost(Window window, bool topmost)
    {
        window.Topmost = topmost;
        var helper = new WindowInteropHelper(window);
        if (helper.Handle != IntPtr.Zero)
        {
            uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | (window.IsVisible ? SWP_SHOWWINDOW : 0u);
            _ = SetWindowPos(helper.Handle, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            return;
        }

        EventHandler? deferred = null;
        deferred = (_, _) =>
        {
            window.SourceInitialized -= deferred;
            var h = new WindowInteropHelper(window).Handle;
            if (h != IntPtr.Zero)
            {
                uint f = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | (window.IsVisible ? SWP_SHOWWINDOW : 0u);
                _ = SetWindowPos(h, window.Topmost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, f);
            }
        };
        window.SourceInitialized += deferred;
    }
}
