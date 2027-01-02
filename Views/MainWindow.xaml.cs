using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using WatchiM.Models;
using WatchiM.Services;
using WatchiM.ViewModels;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;

namespace WatchiM.Views;

/// <summary>
/// Interaction logic for MainWindow.xaml (view switching, throttled resizing, Win32 WndProc hook, animations).
/// </summary>
public partial class MainWindow : Window
{
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int GWL_STYLE = -16;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_SYSMENU = 0x00080000;

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public WIN32_POINT ptReserved;
        public WIN32_POINT ptMaxSize;
        public WIN32_POINT ptMaxPosition;
        public WIN32_POINT ptMinTrackSize;
        public WIN32_POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public WIN32_RECT rcMonitor;
        public WIN32_RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
        => IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        => IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    private static readonly KeySpline IosDecelSpline = CreateFrozenSpline(0.22, 1.0, 0.36, 1.0);
    private static readonly CubicEase OutEase = CreateFrozenEase();

    private static CubicEase CreateFrozenEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private readonly MainViewModel _viewModel;
    private readonly LibraryViewModel _libraryViewModel;
    private readonly ThemeService? _themeService;
    private readonly DispatcherTimer _savePositionDebounce;
    private int _pendingWheelNotches;
    private bool _wheelScaleQueued;
    private bool _isDraggingProgress;
    private double _scrubTargetSeconds;
    private bool _allowClose;
    private bool _closingFallbackQueued;

    private sealed class LyricFloatAnimSlot
    {
        public int Fps = -1;
        public DoubleAnimation? SlideAnim;
        public DoubleAnimation? FadeAnim;

        public (DoubleAnimation Slide, DoubleAnimation Fade) GetOrCreate(int desiredFps)
        {
            if (Fps == desiredFps && SlideAnim != null && FadeAnim != null)
                return (SlideAnim, FadeAnim);

            var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = OutEase };
            Timeline.SetDesiredFrameRate(slide, desiredFps);
            slide.Freeze();

            var fade = new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = OutEase };
            Timeline.SetDesiredFrameRate(fade, desiredFps);
            fade.Freeze();

