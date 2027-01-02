using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WatchiM.Models;
using WatchiM.Services;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace WatchiM.Views;

/// <summary>
/// Interactive 3D desktop figurine control supporting DaFeiYu (axial spin) and Miku (horizontal/vertical float),
/// 60fps render throttling, and automatic pause when hidden.
/// </summary>
public partial class ChibiModelControl : UserControl
{
    public event EventHandler? DragMoveRequested;
    public event EventHandler? ModelClicked;
    public event EventHandler<string>? ModelLoadFailed;

    public static readonly DependencyProperty IsSpinningProperty =
        DependencyProperty.Register(
            nameof(IsSpinning),
            typeof(bool),
            typeof(ChibiModelControl),
            new PropertyMetadata(false, OnMotionSettingsChanged));

    public static readonly DependencyProperty SecondsPerRevolutionProperty =
        DependencyProperty.Register(
            nameof(SecondsPerRevolution),
            typeof(double),
            typeof(ChibiModelControl),
            new PropertyMetadata(8.0));

    public static readonly DependencyProperty ModelKindProperty =
        DependencyProperty.Register(
            nameof(ModelKind),
            typeof(PlayerModelKind),
            typeof(ChibiModelControl),
            new PropertyMetadata(PlayerModelKind.DaFeiYu, OnModelKindChanged));

    private Point _pressPoint;
    private bool _dragInitiated;
    private bool _isPointerDown;
    private bool _isRenderingHooked;
    private int _loadGeneration;
    private CancellationTokenSource? _loadCts;
    private LoadedPlayerModel? _loadedModel;
    private PlayerModelKind? _loadedModelKind;
    private Window? _hostWindow;
    private bool _isHostMinimized;
    private long _lastTimestamp;
    private long _lastDrawnTimestamp;
    private double _accumulatedDt;
    private double _currentVelocityDegPerSec;
    private double _currentAngle;
    private double _floatPhase;
    private double _floatAmplitude;
    private double _morphTimeSeconds;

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

    public PlayerModelKind ModelKind
    {
        get => (PlayerModelKind)GetValue(ModelKindProperty);
        set => SetValue(ModelKindProperty, value);
    }

