using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using WatchiM.Models;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace WatchiM.Views;

/// <summary>
/// Minimalist glowing vinyl disc control with physics-driven rotation and dual-layer cover crossfade.
/// </summary>
public partial class VinylDiscControl : UserControl
{
    public event EventHandler? DragMoveRequested;
    public event EventHandler? AlbumCoverClicked;

    private Point _pressPoint;
    private bool _pressedOnCover;
    private bool _dragInitiated;
    private bool _isPointerDown;
    public static readonly DependencyProperty IsSpinningProperty =
        DependencyProperty.Register(
            nameof(IsSpinning),
            typeof(bool),
            typeof(VinylDiscControl),
            new PropertyMetadata(false, OnSpinningChanged));

    public static readonly DependencyProperty SecondsPerRevolutionProperty =
        DependencyProperty.Register(
            nameof(SecondsPerRevolution),
            typeof(double),
            typeof(VinylDiscControl),
            new PropertyMetadata(8.0));

    public static readonly DependencyProperty CoverImageProperty =
        DependencyProperty.Register(
            nameof(CoverImage),
            typeof(ImageSource),
            typeof(VinylDiscControl),
            new PropertyMetadata(null, OnCoverImageChanged));

    public static readonly DependencyProperty SpindleModeProperty =
        DependencyProperty.Register(
            nameof(SpindleMode),
            typeof(VinylSpindleMode),
            typeof(VinylDiscControl),
            new PropertyMetadata(VinylSpindleMode.FrostedCap, OnSpindleSettingsChanged));

    public static readonly DependencyProperty IsSmartAvoidanceEnabledProperty =
        DependencyProperty.Register(
            nameof(IsSmartAvoidanceEnabled),
            typeof(bool),
            typeof(VinylDiscControl),
            new PropertyMetadata(true, OnSpindleSettingsChanged));

    private bool _isRenderingHooked;
    private Window? _hostWindow;
    private bool _isHostMinimized;
    private long _lastTimestamp;
    private long _lastDrawnTimestamp;
    private double _accumulatedDt;
    private double _currentVelocityDegPerSec;
    private double _currentAngle;
    private bool _isLayerAActive;
    private bool _isCenterComplex;
    private sealed class CoverMetricsResult
    {
        public bool IsCenterComplex { get; init; }
        public bool IsOverallDark { get; init; }
    }

    private static readonly ConditionalWeakTable<ImageSource, CoverMetricsResult> CoverMetricsCache = new();

    private int _crossfadeGeneration;
    private int _coverAnalysisGen;
    private bool _analyzedCoverDark;

    public bool IsSpinning
    {
        get => (bool)GetValue(IsSpinningProperty);
        set => SetValue(IsSpinningProperty, value);
    }

    public double SecondsPerRevolution
    {
        get => (double)GetValue(SecondsPerRevolutionProperty);
        set => SetValue(SecondsPerRevolutionProperty, value);
    }

    public ImageSource? CoverImage
    {
        get => (ImageSource?)GetValue(CoverImageProperty);
        set => SetValue(CoverImageProperty, value);
    }

    public VinylSpindleMode SpindleMode
    {
        get => (VinylSpindleMode)GetValue(SpindleModeProperty);
        set => SetValue(SpindleModeProperty, value);
    }

    public bool IsSmartAvoidanceEnabled
    {
        get => (bool)GetValue(IsSmartAvoidanceEnabledProperty);
        set => SetValue(IsSmartAvoidanceEnabledProperty, value);
    }