            SlideAnim = slide;
            FadeAnim = fade;
            Fps = desiredFps;
            return (slide, fade);
        }
    }

    private sealed class RevealAnimSlot
    {
        private int _showFps = -1;
        private int _showDurationMs = -1;
        private int _hideFps = -1;
        private int _hideDurationMs = -1;
        private DoubleAnimation? _showAnim;
        private DoubleAnimation? _hideAnim;

        public DoubleAnimation GetOrCreate(bool reveal, int durationMs, int desiredFps)
        {
            if (reveal)
            {
                if (_showAnim == null || _showFps != desiredFps || _showDurationMs != durationMs)
                {
                    var show = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = OutEase };
                    Timeline.SetDesiredFrameRate(show, desiredFps);
                    show.Freeze();
                    _showAnim = show;
                    _showFps = desiredFps;
                    _showDurationMs = durationMs;
                }
                return _showAnim;
            }

            if (_hideAnim == null || _hideFps != desiredFps || _hideDurationMs != durationMs)
            {
                var hide = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = OutEase };
                Timeline.SetDesiredFrameRate(hide, desiredFps);
                hide.Freeze();
                _hideAnim = hide;
                _hideFps = desiredFps;
                _hideDurationMs = durationMs;
            }
            return _hideAnim;
        }
    }

    private readonly LyricFloatAnimSlot _lyricFloat3DSlot = new();
    private readonly LyricFloatAnimSlot _lyricFloatUltraSlot = new();
    private readonly LyricFloatAnimSlot _lyricFloatClassicSlot = new();
    private readonly Dictionary<UIElement, RevealAnimSlot> _revealAnimSlots = new();

    private System.Drawing.Point _resizeStartCursor;
    private double _resizeStartLeft;
    private double _resizeStartTop;
    private double _resizeStartWidth;
    private double _resizeStartHeight;
    private double _dpiScale = 1.0;
    private long _lastResizeApplyTicks;
    private bool _isInResizeOrMove;
    private int _viewTransitionVersion;
    private bool _suppressPositionCapture;
    private readonly Dictionary<UIElement, int> _lyricSlotTokens = new();
    private LyricDisplayMode _currentLyricMode = LyricDisplayMode.Classic;
    private VinylDisplayMode _currentVinylMode = VinylDisplayMode.Classic;
    private int _vinylTransitionToken;
    private int _vinylPulseToken;
    private int _chibiSlotToken;

    public double SavedLeft { get; private set; }
    public double SavedTop { get; private set; }

    public event EventHandler? HostLocationOrSizeChanged;
    public event EventHandler? PersistPositionRequested;

    public MainWindow(MainViewModel viewModel, LibraryViewModel libraryViewModel, ThemeService? themeService = null)
    {
        _themeService = themeService;
        _themeService?.AttachToElement(this);
        InitializeComponent();
        TrayIconService.ApplyWindowIcon(this);
        _viewModel = viewModel;
        _libraryViewModel = libraryViewModel;

        DataContext = _viewModel;
        VinylDisc.DataContext = _viewModel;
        ChibiModel.DataContext = _viewModel;
        LibraryViewControl.DataContext = _libraryViewModel;
        TransitionMainView(_viewModel.IsLibraryViewOpen, animate: false);
        UpdateLyricDisplayMode(_viewModel.LyricDisplayMode, animate: false);
        UpdateVinylDisplayMode(_viewModel.VinylDisplayMode, animate: false);

        _savePositionDebounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(600)
        };
        _savePositionDebounce.Tick += (_, _) =>
        {
            _savePositionDebounce.Stop();
            PersistPositionRequested?.Invoke(this, EventArgs.Empty);
        };

        Loaded += (_, _) =>
        {
            WatchiM.Services.ShaderAccelerationService.Instance.RefreshDisplayRefreshRate(this);
            CaptureNormalPosition(triggerSave: false);
            RefreshDwmGlassState();
            DwmGlassHelper.ApplyTopmost(this, _viewModel.IsTopmost);
            UpdateLyrics3DGeometry();
            UpdateLyricsUltraTiltGeometry();
            UpdateLyricDisplayMode(_viewModel.LyricDisplayMode, animate: false);
            UpdateVinylDisplayMode(_viewModel.VinylDisplayMode, animate: false);
        };

        Deactivated += (_, _) =>
        {
            if (_viewModel.IsTopmost && IsVisible)
            {
                DwmGlassHelper.ApplyTopmost(this, true);
            }
        };

        IsVisibleChanged += (_, _) => SyncWindowIdleState();
        Closed += OnWindowClosed;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.MinimizeWindowRequested += OnMinimizeWindowRequested;
        _viewModel.ToggleMaximizeRequested += OnToggleMaximizeRequested;

        LibraryViewControl.DragWindowRequested += OnLibraryDragWindowRequested;
        LibraryViewControl.MinimizeRequested += OnMinimizeWindowRequested;
        LibraryViewControl.MaximizeRequested += OnToggleMaximizeRequested;
        LibraryViewControl.CloseRequested += OnLibraryCloseRequested;
    }

    private void OnMinimizeWindowRequested(object? sender, EventArgs e) => WindowState = WindowState.Minimized;
    private void OnToggleMaximizeRequested(object? sender, EventArgs e) => ToggleMaximize();
    private void OnLibraryDragWindowRequested(object? sender, EventArgs e) => SafeDragMove();
    private void OnLibraryCloseRequested(object? sender, EventArgs e) => _viewModel.ExitApplicationCommand.Execute(null);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _savePositionDebounce.Stop();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.MinimizeWindowRequested -= OnMinimizeWindowRequested;
        _viewModel.ToggleMaximizeRequested -= OnToggleMaximizeRequested;
        LibraryViewControl.DragWindowRequested -= OnLibraryDragWindowRequested;
        LibraryViewControl.MinimizeRequested -= OnMinimizeWindowRequested;
        LibraryViewControl.MaximizeRequested -= OnToggleMaximizeRequested;
        LibraryViewControl.CloseRequested -= OnLibraryCloseRequested;
        _themeService?.DetachFromElement(this);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (newDpi.DpiScaleX > 0)
        {
            _dpiScale = newDpi.DpiScaleX;
        }
        WatchiM.Services.ShaderAccelerationService.Instance.RefreshDisplayRefreshRate(this);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        SyncWindowIdleState();
    }

    private void SyncWindowIdleState()
    {
        bool isIdle = WindowState == WindowState.Minimized || !IsVisible;
        WatchiM.Services.ShaderAccelerationService.Instance.SetUiIdle(isIdle);
        _viewModel.SetUiIdle(isIdle);
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (e.Handled || e.IsRepeat || e.Key != Key.Escape)
            return;

        if (!_viewModel.IsLibraryViewOpen &&
            Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
            return;

        if (HandleNavigateBack())
        {
            e.Handled = true;
        }
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);

        if (e.Handled || e.ChangedButton != MouseButton.XButton1)
            return;

        if (HandleNavigateBack())
        {
            e.Handled = true;
        }
    }

    private bool HandleNavigateBack()
    {
        if (_viewModel.IsLibraryViewOpen)
        {
            return LibraryViewControl.TryNavigateBack();
        }

        _viewModel.MinimizeWindowCommand.Execute(null);
        return true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WatchiM.Services.ShaderAccelerationService.Instance.ApplyToWindow(this);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            // Enable WS_MINIMIZEBOX + WS_SYSMENU on borderless window so clicking the taskbar button
            // toggles between foreground restore and minimize/hide cleanly.
            long style = GetWindowLongPtr(source.Handle, GWL_STYLE).ToInt64();
            long desired = style | WS_MINIMIZEBOX | WS_SYSMENU;
            if (desired != style)
            {
                SetWindowLongPtr(source.Handle, GWL_STYLE, new IntPtr(desired));
            }
            source.AddHook(WndProc);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_GETMINMAXINFO:
                WmGetMinMaxInfo(hwnd, lParam);
                handled = true;
                break;

            case WM_ENTERSIZEMOVE:
                BeginResizeOrMoveThrottle();
                break;

            case WM_EXITSIZEMOVE:
                EndResizeOrMoveThrottle();
                break;
        }
        return IntPtr.Zero;
    }

    private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return;

        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
            return;

        WIN32_RECT rcWork = monitorInfo.rcWork;
        WIN32_RECT rcMonitor = monitorInfo.rcMonitor;

        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        mmi.ptMaxPosition.X = Math.Abs(rcWork.Left - rcMonitor.Left);
        mmi.ptMaxPosition.Y = Math.Abs(rcWork.Top - rcMonitor.Top);
        mmi.ptMaxSize.X = Math.Max(320, rcWork.Right - rcWork.Left);
        mmi.ptMaxSize.Y = Math.Max(240, rcWork.Bottom - rcWork.Top);
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    private void BeginResizeOrMoveThrottle()
    {
        if (_isInResizeOrMove)
            return;

        _isInResizeOrMove = true;
        _viewModel.SetTypographyScaleDeferred(true);
    }

    private void EndResizeOrMoveThrottle()
    {
        if (!_isInResizeOrMove)
            return;

        _isInResizeOrMove = false;
        _viewModel.SetTypographyScaleDeferred(false);
        WatchiM.Services.ShaderAccelerationService.Instance.RefreshDisplayRefreshRate(this);
        CaptureNormalPosition(triggerSave: true);
        if (_viewModel.IsLibraryViewOpen && IsLoaded)
        {
            RefreshDwmGlassState();
        }
    }

    public void InitializeSavedPosition(double left, double top)
    {
        SavedLeft = left;
        SavedTop = top;
    }

    private void CaptureNormalPosition(bool triggerSave)
    {
        if (_suppressPositionCapture)
            return;

        if (WindowState == WindowState.Normal && IsVisible && Left > -10000 && Top > -10000)
        {
            SavedLeft = Left;
            SavedTop = Top;
            _viewModel.UpdateWindowPosition(_viewModel.IsLibraryViewOpen, Left, Top);
            if (triggerSave)
            {
                _savePositionDebounce.Stop();
                _savePositionDebounce.Start();
            }
        }
    }

    public void AllowShutdownClose()
    {
        _allowClose = true;
    }

    private void ToggleMaximize()
    {
        if (_viewModel.IsLibraryViewOpen)
        {
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
                SizeToContent = SizeToContent.WidthAndHeight;
            }
            else
            {
                SizeToContent = SizeToContent.Manual;
                WindowState = WindowState.Maximized;
            }
            Dispatcher.BeginInvoke(RefreshDwmGlassState, DispatcherPriority.Loaded);
        }
        else
        {
            double oldWidth = ActualWidth;
            double oldHeight = ActualHeight;

            _viewModel.PlayerScale = Math.Abs(_viewModel.PlayerScale - 1.35) < 0.08 ? 1.0 : 1.35;

            Dispatcher.BeginInvoke(() =>
            {
                if (WindowState == WindowState.Normal && oldWidth > 0 && oldHeight > 0)
                {
                    Left -= (ActualWidth - oldWidth) * 0.5;
                    Top -= (ActualHeight - oldHeight) * 0.5;
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void RefreshDwmGlassState()
    {
        if (!IsLoaded)
            return;

        if (!_viewModel.IsLibraryViewOpen)
        {
            DwmGlassHelper.UpdateWindowGlass(this, enableGlass: false, marginDip: 0, cornerRadiusDip: 0);
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            DwmGlassHelper.UpdateWindowGlass(this, enableGlass: true, marginDip: 0, cornerRadiusDip: 0);
        }
        else
        {
            DwmGlassHelper.UpdateWindowGlass(this, enableGlass: true, marginDip: 0, cornerRadiusDip: 20);
        }
    }

    private async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.LyricChangeToken))
        {
            PlayLyricFloatAnimation();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsTopmost))
        {
            Topmost = _viewModel.IsTopmost;
            if (IsLoaded)
            {
                DwmGlassHelper.ApplyTopmost(this, _viewModel.IsTopmost);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.LyricDisplayMode))
        {
            bool shouldAnimate = IsLoaded && IsVisible && VinylPlayerRoot.Visibility == Visibility.Visible;
            UpdateLyricDisplayMode(_viewModel.LyricDisplayMode, animate: shouldAnimate);
        }
        else if (e.PropertyName == nameof(MainViewModel.Lyrics3DAngle))
        {
            ApplyLiveLyrics3DAngle();
        }
        else if (e.PropertyName == nameof(MainViewModel.LyricAreaFixedHeight))
        {
            if (_viewModel.IsPerspective3DLyricsMode)
                UpdateLyrics3DGeometry();
            else if (_viewModel.IsUltraTilt3DLyricsMode)
                UpdateLyricsUltraTiltGeometry();
        }
        else if (e.PropertyName == nameof(MainViewModel.VinylDisplayMode))
        {
            bool shouldAnimate = IsLoaded && IsVisible && VinylPlayerRoot.Visibility == Visibility.Visible;
            UpdateVinylDisplayMode(_viewModel.VinylDisplayMode, animate: shouldAnimate);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsLibraryViewOpen))
        {
            bool toLibrary = _viewModel.IsLibraryViewOpen;
            TransitionMainView(toLibrary, animate: IsLoaded && IsVisible);
            if (toLibrary)
            {
                await _libraryViewModel.OnFirstEntryIfNeededAsync();
            }
        }
    }

    private static KeySpline CreateFrozenSpline(double x1, double y1, double x2, double y2)
    {
        var spline = new KeySpline(x1, y1, x2, y2);
        spline.Freeze();
        return spline;
    }

    private void ApplyPreferredPositionForView(bool forLibrary)
    {
        double targetW = forLibrary ? _viewModel.LibraryWidth : 796.0 * _viewModel.PlayerScale;
        double targetH = forLibrary ? _viewModel.LibraryHeight : 316.0 * _viewModel.PlayerScale;
        (double targetLeft, double targetTop) = _viewModel.GetPreferredWindowPosition(forLibrary, targetW, targetH);

        _suppressPositionCapture = true;
        try
        {
            Left = targetLeft;
            Top = targetTop;
            SavedLeft = targetLeft;
            SavedTop = targetTop;
        }
        finally
        {
            _suppressPositionCapture = false;
        }
    }

    private static void ClearLayerAnimations(UIElement root, ScaleTransform scale, TranslateTransform translate)
    {
        root.BeginAnimation(OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void TransitionMainView(bool toLibrary, bool animate)
    {
        int version = ++_viewTransitionVersion;

        if (!animate)
        {
            ClearLayerAnimations(VinylPlayerRoot, VinylLayerScale, VinylLayerTranslate);
            ClearLayerAnimations(LibraryHost, LibraryLayerScale, LibraryLayerTranslate);

            if (toLibrary)
            {
                VinylPlayerRoot.Visibility = Visibility.Collapsed;
                VinylPlayerRoot.IsHitTestVisible = false;
                ApplyPreferredPositionForView(forLibrary: true);
                LibraryHost.Visibility = Visibility.Visible;
                LibraryHost.IsHitTestVisible = true;
                LibraryHost.Opacity = 1.0;
                LibraryLayerScale.ScaleX = 1.0;
                LibraryLayerScale.ScaleY = 1.0;
                LibraryLayerTranslate.Y = 0.0;
            }
            else
            {
                if (WindowState == WindowState.Maximized)
                {
                    WindowState = WindowState.Normal;
                    SizeToContent = SizeToContent.WidthAndHeight;
                }
                LibraryHost.Visibility = Visibility.Collapsed;
                LibraryHost.IsHitTestVisible = false;
                ApplyPreferredPositionForView(forLibrary: false);
                VinylPlayerRoot.Visibility = Visibility.Visible;
                VinylPlayerRoot.IsHitTestVisible = true;
                VinylPlayerRoot.Opacity = 1.0;
                VinylLayerScale.ScaleX = 1.0;
                VinylLayerScale.ScaleY = 1.0;
                VinylLayerTranslate.Y = 0.0;
            }

            if (IsLoaded)
            {
                _ = Dispatcher.BeginInvoke(RefreshDwmGlassState, DispatcherPriority.Loaded);
            }
            return;
        }

        var exitEase = new CubicEase { EasingMode = EasingMode.EaseIn };
        var enterFadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (toLibrary)
        {
            // Vinyl Player -> Music Library
            if (VinylPlayerRoot.Visibility != Visibility.Visible)
            {
                TransitionMainView(toLibrary: true, animate: false);
                return;
            }

            VinylPlayerRoot.IsHitTestVisible = false;
            TimeSpan outDur = TimeSpan.FromMilliseconds(85);
            VinylLayerScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, outDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
            VinylLayerScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, outDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
            VinylLayerTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6.0, outDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);

            var outFade = new DoubleAnimation(0.0, outDur) { EasingFunction = exitEase };
            outFade.Completed += (_, _) =>
            {
                if (version != _viewTransitionVersion)
                    return;

                ClearLayerAnimations(LibraryHost, LibraryLayerScale, LibraryLayerTranslate);
                LibraryHost.Opacity = 0.0;
                VinylPlayerRoot.Visibility = Visibility.Collapsed;
                LibraryHost.Visibility = Visibility.Visible;
                LibraryHost.IsHitTestVisible = true;
                UpdateLayout();
                ApplyPreferredPositionForView(forLibrary: true);
                RefreshDwmGlassState();

                // Start entrance synchronously after SizeToContent + move have settled while Opacity was 0.0
                TimeSpan inDur = TimeSpan.FromMilliseconds(260);
                BeginViewSplineFrom(LibraryLayerScale, ScaleTransform.ScaleXProperty, 0.94, 1.0, inDur);
                BeginViewSplineFrom(LibraryLayerScale, ScaleTransform.ScaleYProperty, 0.94, 1.0, inDur);
                BeginViewSplineFrom(LibraryLayerTranslate, TranslateTransform.YProperty, 14.0, 0.0, inDur);
                LibraryHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = enterFadeEase }, HandoffBehavior.SnapshotAndReplace);
            };
            VinylPlayerRoot.BeginAnimation(OpacityProperty, outFade, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            // Music Library (e.g. double-click song / Back) -> Vinyl Player
            if (LibraryHost.Visibility != Visibility.Visible)
            {
                TransitionMainView(toLibrary: false, animate: false);
                return;
            }

            LibraryHost.IsHitTestVisible = false;
            TimeSpan outDur = TimeSpan.FromMilliseconds(95);
            LibraryLayerScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, outDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
            LibraryLayerScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, outDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
            LibraryLayerTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, outDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);

            var outFade = new DoubleAnimation(0.0, outDur) { EasingFunction = exitEase };
            outFade.Completed += (_, _) =>
            {
                if (version != _viewTransitionVersion)
                    return;

                ClearLayerAnimations(VinylPlayerRoot, VinylLayerScale, VinylLayerTranslate);
                VinylPlayerRoot.Opacity = 0.0;
                LibraryHost.Visibility = Visibility.Collapsed;
                if (WindowState == WindowState.Maximized)
                {
                    WindowState = WindowState.Normal;
                    SizeToContent = SizeToContent.WidthAndHeight;
                }

                VinylPlayerRoot.Visibility = Visibility.Visible;
                VinylPlayerRoot.IsHitTestVisible = true;
                UpdateLayout();
                ApplyPreferredPositionForView(forLibrary: false);
                RefreshDwmGlassState();

                // Start entrance synchronously after SizeToContent + move have settled while Opacity was 0.0
                TimeSpan inDur = TimeSpan.FromMilliseconds(280);
                BeginViewSplineFrom(VinylLayerScale, ScaleTransform.ScaleXProperty, 0.91, 1.0, inDur);
                BeginViewSplineFrom(VinylLayerScale, ScaleTransform.ScaleYProperty, 0.91, 1.0, inDur);
                BeginViewSplineFrom(VinylLayerTranslate, TranslateTransform.YProperty, 14.0, 0.0, inDur);
                VinylPlayerRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = enterFadeEase }, HandoffBehavior.SnapshotAndReplace);
            };
            LibraryHost.BeginAnimation(OpacityProperty, outFade, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static void BeginViewSplineFrom(Animatable target, DependencyProperty property, double fromValue, double targetValue, TimeSpan duration)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(fromValue, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(targetValue, KeyTime.FromTimeSpan(duration), IosDecelSpline));
        WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(anim);
        target.BeginAnimation(property, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnLibraryHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewModel.IsLibraryMaximized = WindowState == WindowState.Maximized;
        if (_viewModel.IsLibraryMaximized)
        {
            _viewModel.MaximizedLibraryWidth = e.NewSize.Width;
            _viewModel.MaximizedLibraryHeight = e.NewSize.Height;
        }

        if (_viewModel.IsLibraryViewOpen && IsLoaded && !_isInResizeOrMove)
        {
            RefreshDwmGlassState();
        }
    }

    private void OnEdgeResizeStarted(object sender, DragStartedEventArgs e)
    {
        _resizeStartCursor = System.Windows.Forms.Control.MousePosition;
        _resizeStartLeft = Left;
        _resizeStartTop = Top;
        _resizeStartWidth = _viewModel.LibraryWidth;
        _resizeStartHeight = _viewModel.LibraryHeight;
        _lastResizeApplyTicks = 0;

        PresentationSource? source = PresentationSource.FromVisual(this);
        _dpiScale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        if (_dpiScale <= 0) _dpiScale = 1.0;

        BeginResizeOrMoveThrottle();
    }

    private void OnEdgeResizeDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb thumb || thumb.Tag is not string edge)
            return;

        // Throttle edge-drag layout recalculations to ~60Hz (16ms) instead of firing per raw mouse pixel
        long nowTicks = Stopwatch.GetTimestamp();
        if (_lastResizeApplyTicks != 0 &&
            (nowTicks - _lastResizeApplyTicks) * 1000.0 / Stopwatch.Frequency < 16.0)
        {
            return;
        }
        _lastResizeApplyTicks = nowTicks;

        ApplyEdgeResizeGeometry(edge);
    }

    private void OnEdgeResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is Thumb thumb && thumb.Tag is string edge)
        {
            // Flush exact final pointer position on release so resting geometry is 100% accurate
            ApplyEdgeResizeGeometry(edge);
        }
        EndResizeOrMoveThrottle();
    }

    private void ApplyEdgeResizeGeometry(string edge)
    {
        PresentationSource? source = PresentationSource.FromVisual(this);
        double liveDpi = source?.CompositionTarget?.TransformToDevice.M11 ?? _dpiScale;
        if (liveDpi > 0)
        {
            _dpiScale = liveDpi;
        }

        System.Drawing.Point current = System.Windows.Forms.Control.MousePosition;
        double dx = (current.X - _resizeStartCursor.X) / _dpiScale;
        double dy = (current.Y - _resizeStartCursor.Y) / _dpiScale;

        double newWidth = _resizeStartWidth;
        double newHeight = _resizeStartHeight;
        double newLeft = _resizeStartLeft;
        double newTop = _resizeStartTop;

        Rect workArea = SystemParameters.WorkArea;
        double minW = Math.Min(780.0, Math.Max(480.0, workArea.Width - 16.0));
        double maxW = Math.Max(minW, 1800.0);
        double minH = Math.Min(520.0, Math.Max(360.0, workArea.Height - 16.0));
        double maxH = Math.Max(minH, 1200.0);

        if (edge.Contains('R'))
        {
            newWidth = Math.Clamp(_resizeStartWidth + dx, minW, maxW);
        }
        else if (edge.Contains('L'))
        {
            newWidth = Math.Clamp(_resizeStartWidth - dx, minW, maxW);
            newLeft = _resizeStartLeft + (_resizeStartWidth - newWidth);
        }

        if (edge.Contains('B'))
        {
            newHeight = Math.Clamp(_resizeStartHeight + dy, minH, maxH);
        }
        else if (edge.Contains('T'))
        {
            newHeight = Math.Clamp(_resizeStartHeight - dy, minH, maxH);
            newTop = _resizeStartTop + (_resizeStartHeight - newHeight);
        }

        double roundedW = Math.Round(newWidth);
        double roundedH = Math.Round(newHeight);
        if (Math.Abs(_viewModel.LibraryWidth - roundedW) >= 1.0)
        {
            _viewModel.LibraryWidth = roundedW;
        }
        if (Math.Abs(_viewModel.LibraryHeight - roundedH) >= 1.0)
        {
            _viewModel.LibraryHeight = roundedH;
        }
        if (Math.Abs(Left - newLeft) >= 0.5)
        {
            Left = newLeft;
        }
        if (Math.Abs(Top - newTop) >= 0.5)
        {
            Top = newTop;
        }
    }

    private void OnLyrics3DViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateLyrics3DGeometry();
    }

    private void OnLyrics3DViewportIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (Lyrics3DViewport.IsVisible)
        {
            UpdateLyrics3DGeometry();
        }
    }

    private void OnLyricsUltraTiltViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateLyricsUltraTiltGeometry();
    }

    private void OnLyricsUltraTiltViewportIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (LyricsUltraTiltViewport.IsVisible)
        {
            UpdateLyricsUltraTiltGeometry();
        }
    }

    private void UpdateLyricsUltraTiltGeometry()
    {
        double w = LyricsUltraTiltViewport.ActualWidth > 0 ? LyricsUltraTiltViewport.ActualWidth : 492.0;
        double h = LyricsUltraTiltViewport.ActualHeight > 0 ? LyricsUltraTiltViewport.ActualHeight : _viewModel.LyricAreaFixedHeight;
        (MeshGeometry3D mesh, Point3D camPos) = Lyrics3DMeshHelper.BuildFlatGeometry(w, h);
        LyricsUltraTiltVisual3D.Geometry = mesh;
        LyricsUltraTiltCamera.Position = camPos;
    }

    private void UpdateLyrics3DGeometry()
    {
        double w = Lyrics3DViewport.ActualWidth > 0 ? Lyrics3DViewport.ActualWidth : 492.0;
        double h = Lyrics3DViewport.ActualHeight > 0 ? Lyrics3DViewport.ActualHeight : _viewModel.LyricAreaFixedHeight;
        (MeshGeometry3D mesh, Point3D camPos, Point3D hinge) = Lyrics3DMeshHelper.BuildGeometry(w, h);
        Lyrics3DVisual3D.Geometry = mesh;
        Lyrics3DCamera.Position = camPos;
        Lyrics3DHingeTransform.CenterX = hinge.X;
        Lyrics3DHingeTransform.CenterY = hinge.Y;
        Lyrics3DHingeTransform.CenterZ = hinge.Z;
    }

    private static DoubleAnimationUsingKeyFrames CreateSingleSplineAnimation(double targetValue, TimeSpan duration)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(targetValue, KeyTime.FromTimeSpan(duration), IosDecelSpline));
        WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(anim);
        return anim;
    }

    private static void BeginSplineTo(IAnimatable target, DependencyProperty property, double targetValue, TimeSpan duration)
    {
        target.BeginAnimation(property, CreateSingleSplineAnimation(targetValue, duration), HandoffBehavior.SnapshotAndReplace);
    }

    private int NextLyricSlotToken(UIElement slot)
    {
        int next = _lyricSlotTokens.TryGetValue(slot, out int current) ? current + 1 : 1;
        _lyricSlotTokens[slot] = next;
        return next;
    }

    private void UpdateLyricDisplayMode(LyricDisplayMode targetMode, bool animate)
    {
        LyricDisplayMode previousMode = _currentLyricMode;
        _currentLyricMode = targetMode;

        if (targetMode == LyricDisplayMode.Perspective3D)
        {
            UpdateLyrics3DGeometry();
        }
        else if (targetMode == LyricDisplayMode.UltraTilt3D)
        {
            UpdateLyricsUltraTiltGeometry();
        }

        if (!animate)
        {
            SnapLyricSlot(LyricsClassicSlot, LyricsClassicSlotScale, LyricsClassicSlotRotate, LyricsClassicSlotTranslate, targetMode == LyricDisplayMode.Classic);
            SnapLyricSlot(LyricsUltraTiltSlot, LyricsUltraTiltSlotScale, LyricsUltraTiltSlotRotate, LyricsUltraTiltSlotTranslate, targetMode == LyricDisplayMode.UltraTilt3D);
            SnapLyricSlot(Lyrics3DSlot, Lyrics3DSlotScale, null, Lyrics3DSlotTranslate, targetMode == LyricDisplayMode.Perspective3D);

            Lyrics3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
            Lyrics3DRotation.Angle = _viewModel.Lyrics3DAngle;
            return;
        }

        (double entryScale, double entryY, double entryRotate) = (previousMode, targetMode) switch
        {
            (LyricDisplayMode.Classic, LyricDisplayMode.UltraTilt3D) => (0.95, 6.0, 5.5),
            (LyricDisplayMode.UltraTilt3D, LyricDisplayMode.Classic) => (0.95, -6.0, -4.5),
            (LyricDisplayMode.Hidden, _) => (0.93, 12.0, targetMode == LyricDisplayMode.UltraTilt3D ? 3.5 : 0.0),
            _ => (0.95, 10.0, targetMode == LyricDisplayMode.UltraTilt3D ? 4.0 : 0.0)
        };

        (double exitScale, double exitY, double exitRotate) = (previousMode, targetMode) switch
        {
            (LyricDisplayMode.Classic, LyricDisplayMode.UltraTilt3D) => (0.96, -6.0, -4.5),
            (LyricDisplayMode.UltraTilt3D, LyricDisplayMode.Classic) => (0.96, 6.0, 5.0),
            (_, LyricDisplayMode.Hidden) => (0.93, 12.0, previousMode == LyricDisplayMode.UltraTilt3D ? -3.0 : 0.0),
            _ => (0.95, -8.0, previousMode == LyricDisplayMode.UltraTilt3D ? 3.5 : 0.0)
        };

        if (targetMode == LyricDisplayMode.Classic)
        {
            AnimateLyricSlotIn(LyricsClassicSlot, LyricsClassicSlotScale, LyricsClassicSlotRotate, LyricsClassicSlotTranslate, entryScale, entryY, entryRotate);
        }
        else
        {
            AnimateLyricSlotOut(LyricsClassicSlot, LyricsClassicSlotScale, LyricsClassicSlotRotate, LyricsClassicSlotTranslate, exitScale, exitY, exitRotate);
        }

        if (targetMode == LyricDisplayMode.UltraTilt3D)
        {
            AnimateLyricSlotIn(LyricsUltraTiltSlot, LyricsUltraTiltSlotScale, LyricsUltraTiltSlotRotate, LyricsUltraTiltSlotTranslate, entryScale, entryY, entryRotate);
        }
        else
        {
            AnimateLyricSlotOut(LyricsUltraTiltSlot, LyricsUltraTiltSlotScale, LyricsUltraTiltSlotRotate, LyricsUltraTiltSlotTranslate, exitScale, exitY, exitRotate);
        }

        if (targetMode == LyricDisplayMode.Perspective3D)
        {
            double targetAngle = _viewModel.Lyrics3DAngle;
            bool wasCollapsed = Lyrics3DSlot.Visibility != Visibility.Visible;
            AnimateLyricSlotIn(Lyrics3DSlot, Lyrics3DSlotScale, null, Lyrics3DSlotTranslate, entryScale, entryY, 0.0);
            if (wasCollapsed)
            {
                var angleAnim = new DoubleAnimationUsingKeyFrames();
                angleAnim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                angleAnim.KeyFrames.Add(new SplineDoubleKeyFrame(targetAngle, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520)), IosDecelSpline));
                WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(angleAnim);
                Lyrics3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, angleAnim, HandoffBehavior.SnapshotAndReplace);
            }
            else
            {
                BeginSplineTo(Lyrics3DRotation, AxisAngleRotation3D.AngleProperty, targetAngle, TimeSpan.FromMilliseconds(420));
            }
        }
        else
        {
            if (Lyrics3DSlot.Visibility == Visibility.Visible)
            {
                double currentAngle = _viewModel.Lyrics3DAngle;
                double exitAngle = Math.Sign(currentAngle) * Math.Min(Math.Abs(currentAngle), targetMode == LyricDisplayMode.Hidden ? 12.0 : 8.0);
                BeginSplineTo(Lyrics3DRotation, AxisAngleRotation3D.AngleProperty, exitAngle, TimeSpan.FromMilliseconds(220));
            }
            AnimateLyricSlotOut(Lyrics3DSlot, Lyrics3DSlotScale, null, Lyrics3DSlotTranslate, exitScale, exitY, 0.0,
                onCollapsed: () =>
                {
                    Lyrics3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
                    Lyrics3DRotation.Angle = _viewModel.Lyrics3DAngle;
                });
        }
    }

    private void ApplyLiveLyrics3DAngle()
    {
        if (_currentLyricMode != LyricDisplayMode.Perspective3D || Lyrics3DSlot.Visibility != Visibility.Visible)
            return;

        Lyrics3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
        Lyrics3DRotation.Angle = _viewModel.Lyrics3DAngle;
    }

    private void SnapLyricSlot(UIElement slot, ScaleTransform scale, RotateTransform? rotate, TranslateTransform translate, bool visible)
    {
        NextLyricSlotToken(slot);
        slot.BeginAnimation(OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        rotate?.BeginAnimation(RotateTransform.AngleProperty, null);

        slot.Opacity = visible ? 1.0 : 0.0;
        scale.ScaleX = 1.0;
        scale.ScaleY = 1.0;
        translate.Y = 0.0;
        if (rotate is not null)
        {
            rotate.Angle = 0.0;
        }
        slot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        slot.IsHitTestVisible = visible;
    }

    private void AnimateLyricSlotIn(
        UIElement slot,
        ScaleTransform scale,
        RotateTransform? rotate,
        TranslateTransform translate,
        double entryScale,
        double entryY,
        double entryRotate)
    {
        NextLyricSlotToken(slot);
        bool wasCollapsed = slot.Visibility != Visibility.Visible;

        if (wasCollapsed)
        {
            slot.BeginAnimation(OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            rotate?.BeginAnimation(RotateTransform.AngleProperty, null);

            slot.Opacity = 0.0;
            scale.ScaleX = entryScale;
            scale.ScaleY = entryScale;
            translate.Y = entryY;
            if (rotate is not null)
            {
                rotate.Angle = entryRotate;
            }
            slot.Visibility = Visibility.Visible;
        }

        slot.IsHitTestVisible = true;
        TimeSpan motionDur = TimeSpan.FromMilliseconds(360);
        BeginSplineTo(scale, ScaleTransform.ScaleXProperty, 1.0, motionDur);
        BeginSplineTo(scale, ScaleTransform.ScaleYProperty, 1.0, motionDur);
        BeginSplineTo(translate, TranslateTransform.YProperty, 0.0, motionDur);
        if (rotate is not null)
        {
            BeginSplineTo(rotate, RotateTransform.AngleProperty, 0.0, TimeSpan.FromMilliseconds(380));
        }

        var fadeIn = HighFpsAnimation(1.0, TimeSpan.FromMilliseconds(280),
            new CubicEase { EasingMode = EasingMode.EaseOut });
        slot.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>创建已按当前自适应帧率配置的 DoubleAnimation（歌词面板进出场等一次性动画用）。</summary>
    private static DoubleAnimation HighFpsAnimation(double to, TimeSpan duration, IEasingFunction? easing)
    {
        var anim = new DoubleAnimation(to, duration) { EasingFunction = easing };
        WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(anim);
        return anim;
    }

    private void AnimateLyricSlotOut(
        UIElement slot,
        ScaleTransform scale,
        RotateTransform? rotate,
        TranslateTransform translate,
        double exitScale,
        double exitY,
        double exitRotate,
        Action? onCollapsed = null)
    {
        if (slot.Visibility != Visibility.Visible)
            return;

        int token = NextLyricSlotToken(slot);
        slot.IsHitTestVisible = false;

        TimeSpan exitDur = TimeSpan.FromMilliseconds(200);
        var exitEase = new CubicEase { EasingMode = EasingMode.EaseIn };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, HighFpsAnimation(exitScale, exitDur, exitEase), HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, HighFpsAnimation(exitScale, exitDur, exitEase), HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(TranslateTransform.YProperty, HighFpsAnimation(exitY, exitDur, exitEase), HandoffBehavior.SnapshotAndReplace);
        if (rotate is not null)
        {
            rotate.BeginAnimation(RotateTransform.AngleProperty, HighFpsAnimation(exitRotate, exitDur, exitEase), HandoffBehavior.SnapshotAndReplace);
        }

        var fadeOut = HighFpsAnimation(0.0, exitDur, exitEase);
        fadeOut.Completed += (_, _) =>
        {
            if (!_lyricSlotTokens.TryGetValue(slot, out int current) || current != token)
                return;

            slot.BeginAnimation(OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            rotate?.BeginAnimation(RotateTransform.AngleProperty, null);

            slot.Opacity = 1.0;
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            translate.Y = 0.0;
            if (rotate is not null)
            {
                rotate.Angle = 0.0;
            }
            slot.Visibility = Visibility.Collapsed;
            onCollapsed?.Invoke();
        };
        slot.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
    }

    private void AttachVinylToHost(bool? to3D)
    {
        if (to3D == true)
        {
            if (Vinyl2DSlot.Child != null)
            {
                Vinyl2DSlot.Child = null;
            }
            Vinyl2DSlot.Visibility = Visibility.Collapsed;
            Vinyl2DSlot.IsHitTestVisible = false;
            Vinyl3DViewport.Visibility = Visibility.Visible;
            Vinyl3DViewport.IsHitTestVisible = true;
            if (!ReferenceEquals(Vinyl3DVisual3D.Visual, VinylDisc))
            {
                Vinyl3DVisual3D.Visual = VinylDisc;
            }
        }
        else if (to3D == false)
        {
            if (Vinyl3DVisual3D.Visual != null)
            {
                Vinyl3DVisual3D.Visual = null;
            }
            Vinyl3DViewport.Visibility = Visibility.Collapsed;
            Vinyl3DViewport.IsHitTestVisible = false;
            Vinyl2DSlot.Visibility = Visibility.Visible;
            Vinyl2DSlot.IsHitTestVisible = true;
            if (!ReferenceEquals(Vinyl2DSlot.Child, VinylDisc))
            {
                Vinyl2DSlot.Child = VinylDisc;
            }
        }
        else
        {
            if (Vinyl3DVisual3D.Visual != null)
            {
                Vinyl3DVisual3D.Visual = null;
            }
            if (Vinyl2DSlot.Child != null)
            {
                Vinyl2DSlot.Child = null;
            }
            Vinyl3DViewport.Visibility = Visibility.Collapsed;
            Vinyl3DViewport.IsHitTestVisible = false;
            Vinyl2DSlot.Visibility = Visibility.Collapsed;
            Vinyl2DSlot.IsHitTestVisible = false;
        }
    }

    private void ResetVinylSlotVisuals()
    {
        Vinyl2DSlot.BeginAnimation(OpacityProperty, null);
        Vinyl2DSlotScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        Vinyl2DSlotScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Vinyl3DViewport.BeginAnimation(OpacityProperty, null);

        Vinyl2DSlot.Opacity = 1.0;
        Vinyl2DSlotScale.ScaleX = 1.0;
        Vinyl2DSlotScale.ScaleY = 1.0;
        Vinyl3DViewport.Opacity = 1.0;
    }

    private void SnapChibiSlot(bool visible)
    {
        _chibiSlotToken++;
        ChibiSlot.BeginAnimation(OpacityProperty, null);
        ChibiSlotScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ChibiSlotScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ChibiSlotTranslate.BeginAnimation(TranslateTransform.YProperty, null);

        ChibiSlot.Opacity = visible ? 1.0 : 0.0;
        ChibiSlotScale.ScaleX = 1.0;
        ChibiSlotScale.ScaleY = 1.0;
        ChibiSlotTranslate.Y = 0.0;
        ChibiSlot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ChibiSlot.IsHitTestVisible = visible;
    }

    private void AnimateChibiSlotIn()
    {
        _chibiSlotToken++;
        bool wasCollapsed = ChibiSlot.Visibility != Visibility.Visible;
        if (wasCollapsed)
        {
            ChibiSlot.BeginAnimation(OpacityProperty, null);
            ChibiSlotScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ChibiSlotScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            ChibiSlotTranslate.BeginAnimation(TranslateTransform.YProperty, null);

            ChibiSlot.Opacity = 0.0;
            ChibiSlotScale.ScaleX = 0.84;
            ChibiSlotScale.ScaleY = 0.84;
            ChibiSlotTranslate.Y = 16.0;
            ChibiSlot.Visibility = Visibility.Visible;
        }

        ChibiSlot.IsHitTestVisible = true;
        BeginSplineTo(ChibiSlotScale, ScaleTransform.ScaleXProperty, 1.0, TimeSpan.FromMilliseconds(400));
        BeginSplineTo(ChibiSlotScale, ScaleTransform.ScaleYProperty, 1.0, TimeSpan.FromMilliseconds(400));
        BeginSplineTo(ChibiSlotTranslate, TranslateTransform.YProperty, 0.0, TimeSpan.FromMilliseconds(400));
        ChibiSlot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(300))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimateChibiSlotOut()
    {
        if (ChibiSlot.Visibility != Visibility.Visible)
            return;

        int token = ++_chibiSlotToken;
        ChibiSlot.IsHitTestVisible = false;

        TimeSpan exitDur = TimeSpan.FromMilliseconds(200);
        var exitEase = new CubicEase { EasingMode = EasingMode.EaseIn };

        ChibiSlotScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.84, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
        ChibiSlotScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.84, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
        ChibiSlotTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14.0, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);

        var fadeOut = new DoubleAnimation(0.0, exitDur) { EasingFunction = exitEase };
        fadeOut.Completed += (_, _) =>
        {
            if (token != _chibiSlotToken)
                return;
            SnapChibiSlot(visible: false);
        };
        ChibiSlot.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
    }

    private void UpdateVinylDisplayMode(VinylDisplayMode mode, bool animate)
    {
        const double targetVinylAngle = 30.0;
        int transitionId = ++_vinylTransitionToken;
        VinylDisplayMode previousMode = _currentVinylMode;
        _currentVinylMode = mode;

        if (mode == VinylDisplayMode.ChibiModel)
        {
            _ = ChibiModel.EnsureModelLoadedAsync();
        }
        else if (mode is VinylDisplayMode.Tilt3D or VinylDisplayMode.Pulse3D)
        {
            (MeshGeometry3D mesh, Point3D camPos) = Lyrics3DMeshHelper.BuildVinylGeometry(252.0);
            Vinyl3DVisual3D.Geometry = mesh;
            Vinyl3DCamera.Position = camPos;
        }

        if (!animate)
        {
            _vinylPulseToken++;
            VinylHost.BeginAnimation(OpacityProperty, null);
            VinylHostScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            VinylHostScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            VinylHostTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            LyricsColumnSettleTransform.BeginAnimation(TranslateTransform.XProperty, null);
            Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
            ResetVinylSlotVisuals();

            VinylHost.Opacity = 1.0;
            VinylHostScale.ScaleX = 1.0;
            VinylHostScale.ScaleY = 1.0;
            VinylHostTranslate.X = 0.0;
            LyricsColumnSettleTransform.X = 0.0;

            if (mode == VinylDisplayMode.Hidden)
            {
                StopVinyl3DPulse(animateToRest: false);
                AttachVinylToHost(to3D: null);
                SnapChibiSlot(visible: false);
                VinylHost.Visibility = Visibility.Collapsed;
                VinylHost.IsHitTestVisible = false;
                Vinyl3DRotation.Angle = 0.0;
                return;
            }

            VinylHost.Visibility = Visibility.Visible;
            VinylHost.IsHitTestVisible = true;

            if (mode == VinylDisplayMode.ChibiModel)
            {
                StopVinyl3DPulse(animateToRest: false);
                AttachVinylToHost(to3D: null);
                Vinyl3DRotation.Angle = 0.0;
                SnapChibiSlot(visible: true);
                return;
            }

            SnapChibiSlot(visible: false);

            if (mode is VinylDisplayMode.Tilt3D or VinylDisplayMode.Pulse3D)
            {
                AttachVinylToHost(to3D: true);
                Vinyl3DRotation.Angle = targetVinylAngle;
                if (mode == VinylDisplayMode.Pulse3D)
                {
                    StartVinyl3DPulse(smoothFromCurrent: false);
                }
                else
                {
                    StopVinyl3DPulse(animateToRest: false);
                }
            }
            else
            {
                StopVinyl3DPulse(animateToRest: false);
                AttachVinylToHost(to3D: false);
                Vinyl3DRotation.Angle = 0.0;
            }
            return;
        }

        if (mode == VinylDisplayMode.Hidden)
        {
            if (VinylHost.Visibility != Visibility.Visible)
            {
                UpdateVinylDisplayMode(VinylDisplayMode.Hidden, animate: false);
                return;
            }

            _vinylPulseToken++;
            VinylHost.IsHitTestVisible = false;

            TimeSpan exitDur = TimeSpan.FromMilliseconds(220);
            var exitEase = new CubicEase { EasingMode = EasingMode.EaseIn };

            VinylHostScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.78, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
            VinylHostScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.78, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
            VinylHostTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-18.0, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);

            if (Vinyl3DViewport.Visibility == Visibility.Visible)
            {
                Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, new DoubleAnimation(10.0, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
                Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, new DoubleAnimation(0.95, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
                Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, new DoubleAnimation(0.95, exitDur) { EasingFunction = exitEase }, HandoffBehavior.SnapshotAndReplace);
            }

            var fadeOut = new DoubleAnimation(0.0, exitDur) { EasingFunction = exitEase };
            fadeOut.Completed += (_, _) =>
            {
                if (transitionId != _vinylTransitionToken)
                    return;

                VinylHost.BeginAnimation(OpacityProperty, null);
                VinylHostScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                VinylHostScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                VinylHostTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
                ResetVinylSlotVisuals();
                StopVinyl3DPulse(animateToRest: false);

                AttachVinylToHost(to3D: null);
                SnapChibiSlot(visible: false);
                VinylHost.Visibility = Visibility.Collapsed;
                VinylHost.Opacity = 1.0;
                VinylHostScale.ScaleX = 1.0;
                VinylHostScale.ScaleY = 1.0;
                VinylHostTranslate.X = 0.0;
                Vinyl3DRotation.Angle = 0.0;

                // Gently settle the lyrics column inward after the vinyl column collapses.
                BeginViewSplineFrom(LyricsColumnSettleTransform, TranslateTransform.XProperty, 14.0, 0.0, TimeSpan.FromMilliseconds(260));
            };
            VinylHost.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        bool wasHostHidden = VinylHost.Visibility != Visibility.Visible;
        if (wasHostHidden)
        {
            ResetVinylSlotVisuals();
            VinylHost.BeginAnimation(OpacityProperty, null);
            VinylHostScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            VinylHostScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            VinylHostTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            VinylHost.Opacity = 0.0;
            VinylHostScale.ScaleX = 0.78;
            VinylHostScale.ScaleY = 0.78;
            VinylHostTranslate.X = -20.0;
            VinylHost.Visibility = Visibility.Visible;
            VinylHost.IsHitTestVisible = true;

            BeginSplineTo(VinylHostScale, ScaleTransform.ScaleXProperty, 1.0, TimeSpan.FromMilliseconds(380));
            BeginSplineTo(VinylHostScale, ScaleTransform.ScaleYProperty, 1.0, TimeSpan.FromMilliseconds(380));
            BeginSplineTo(VinylHostTranslate, TranslateTransform.XProperty, 0.0, TimeSpan.FromMilliseconds(380));
            VinylHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
            BeginViewSplineFrom(LyricsColumnSettleTransform, TranslateTransform.XProperty, -14.0, 0.0, TimeSpan.FromMilliseconds(340));
        }
        else
        {
            VinylHost.IsHitTestVisible = true;
            BeginSplineTo(VinylHostScale, ScaleTransform.ScaleXProperty, 1.0, TimeSpan.FromMilliseconds(280));
            BeginSplineTo(VinylHostScale, ScaleTransform.ScaleYProperty, 1.0, TimeSpan.FromMilliseconds(280));
            BeginSplineTo(VinylHostTranslate, TranslateTransform.XProperty, 0.0, TimeSpan.FromMilliseconds(280));
            VinylHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
        }

        if (mode == VinylDisplayMode.ChibiModel)
        {
            _vinylPulseToken++;
            if (wasHostHidden)
            {
                AttachVinylToHost(to3D: null);
                StopVinyl3DPulse(animateToRest: false);
                Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
                Vinyl3DRotation.Angle = 0.0;
                SnapChibiSlot(visible: true);
                return;
            }

            AnimateChibiSlotIn();
            TimeSpan outDur = TimeSpan.FromMilliseconds(200);
            var outEase = new CubicEase { EasingMode = EasingMode.EaseIn };

            if (Vinyl3DViewport.Visibility == Visibility.Visible)
            {
                Vinyl3DViewport.IsHitTestVisible = false;
                Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, new DoubleAnimation(8.0, outDur) { EasingFunction = outEase }, HandoffBehavior.SnapshotAndReplace);
                Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, new DoubleAnimation(0.84, outDur) { EasingFunction = outEase }, HandoffBehavior.SnapshotAndReplace);
                Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, new DoubleAnimation(0.84, outDur) { EasingFunction = outEase }, HandoffBehavior.SnapshotAndReplace);
                var fade3D = new DoubleAnimation(0.0, outDur) { EasingFunction = outEase };
                fade3D.Completed += (_, _) =>
                {
                    if (transitionId != _vinylTransitionToken || _currentVinylMode != VinylDisplayMode.ChibiModel)
                        return;
                    AttachVinylToHost(to3D: null);
                    ResetVinylSlotVisuals();
                    StopVinyl3DPulse(animateToRest: false);
                    Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
                    Vinyl3DRotation.Angle = 0.0;
                };
                Vinyl3DViewport.BeginAnimation(OpacityProperty, fade3D, HandoffBehavior.SnapshotAndReplace);
            }
            else if (Vinyl2DSlot.Visibility == Visibility.Visible)
            {
                Vinyl2DSlot.IsHitTestVisible = false;
                Vinyl2DSlotScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.84, outDur) { EasingFunction = outEase }, HandoffBehavior.SnapshotAndReplace);
                Vinyl2DSlotScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.84, outDur) { EasingFunction = outEase }, HandoffBehavior.SnapshotAndReplace);
                var fade2D = new DoubleAnimation(0.0, outDur) { EasingFunction = outEase };
                fade2D.Completed += (_, _) =>
                {
                    if (transitionId != _vinylTransitionToken || _currentVinylMode != VinylDisplayMode.ChibiModel)
                        return;
                    AttachVinylToHost(to3D: null);
                    ResetVinylSlotVisuals();
                };
                Vinyl2DSlot.BeginAnimation(OpacityProperty, fade2D, HandoffBehavior.SnapshotAndReplace);
            }
            return;
        }

        // Switching to a Vinyl mode (Classic / Tilt3D / Pulse3D)
        bool comingFromChibi = ChibiSlot.Visibility == Visibility.Visible && !wasHostHidden;
        if (wasHostHidden)
        {
            SnapChibiSlot(visible: false);
        }
        else
        {
            AnimateChibiSlotOut();
        }

        if (mode is VinylDisplayMode.Tilt3D or VinylDisplayMode.Pulse3D)
        {
            bool wasIn3D = Vinyl3DViewport.Visibility == Visibility.Visible && !wasHostHidden;
            AttachVinylToHost(to3D: true);

            if (comingFromChibi)
            {
                Vinyl3DViewport.Opacity = 0.0;
                Vinyl3DViewport.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
                Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, null);
                Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, null);
                Vinyl3DScaleTransform.ScaleX = 0.86;
                Vinyl3DScaleTransform.ScaleY = 0.86;
            }
            else
            {
                Vinyl3DViewport.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
            }

            if (wasIn3D)
            {
                BeginSplineTo(Vinyl3DRotation, AxisAngleRotation3D.AngleProperty, targetVinylAngle, TimeSpan.FromMilliseconds(380));
            }
            else
            {
                var angleAnim = new DoubleAnimationUsingKeyFrames();
                angleAnim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                angleAnim.KeyFrames.Add(new SplineDoubleKeyFrame(targetVinylAngle, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(480)), IosDecelSpline));
                Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, angleAnim, HandoffBehavior.SnapshotAndReplace);
                if (wasHostHidden)
                {
                    StopVinyl3DPulse(animateToRest: false);
                }
            }

            if (mode == VinylDisplayMode.Pulse3D)
            {
                StartVinyl3DPulse(smoothFromCurrent: true);
            }
            else
            {
                StopVinyl3DPulse(animateToRest: comingFromChibi || (wasIn3D && previousMode == VinylDisplayMode.Pulse3D));
            }
        }
        else
        {
            // Target is Classic (2D)
            _vinylPulseToken++;
            if (!wasHostHidden && Vinyl3DViewport.Visibility == Visibility.Visible)
            {
                Vinyl3DViewport.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
                StopVinyl3DPulse(animateToRest: true);
                var unwindAnim = CreateSingleSplineAnimation(0.0, TimeSpan.FromMilliseconds(380));
                unwindAnim.Completed += (_, _) =>
                {
                    if (transitionId != _vinylTransitionToken || _currentVinylMode != VinylDisplayMode.Classic)
                        return;

                    StopVinyl3DPulse(animateToRest: false);
                    Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
                    Vinyl3DRotation.Angle = 0.0;
                    AttachVinylToHost(to3D: false);
                    ResetVinylSlotVisuals();
                };
                Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, unwindAnim, HandoffBehavior.SnapshotAndReplace);
            }
            else
            {
                StopVinyl3DPulse(animateToRest: false);
                Vinyl3DRotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
                Vinyl3DRotation.Angle = 0.0;
                bool was2DCollapsed = Vinyl2DSlot.Visibility != Visibility.Visible;
                AttachVinylToHost(to3D: false);

                if (comingFromChibi && was2DCollapsed)
                {
                    Vinyl2DSlot.Opacity = 0.0;
                    Vinyl2DSlotScale.ScaleX = 0.84;
                    Vinyl2DSlotScale.ScaleY = 0.84;
                }
                BeginSplineTo(Vinyl2DSlotScale, ScaleTransform.ScaleXProperty, 1.0, TimeSpan.FromMilliseconds(380));
                BeginSplineTo(Vinyl2DSlotScale, ScaleTransform.ScaleYProperty, 1.0, TimeSpan.FromMilliseconds(380));
                Vinyl2DSlot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
            }
        }
    }

    private void StartVinyl3DPulse(bool smoothFromCurrent)
    {
        int pulseId = ++_vinylPulseToken;
        if (!smoothFromCurrent)
        {
            var loopAnim = new DoubleAnimation(0.90, 1.06, TimeSpan.FromSeconds(1.8))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(loopAnim);
            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, loopAnim, HandoffBehavior.SnapshotAndReplace);
            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, loopAnim, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        var introEase = new SineEase { EasingMode = EasingMode.EaseInOut };
        var introX = new DoubleAnimation(1.06, TimeSpan.FromMilliseconds(720)) { EasingFunction = introEase };
        var introY = new DoubleAnimation(1.06, TimeSpan.FromMilliseconds(720)) { EasingFunction = introEase };
        WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(introX);
        WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(introY);
        introX.Completed += (_, _) =>
        {
            if (pulseId != _vinylPulseToken || _currentVinylMode != VinylDisplayMode.Pulse3D)
                return;

            var loopAnim = new DoubleAnimation(1.06, 0.90, TimeSpan.FromSeconds(1.8))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            WatchiM.Services.ShaderAccelerationService.ConfigureTimeline(loopAnim);
            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, loopAnim, HandoffBehavior.SnapshotAndReplace);
            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, loopAnim, HandoffBehavior.SnapshotAndReplace);
        };
        Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, introX, HandoffBehavior.SnapshotAndReplace);
        Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, introY, HandoffBehavior.SnapshotAndReplace);
    }

    private void StopVinyl3DPulse(bool animateToRest)
    {
        int pulseId = ++_vinylPulseToken;
        if (!animateToRest)
        {
            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, null);
            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, null);
            Vinyl3DScaleTransform.ScaleX = 1.0;
            Vinyl3DScaleTransform.ScaleY = 1.0;
            return;
        }

        TimeSpan restDur = TimeSpan.FromMilliseconds(340);
        var settleX = CreateSingleSplineAnimation(1.0, restDur);
        var settleY = CreateSingleSplineAnimation(1.0, restDur);
        settleX.Completed += (_, _) =>
        {
            if (pulseId != _vinylPulseToken)
                return;

            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, null);
            Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, null);
            Vinyl3DScaleTransform.ScaleX = 1.0;
            Vinyl3DScaleTransform.ScaleY = 1.0;
        };
        Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleXProperty, settleX, HandoffBehavior.SnapshotAndReplace);
        Vinyl3DScaleTransform.BeginAnimation(ScaleTransform3D.ScaleYProperty, settleY, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnPlayerSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && WindowDragHelper.CanDragFromSource(e.OriginalSource))
        {
            SafeDragMove();
        }
    }

    private void PlayLyricFloatAnimation()
    {
        int desiredFps = WatchiM.Services.ShaderAccelerationService.Instance.DesiredAnimationFrameRate;
        if (_viewModel.IsPerspective3DLyricsMode)
        {
            (DoubleAnimation slide, DoubleAnimation fade) = _lyricFloat3DSlot.GetOrCreate(desiredFps);
            Lyrics3DFloatTransform.BeginAnimation(TranslateTransform.YProperty, slide);
            Lyrics3DPanel.BeginAnimation(OpacityProperty, fade);
        }
        else if (_viewModel.IsUltraTilt3DLyricsMode)
        {
            (DoubleAnimation slide, DoubleAnimation fade) = _lyricFloatUltraSlot.GetOrCreate(desiredFps);
            LyricsUltraTiltFloatTransform.BeginAnimation(TranslateTransform.YProperty, slide);
            LyricsUltraTiltPanel.BeginAnimation(OpacityProperty, fade);
        }
        else if (_viewModel.IsClassicLyricsMode)
        {
            (DoubleAnimation slide, DoubleAnimation fade) = _lyricFloatClassicSlot.GetOrCreate(desiredFps);
            LyricsFloatTransform.BeginAnimation(TranslateTransform.YProperty, slide);
            LyricsPanel.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void OnVinylDragMoveRequested(object? sender, EventArgs e)
    {
        SafeDragMove();
    }

    private void OnVinylAlbumCoverClicked(object? sender, EventArgs e)
    {
        _viewModel.OpenMusicLibraryCommand.Execute(null);
    }

    private void OnChibiModelLoadFailed(object? sender, string message)
    {
        _viewModel.ShowTransientNotification(message);
    }

    private void OnVinylMouseWheel(object sender, MouseWheelEventArgs e)
    {
        WatchiM.Services.ShaderAccelerationService.Instance.NotifyUserInteraction(800);
        int deltaNotch = e.Delta > 0 ? 1 : (e.Delta < 0 ? -1 : 0);
        if (deltaNotch == 0)
            return;

        _pendingWheelNotches += deltaNotch;
        e.Handled = true;

        if (_wheelScaleQueued)
            return;

        _wheelScaleQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _wheelScaleQueued = false;
            int notches = _pendingWheelNotches;
            _pendingWheelNotches = 0;
            if (notches == 0)
                return;

            double oldWidth = ActualWidth;
            double oldHeight = ActualHeight;
            _viewModel.AdjustPlayerScale(notches * 0.05);

            Dispatcher.BeginInvoke(() =>
            {
                if (WindowState == WindowState.Normal && oldWidth > 0 && oldHeight > 0)
                {
                    Left -= (ActualWidth - oldWidth) * 0.5;
                    Top -= (ActualHeight - oldHeight) * 0.5;
                }
            }, DispatcherPriority.Loaded);
        }, DispatcherPriority.Render);
    }

    private void SafeDragMove()
    {
        WatchiM.Services.ShaderAccelerationService.Instance.NotifyUserInteraction(900);
        WindowDragHelper.SafeDragMove(this);
    }

    private void OnPlayerAreaMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateReveal(CaptionButtonsBar, reveal: true, durationMs: 180);
    }

    private void OnPlayerAreaMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateReveal(CaptionButtonsBar, reveal: false, durationMs: 260);
    }

    private bool _forceShowControls;

    public Rect? GetControlButtonsBoundsInDip()
    {
        try
        {
            if (!IsLoaded || !IsVisible || ControlHotZone.ActualWidth < 1 || ControlHotZone.ActualHeight < 1)
                return null;

            PresentationSource? source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null)
                return null;

            System.Windows.Point topLeftScreen = ControlHotZone.PointToScreen(new System.Windows.Point(0, 0));
            System.Windows.Point bottomRightScreen = ControlHotZone.PointToScreen(new System.Windows.Point(ControlHotZone.ActualWidth, ControlHotZone.ActualHeight));
            Matrix fromDevice = source.CompositionTarget.TransformFromDevice;
            System.Windows.Point tl = fromDevice.Transform(topLeftScreen);
            System.Windows.Point br = fromDevice.Transform(bottomRightScreen);
            return new Rect(tl, br);
        }
        catch
        {
            return null;
        }
    }

    public Rect? GetVinylBoundsInDip()
    {
        try
        {
            if (!IsLoaded || !IsVisible || VinylHost.ActualWidth < 1 || VinylHost.ActualHeight < 1)
                return null;

            PresentationSource? source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null)
                return null;

            System.Windows.Point topLeftScreen = VinylHost.PointToScreen(new System.Windows.Point(0, 0));
            System.Windows.Point bottomRightScreen = VinylHost.PointToScreen(new System.Windows.Point(VinylHost.ActualWidth, VinylHost.ActualHeight));
            Matrix fromDevice = source.CompositionTarget.TransformFromDevice;
            System.Windows.Point tl = fromDevice.Transform(topLeftScreen);
            System.Windows.Point br = fromDevice.Transform(bottomRightScreen);
            return new Rect(tl, br);
        }
        catch
        {
            return null;
        }
    }

    public void SetForceShowControls(bool show)
    {
        if (_forceShowControls == show)
            return;

        _forceShowControls = show;
        if (show)
        {
            AnimateReveal(ControlButtonsPanel, reveal: true, durationMs: 180);
        }
        else if (!ControlHotZone.IsMouseOver && !_viewModel.IsVolumePopupOpen && !_isDraggingProgress)
        {
            AnimateReveal(ControlButtonsPanel, reveal: false, durationMs: 260);
        }
    }

    private void OnControlZoneMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateReveal(ControlButtonsPanel, reveal: true, durationMs: 180);
    }

    private void OnControlZoneMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_forceShowControls || _viewModel.IsVolumePopupOpen || _isDraggingProgress)
            return;

        AnimateReveal(ControlButtonsPanel, reveal: false, durationMs: 260);
    }

    private void OnVolumePopupClosed(object? sender, EventArgs e)
    {
        if (!_forceShowControls && !ControlHotZone.IsMouseOver)
        {
            AnimateReveal(ControlButtonsPanel, reveal: false, durationMs: 260);
        }
    }

    private void AnimateReveal(UIElement target, bool reveal, int durationMs)
    {
        if (!_revealAnimSlots.TryGetValue(target, out RevealAnimSlot? slot))
        {
            slot = new RevealAnimSlot();
            _revealAnimSlots[target] = slot;
        }

        target.IsHitTestVisible = reveal;
        DoubleAnimation anim = slot.GetOrCreate(
            reveal,
            durationMs,
            WatchiM.Services.ShaderAccelerationService.Instance.DesiredAnimationFrameRate);
        target.BeginAnimation(OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnProgressMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingProgress = true;
        _viewModel.BeginScrub();
        ProgressScrubBar.CaptureMouse();
        UpdateProgressFromMouse(e.GetPosition(ProgressScrubBar));
        e.Handled = true;
    }

    private void OnProgressMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDraggingProgress && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateProgressFromMouse(e.GetPosition(ProgressScrubBar));
        }
    }

    private void OnProgressMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingProgress)
        {
            UpdateProgressFromMouse(e.GetPosition(ProgressScrubBar));
            e.Handled = true;
            CompleteProgressScrub();
        }
    }

    private void OnProgressLostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDraggingProgress)
        {
            CompleteProgressScrub();
        }
    }

    private void UpdateProgressFromMouse(System.Windows.Point pt)
    {
        double w = ProgressScrubBar.ActualWidth;
        if (w <= 0)
            return;

        double ratio = Math.Clamp(pt.X / w, 0.0, 1.0);
        double maxSec = Math.Max(_viewModel.DurationSeconds, ProgressSlider.Maximum);
        _scrubTargetSeconds = ratio * maxSec;
        _viewModel.UpdateScrubPreview(_scrubTargetSeconds);
    }

    private void CompleteProgressScrub()
    {
        if (!_isDraggingProgress)
            return;

        _isDraggingProgress = false;
        if (ProgressScrubBar.IsMouseCaptured)
        {
            ProgressScrubBar.ReleaseMouseCapture();
        }
        _viewModel.EndScrub(_scrubTargetSeconds);

        if (!ControlHotZone.IsMouseOver && !_viewModel.IsVolumePopupOpen)
        {
            AnimateReveal(ControlButtonsPanel, reveal: false, durationMs: 260);
        }
    }

    private void OnPrev2LyricClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.Prev2Lyric is LyricLine line)
        {
            _viewModel.JumpToLyricCommand.Execute(line);
        }
    }

    private void OnPreviousLyricClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.PreviousLyric is LyricLine line)
        {
            _viewModel.JumpToLyricCommand.Execute(line);
        }
    }

    private void OnCurrentLyricClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.CurrentLyric is LyricLine line)
        {
            _viewModel.JumpToLyricCommand.Execute(line);
        }
    }

    private void OnNextLyricClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.NextLyric is LyricLine line)
        {
            _viewModel.JumpToLyricCommand.Execute(line);
        }
    }

    private void OnNext2LyricClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.Next2Lyric is LyricLine line)
        {
            _viewModel.JumpToLyricCommand.Execute(line);
        }
    }

    private void OnWindowDragEnter(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            _viewModel.ImportAndPlayPaths(paths, autoPlay: true);
        }
    }

    private void OnWindowLocationChanged(object? sender, EventArgs e)
    {
        CaptureNormalPosition(triggerSave: IsLoaded);
        HostLocationOrSizeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
            return;

        e.Cancel = true;
        try
        {
            _viewModel.ExitApplicationCommand.Execute(null);
        }
        catch
        {
            _allowClose = true;
            e.Cancel = false;
            return;
        }

        if (!_closingFallbackQueued)
        {
            _closingFallbackQueued = true;
            _ = Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(1500);
                if (!_allowClose && IsLoaded)
                {
                    Trace.WriteLine("[MainWindow] Exit command timeout; forcing shutdown close.");
                    _allowClose = true;
                    Close();
                }
            });
        }
    }
}