    public ChibiModelControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        PreviewMouseLeftButtonDown += OnModelMouseDown;
        PreviewMouseMove += OnModelMouseMove;
        PreviewMouseLeftButtonUp += OnModelMouseUp;
        MouseLeave += OnModelMouseLeave;
    }

    private bool ShouldRenderLoopRun =>
        IsVisible &&
        !_isHostMinimized &&
        (IsSpinning ||
         _currentVelocityDegPerSec > 0.05 ||
         (ModelKind == PlayerModelKind.Miku && _floatAmplitude > 0.008));

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindow();
        if (!IsVisible)
            return;

        await EnsureModelLoadedAsync();
        if (ShouldRenderLoopRun)
        {
            StartRenderLoop();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHostWindow();
        StopRenderLoop();
        CancelPendingModelLoad();
    }

    private void CancelPendingModelLoad()
    {
        var old = Interlocked.Exchange(ref _loadCts, null);
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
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
        else if (IsLoaded && ShouldRenderLoopRun)
        {
            StartRenderLoop();
        }
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            AttachHostWindow();
            if (IsLoaded)
            {
                await EnsureModelLoadedAsync();
                if (ShouldRenderLoopRun)
                {
                    StartRenderLoop();
                }
            }
        }
        else
        {
            StopRenderLoop();
        }
    }

    public async Task EnsureModelLoadedAsync()
    {
        PlayerModelKind requestedKind = ModelKind;
        if (_loadedModel != null && _loadedModelKind == requestedKind)
            return;

        int gen = ++_loadGeneration;
        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _loadCts, cts);
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
            oldCts.Dispose();
        }

        try
        {
            LoadedPlayerModel loaded = await ChibiModelMeshHelper.LoadForViewportAsync(requestedKind, cts.Token);
            if (cts.IsCancellationRequested || gen != _loadGeneration || ModelKind != requestedKind)
                return;

            _loadedModel = loaded;
            _loadedModelKind = requestedKind;
            _morphTimeSeconds = 0.0;
            ApplyMotionModeReset(requestedKind);
            ModelContentHost.Content = loaded.ModelGroup;

            if (IsVisible)
            {
                var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220));
                ShaderAccelerationService.ConfigureTimeline(fadeIn);
                ModelViewport.BeginAnimation(OpacityProperty, fadeIn);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen == _loadGeneration)
            {
                ModelLoadFailed?.Invoke(this, ex.Message);
            }
        }
    }

    private void ApplyMotionModeReset(PlayerModelKind kind)
    {
        if (kind == PlayerModelKind.Miku)
        {
            // Keep Miku facing forward cleanly while floating up/down/left/right.
            _currentVelocityDegPerSec = 0.0;
            _currentAngle = 0.0;
            ModelSpinRotation.Angle = 0.0;
        }
        else
        {
            // Keep DaFeiYu centered on its vertical spin axis.
            ModelFloatTranslate.OffsetX = 0.0;
            ModelFloatTranslate.OffsetY = 0.0;
        }
    }

    private static async void OnModelKindChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ChibiModelControl control)
            return;

        control.ApplyMotionModeReset(control.ModelKind);

        if (control.IsVisible && control.IsLoaded)
        {
            control.ModelViewport.BeginAnimation(OpacityProperty, null);
            control.ModelViewport.Opacity = 0.0;
        }

        await control.EnsureModelLoadedAsync();
        if (control.ShouldRenderLoopRun)
        {
            control.StartRenderLoop();
        }
        else
        {
            control.StopRenderLoop();
        }
    }

    private static void OnMotionSettingsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ChibiModelControl control && control.IsLoaded && control.ShouldRenderLoopRun)
        {
            control.StartRenderLoop();
        }
    }

    private void OnModelMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pressPoint = e.GetPosition(this);
        _dragInitiated = false;
        _isPointerDown = true;
    }

    private void OnModelMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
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

    private void OnModelMouseUp(object sender, MouseButtonEventArgs e)
    {
        bool shouldTriggerClick = _isPointerDown && !_dragInitiated;
        _isPointerDown = false;
        _dragInitiated = false;

        if (shouldTriggerClick)
        {
            ModelClicked?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void OnModelMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _isPointerDown = false;
            _dragInitiated = false;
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

        if (rawDt <= 0)
            return;
        if (rawDt > 0.048)
        {
            ShaderAccelerationService.Instance.ReportUiDispatchLag(Math.Min(rawDt, 0.05) * 1000.0);
        }
        if (rawDt > 0.05)
            rawDt = 0.05;

        double targetInterval = ShaderAccelerationService.Instance.GetActiveModelFrameIntervalSeconds(
            isPausedMotion: !IsSpinning);

        _accumulatedDt += rawDt;
        if (_accumulatedDt < targetInterval)
            return;

        double carried = targetInterval > 0.0
            ? Math.Min(targetInterval * 0.45, _accumulatedDt - targetInterval)
            : 0.0;
        double dt = _accumulatedDt - carried;
        _accumulatedDt = carried;
        double frameWallDelta = (now - _lastDrawnTimestamp) / (double)Stopwatch.Frequency;
        _lastDrawnTimestamp = now;
        ShaderAccelerationService.Instance.RecordRenderedFrame(frameWallDelta);

        if (ModelKind == PlayerModelKind.Miku)
        {
            // No axial spin for Miku: gentle multi-directional float while playing, smoothly damp to zero when paused and halt render loop.
            double targetAmp = IsSpinning ? 1.0 : 0.0;
            _floatAmplitude += (targetAmp - _floatAmplitude) * (1.0 - Math.Exp(-dt * (IsSpinning ? 3.5 : 4.2)));

            if (!IsSpinning && _floatAmplitude <= 0.008)
            {
                _floatAmplitude = 0.0;
                ModelFloatTranslate.OffsetX = 0.0;
                ModelFloatTranslate.OffsetY = 0.0;
                StopRenderLoop();
                return;
            }

            double speedScale = IsSpinning ? 1.15 : 0.72;
            _floatPhase = (_floatPhase + dt * (2.0 * Math.PI / 3.2) * speedScale) % (Math.PI * 200.0);

            ModelFloatTranslate.OffsetY = Math.Sin(_floatPhase) * 0.082 * _floatAmplitude;
            ModelFloatTranslate.OffsetX = Math.Sin(_floatPhase * 0.68 + 0.55) * 0.118 * _floatAmplitude;

            ApplyMorphAnimations(dt, speedRatio: IsSpinning ? 1.0 : Math.Max(0.15, _floatAmplitude));
            return;
        }

        double secPerRev = Math.Clamp(SecondsPerRevolution, 4.0, 16.0);
        double targetVelocity = IsSpinning ? 360.0 / secPerRev : 0.0;

        if (IsSpinning)
        {
            _currentVelocityDegPerSec += (targetVelocity - _currentVelocityDegPerSec) * (1.0 - Math.Exp(-dt * 4.5));
        }
        else
        {
            _currentVelocityDegPerSec *= Math.Exp(-dt * 3.2);
            if (_currentVelocityDegPerSec < 0.05)
            {
                _currentVelocityDegPerSec = 0.0;
                StopRenderLoop();
                return;
            }
        }

        _currentAngle = (_currentAngle + _currentVelocityDegPerSec * dt) % 360.0;
        ModelSpinRotation.Angle = _currentAngle;

        if (_currentVelocityDegPerSec > 0.1)
        {
            double speedRatio = targetVelocity > 0.001 ? Math.Clamp(_currentVelocityDegPerSec / targetVelocity, 0.0, 1.0) : 0.35;
            ApplyMorphAnimations(dt, speedRatio);
        }
    }

    private void ApplyMorphAnimations(double dt, double speedRatio)
    {
        var morphs = _loadedModel?.MorphAnimations;
        if (morphs == null || morphs.Count == 0)
            return;

        double maxDuration = morphs[0].DurationSeconds;
        for (int i = 1; i < morphs.Count; i++)
        {
            if (morphs[i].DurationSeconds > maxDuration)
            {
                maxDuration = morphs[i].DurationSeconds;
            }
        }

        if (maxDuration <= 0.0)
            return;

        _morphTimeSeconds = (_morphTimeSeconds + dt * speedRatio) % maxDuration;
        for (int i = 0; i < morphs.Count; i++)
        {
            morphs[i].ApplyTime(_morphTimeSeconds);
        }
    }
}