    public VinylDiscControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        PreviewMouseLeftButtonDown += OnDiscMouseDown;
        PreviewMouseMove += OnDiscMouseMove;
        PreviewMouseLeftButtonUp += OnDiscMouseUp;
    }

    private void OnDiscMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pressPoint = e.GetPosition(this);
        _pressedOnCover = IsPointInsideAlbumCover(_pressPoint);
        _dragInitiated = false;
        _isPointerDown = true;
    }

    private void OnDiscMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPointerDown || _dragInitiated || e.LeftButton != MouseButtonState.Pressed)
            return;

        Point current = e.GetPosition(this);
        if (Math.Abs(current.X - _pressPoint.X) > 4.0 || Math.Abs(current.Y - _pressPoint.Y) > 4.0)
        {
            _dragInitiated = true;
            _isPointerDown = false;
            DragMoveRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnDiscMouseUp(object sender, MouseButtonEventArgs e)
    {
        bool shouldTriggerClick = _isPointerDown && !_dragInitiated && _pressedOnCover;
        _isPointerDown = false;
        _dragInitiated = false;

        if (shouldTriggerClick)
        {
            AlbumCoverClicked?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private bool IsPointInsideAlbumCover(Point pt)
    {
        double dx = pt.X - (Width * 0.5);
        double dy = pt.Y - (Height * 0.5);
        return (dx * dx + dy * dy) <= (74.0 * 74.0);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindow();
        UpdateBitmapCacheScaleForDpi(VisualTreeHelper.GetDpi(this).DpiScaleX);
        BuildVinylGrooves();
        UpdateSpindleAppearance();
        if (IsVisible && !_isHostMinimized && (IsSpinning || _currentVelocityDegPerSec > 0.05))
        {
            StartRenderLoop();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateBitmapCacheScaleForDpi(newDpi.DpiScaleX);
    }

    private void UpdateBitmapCacheScaleForDpi(double dpiScale)
    {
        double safeDpi = double.IsFinite(dpiScale) && dpiScale > 0.5 ? dpiScale : 1.0;
        double shadowScale;
        double grooveScale;
        if (safeDpi <= 1.25)
        {
            shadowScale = 1.0;
            grooveScale = 1.15;
        }
        else if (safeDpi <= 1.65)
        {
            shadowScale = 1.15;
            grooveScale = 1.4;
        }
        else
        {
            shadowScale = 1.35;
            grooveScale = 2.0;
        }

        ShadowBitmapCache.RenderAtScale = shadowScale;
        GroovesBitmapCache.RenderAtScale = grooveScale;
        HighlightBitmapCache.RenderAtScale = grooveScale;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHostWindow();
        StopRenderLoop();
    }

    private void AttachHostWindow()
    {
        Window? owner = Window.GetWindow(this);
        if (ReferenceEquals(owner, _hostWindow))
            return;

        DetachHostWindow();
        _hostWindow = owner;
        if (_hostWindow != null)
        {
            _isHostMinimized = _hostWindow.WindowState == WindowState.Minimized || !_hostWindow.IsVisible;
            _hostWindow.StateChanged += OnHostWindowStateChanged;
            _hostWindow.IsVisibleChanged += OnHostWindowIsVisibleChanged;
        }
    }

    private void DetachHostWindow()
    {
        if (_hostWindow != null)
        {
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
            _hostWindow.IsVisibleChanged -= OnHostWindowIsVisibleChanged;
            _hostWindow = null;
        }
        _isHostMinimized = false;
    }

    private void OnHostWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        => SyncHostVisibilityState();

    private void OnHostWindowStateChanged(object? sender, EventArgs e)
        => SyncHostVisibilityState();

    private void SyncHostVisibilityState()
    {
        if (_hostWindow == null)
            return;

        _isHostMinimized = _hostWindow.WindowState == WindowState.Minimized || !_hostWindow.IsVisible;
        if (_isHostMinimized)
        {
            StopRenderLoop();
        }
        else if (IsLoaded && IsVisible && (IsSpinning || _currentVelocityDegPerSec > 0.05))
        {
            StartRenderLoop();
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            AttachHostWindow();
            if (IsLoaded && !_isHostMinimized && (IsSpinning || _currentVelocityDegPerSec > 0.05))
            {
                StartRenderLoop();
            }
        }
        else
        {
            StopRenderLoop();
        }
    }

    private void BuildVinylGrooves()
    {
        if (GroovesCanvas.Children.Count > 0)
            return;

        const double center = 107.0;
        var grooveLight = new SolidColorBrush(Color.FromArgb(26, 200, 222, 255));
        var grooveDark = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0));
        grooveLight.Freeze();
        grooveDark.Freeze();

        // Concentric vinyl micro-grooves between radius 76.5 and 103.5 around the enlarged 148px cover.
        for (double r = 76.5; r <= 103.5; r += 2.0)
        {
            Brush stroke = ((int)(r * 10) % 2 == 0) ? grooveLight : grooveDark;
            var ring = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = stroke,
                StrokeThickness = 0.65,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, center - r);
            Canvas.SetTop(ring, center - r);
            GroovesCanvas.Children.Add(ring);
        }
    }

    private static void OnSpinningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VinylDiscControl control)
        {
            control.StartRenderLoop();
        }
    }

    private static void OnCoverImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VinylDiscControl control)
        {
            var newCover = e.NewValue as ImageSource;
            control.AnalyzeCoverMetricsAsync(newCover);
            control.CrossfadeCover(newCover);
        }
    }

    private void AnalyzeCoverMetricsAsync(ImageSource? source)
    {
        int gen = ++_coverAnalysisGen;

        if (source == null)
        {
            _analyzedCoverDark = false;
            _isCenterComplex = false;
            UpdateDarkCoverLiftRing();
            UpdateSpindleAppearance();
            return;
        }

        if (CoverMetricsCache.TryGetValue(source, out CoverMetricsResult? cached))
        {
            _isCenterComplex = cached.IsCenterComplex;
            _analyzedCoverDark = cached.IsOverallDark;
            UpdateDarkCoverLiftRing();
            UpdateSpindleAppearance();
            return;
        }

        if (!source.IsFrozen)
        {
            (bool complex, bool dark) = ComputeCoverMetrics(source);
            CoverMetricsCache.AddOrUpdate(source, new CoverMetricsResult { IsCenterComplex = complex, IsOverallDark = dark });
            _isCenterComplex = complex;
            _analyzedCoverDark = dark;
            UpdateDarkCoverLiftRing();
            UpdateSpindleAppearance();
            return;
        }

        _ = Task.Run(() => ComputeCoverMetrics(source)).ContinueWith(
            task =>
            {
                (bool complex, bool dark) = task.Status == TaskStatus.RanToCompletion ? task.Result : (false, false);
                var result = new CoverMetricsResult { IsCenterComplex = complex, IsOverallDark = dark };
                CoverMetricsCache.AddOrUpdate(source, result);

                Dispatcher.BeginInvoke(() =>
                {
                    if (gen != _coverAnalysisGen || !ReferenceEquals(CoverImage, source))
                        return;

                    _isCenterComplex = result.IsCenterComplex;
                    _analyzedCoverDark = result.IsOverallDark;
                    UpdateDarkCoverLiftRing();
                    UpdateSpindleAppearance();
                }, System.Windows.Threading.DispatcherPriority.Background);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void OnSpindleSettingsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VinylDiscControl control)
        {
            control.UpdateSpindleAppearance();
        }
    }

    private static readonly CubicEase SpindleEase = CreateFrozenEase();

    private static CubicEase CreateFrozenEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private void UpdateSpindleAppearance()
    {
        if (SpindleMode == VinylSpindleMode.Hidden)
        {
            SpindleRoot.Visibility = Visibility.Collapsed;
            return;
        }

        SpindleRoot.Visibility = Visibility.Visible;
        bool isFrosted = SpindleMode == VinylSpindleMode.FrostedCap;
        FrostedCapVisual.Visibility = isFrosted ? Visibility.Visible : Visibility.Collapsed;
        SubtleHoleVisual.Visibility = isFrosted ? Visibility.Collapsed : Visibility.Visible;

        bool applyAvoidance = IsSmartAvoidanceEnabled && _isCenterComplex;
        // Shrink slightly and hollow out the opaque interior so the center hole remains clearly visible
        // as a delicate translucent ring while letting complex cover details show through underneath.
        double targetScale = applyAvoidance ? 0.80 : 1.0;
        double targetOpacity = applyAvoidance ? 0.78 : 1.0;
        double veilOpacity = applyAvoidance ? 0.36 : 0.0;
        double coreOpacity = applyAvoidance ? 0.24 : 1.0;
        double shadowOpacity = applyAvoidance ? 0.28 : 1.0;
        double noteOpacity = applyAvoidance ? 0.28 : 0.68;
        double subtleCoreOpacity = applyAvoidance ? 0.38 : 1.0;

        TimeSpan dur = TimeSpan.FromMilliseconds(220);
        void FadeOpacity(UIElement target, double to)
            => target.BeginAnimation(OpacityProperty, new DoubleAnimation(to, dur) { EasingFunction = SpindleEase });

        SpindleAvoidanceScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SpindleEase });
        SpindleAvoidanceScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SpindleEase });
        FadeOpacity(SpindleRoot, targetOpacity);
        FadeOpacity(SpindleAvoidanceVeil, veilOpacity);

        if (isFrosted)
        {
            FadeOpacity(FrostedCapCore, coreOpacity);
            FadeOpacity(FrostedCapShadow, shadowOpacity);
            FadeOpacity(FrostedCapNote, noteOpacity);
        }
        else
        {
            FadeOpacity(SubtleHoleCore, subtleCoreOpacity);
        }
    }

    /// <summary>
    /// Downscales the album art once onto a tiny <= 96px proxy bitmap to detect center detail
    /// and overall darkness without multi-megabyte UI-thread buffer copies.
    /// </summary>
    private static (bool IsCenterComplex, bool IsOverallDark) ComputeCoverMetrics(ImageSource? source)
    {
        if (source is not BitmapSource bmp || bmp.PixelWidth < 16 || bmp.PixelHeight < 16)
            return (false, false);

        try
        {
            const double sampleMaxDim = 96.0;
            double maxDim = Math.Max(bmp.PixelWidth, bmp.PixelHeight);
            BitmapSource sampled = maxDim > sampleMaxDim
                ? new TransformedBitmap(bmp, new ScaleTransform(sampleMaxDim / maxDim, sampleMaxDim / maxDim))
                : bmp;

            BitmapSource bgra = sampled.Format == PixelFormats.Bgra32
                ? sampled
                : new FormatConvertedBitmap(sampled, PixelFormats.Bgra32, null, 0);

            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w <= 0 || h <= 0)
                return (false, false);

            int stride = w * 4;
            int neededBytes = stride * h;
            byte[] pixels = ArrayPool<byte>.Shared.Rent(neededBytes);
            try
            {
                bgra.CopyPixels(pixels, stride, 0);

                // Overall cover luminance across coarse grid.
                double allLumSum = 0;
                int allCount = 0;
                int stepAllX = Math.Max(1, w / 16);
                int stepAllY = Math.Max(1, h / 16);
                for (int y = 0; y < h; y += stepAllY)
                {
                    int rowBase = y * stride;
                    for (int x = 0; x < w; x += stepAllX)
                    {
                        int idx = rowBase + x * 4;
                        allLumSum += 0.114 * pixels[idx] + 0.587 * pixels[idx + 1] + 0.299 * pixels[idx + 2];
                        allCount++;
                    }
                }
                bool isDark = allCount > 0 && (allLumSum / allCount) < 62.0;

                // Narrow center sampling window (43%-57%, ~14% span) tightly matching the spindle region.
                int x0 = Math.Max(0, (int)(w * 0.43));
                int x1 = Math.Min(w - 1, (int)(w * 0.57));
                int y0 = Math.Max(0, (int)(h * 0.43));
                int y1 = Math.Min(h - 1, (int)(h * 0.57));

                double lumSum = 0;
                double lumSqSum = 0;
                double colorGradSum = 0;
                int count = 0;
                int gradCount = 0;
                int edgeSamples = 0;

                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        int idx = y * stride + x * 4;
                        byte b = pixels[idx];
                        byte g = pixels[idx + 1];
                        byte r = pixels[idx + 2];
                        double lum = 0.114 * b + 0.587 * g + 0.299 * r;
                        lumSum += lum;
                        lumSqSum += lum * lum;
                        count++;

                        bool CheckNeighbor(int nIdx)
                        {
                            byte nb = pixels[nIdx];
                            byte ng = pixels[nIdx + 1];
                            byte nr = pixels[nIdx + 2];
                            double nLum = 0.114 * nb + 0.587 * ng + 0.299 * nr;
                            double maxCh = Math.Max(Math.Abs(b - nb), Math.Max(Math.Abs(g - ng), Math.Abs(r - nr)));
                            double avgCh = (Math.Abs(b - nb) + Math.Abs(g - ng) + Math.Abs(r - nr)) / 3.0;
                            colorGradSum += avgCh;
                            gradCount++;
                            return Math.Abs(lum - nLum) > 18.0 || maxCh > 24.0;
                        }

                        bool isEdge = false;
                        if (x + 1 <= x1 && CheckNeighbor(y * stride + (x + 1) * 4))
                            isEdge = true;
                        if (y + 1 <= y1 && CheckNeighbor((y + 1) * stride + x * 4))
                            isEdge = true;
                        if (isEdge)
                            edgeSamples++;
                    }
                }

                if (count == 0)
                    return (false, isDark);

                double mean = lumSum / count;
                double variance = Math.Max(0, (lumSqSum / count) - (mean * mean));
                double stdDev = Math.Sqrt(variance);
                double avgColorDiff = gradCount > 0 ? colorGradSum / gradCount : 0;
                double edgeRatio = (double)edgeSamples / count;

                bool isComplex = stdDev > 20.0 || avgColorDiff > 7.5 || edgeRatio > 0.12;
                return (isComplex, isDark);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }
        catch
        {
            return (false, false);
        }
    }

    private void UpdateDarkCoverLiftRing()
    {
        var ringAnim = new DoubleAnimation(_analyzedCoverDark ? 1.0 : 0.0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = SpindleEase
        };
        DarkCoverLiftRing.BeginAnimation(OpacityProperty, ringAnim);
    }

    private void CrossfadeCover(ImageSource? newCover)
    {
        int gen = ++_crossfadeGeneration;
        Image incoming = _isLayerAActive ? CoverLayerB : CoverLayerA;
        Image outgoing = _isLayerAActive ? CoverLayerA : CoverLayerB;
        _isLayerAActive = !_isLayerAActive;

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = SpindleEase
        };
        fadeOut.Completed += (_, _) =>
        {
            if (gen == _crossfadeGeneration && outgoing.Opacity <= 0.01)
            {
                outgoing.BeginAnimation(OpacityProperty, null);
                outgoing.Opacity = 0.0;
                outgoing.Source = null;
            }
        };
        outgoing.BeginAnimation(OpacityProperty, fadeOut);

        if (newCover != null)
        {
            incoming.Source = newCover;
            incoming.Opacity = 0.0;
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(360))
            {
                EasingFunction = SpindleEase
            };
            incoming.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            var clearFade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(240));
            clearFade.Completed += (_, _) =>
            {
                if (gen == _crossfadeGeneration && incoming.Opacity <= 0.01)
                {
                    incoming.BeginAnimation(OpacityProperty, null);
                    incoming.Opacity = 0.0;
                    incoming.Source = null;
                }
            };
            incoming.BeginAnimation(OpacityProperty, clearFade);
        }
    }

    private void StartRenderLoop()
    {
        if (_isRenderingHooked || !IsVisible || _isHostMinimized)
            return;

        _lastTimestamp = Stopwatch.GetTimestamp();
        _lastDrawnTimestamp = _lastTimestamp;
        _accumulatedDt = 0.0;
        CompositionTarget.Rendering += OnCompositionRendering;
        _isRenderingHooked = true;
    }

    private void StopRenderLoop()
    {
        if (!_isRenderingHooked)
            return;

        CompositionTarget.Rendering -= OnCompositionRendering;
        _isRenderingHooked = false;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!IsVisible || _isHostMinimized)
        {
            StopRenderLoop();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double rawDt = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;

        // Clamp deltaTime so window minimize/restore or frame hiccups never cause an angle jump.
        if (rawDt <= 0)
            return;
        if (rawDt > 0.048)
        {
            WatchiM.Services.ShaderAccelerationService.Instance.ReportUiDispatchLag(Math.Min(rawDt, 0.05) * 1000.0);
        }
        if (rawDt > 0.05)
            rawDt = 0.05;

        _accumulatedDt += rawDt;
        double targetInterval = WatchiM.Services.ShaderAccelerationService.Instance.GetActiveModelFrameIntervalSeconds(isPausedMotion: !IsSpinning);
        if (_accumulatedDt < targetInterval)
            return;

        double carried = targetInterval > 0.0
            ? Math.Min(targetInterval * 0.45, _accumulatedDt - targetInterval)
            : 0.0;
        double deltaTime = _accumulatedDt - carried;
        _accumulatedDt = carried;
        double frameWallDelta = (now - _lastDrawnTimestamp) / (double)Stopwatch.Frequency;
        _lastDrawnTimestamp = now;
        WatchiM.Services.ShaderAccelerationService.Instance.RecordRenderedFrame(frameWallDelta);

        double secPerRev = Math.Clamp(SecondsPerRevolution, 4.0, 16.0);
        double targetVelocity = IsSpinning ? 360.0 / secPerRev : 0.0;

        if (IsSpinning)
        {
            // Smooth inertial acceleration up to steady-state speed.
            double accelFactor = 1.0 - Math.Exp(-deltaTime * 4.5);
            _currentVelocityDegPerSec += (targetVelocity - _currentVelocityDegPerSec) * accelFactor;
        }
        else
        {
            // Smooth viscous damping deceleration to natural rest.
            double dampFactor = Math.Exp(-deltaTime * 3.2);
            _currentVelocityDegPerSec *= dampFactor;

            if (_currentVelocityDegPerSec < 0.05)
            {
                _currentVelocityDegPerSec = 0.0;
                StopRenderLoop();
                return;
            }
        }

        _currentAngle = (_currentAngle + _currentVelocityDegPerSec * deltaTime) % 360.0;
        DiscRotateTransform.Angle = _currentAngle;
    }
}
