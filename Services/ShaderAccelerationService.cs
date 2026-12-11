using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Application = System.Windows.Application;
using Timer = System.Threading.Timer;

namespace WatchiM.Services;

/// <summary>
/// Manages WPF shader / GPU hardware acceleration mode and adaptive system-wide CPU + GPU + UI-lag scheduling.
/// Dynamically throttles frame submission, pixel-shader blur passes, timer cadence, and background concurrency
/// when either user GPU limits or overall PC CPU/GPU contention increases, while keeping user input responsive.
/// </summary>
public sealed class ShaderAccelerationService : IDisposable
{
    public static ShaderAccelerationService Instance { get; } = new();

    public const int HardMaxFps = 999;

    private const uint ErrorSuccess = 0;
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhCStatusValidData = 0x00000000;
    private const uint PdhCStatusNewData = 0x00000001;

    private readonly object _syncLock = new();
    private readonly SystemCpuSampler _cpuSampler = new();
    private readonly GpuEngineSampler _gpuSampler = new();
    private readonly Timer _sampleTimer;

    private bool _isEnabled = true;
    private double _displayMaxFps = 60.0;
    private double _smoothedProcessGpuPercent;
    private double _smoothedSystemGpuPercent;
    private double _smoothedSystemCpuPercent;
    private double _smoothedUiLagMs;
    private double _currentTargetFps = 60.0;
    private double _minFrameIntervalSeconds = 0.88 / 60.0;
    private double _pausedModelFrameIntervalSeconds = 1.0 / 24.0;
    private double _effectScale = 1.0;
    private int _progressTimerIntervalMs = 45;
    private int _backgroundParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    private int _samplePeriodMs = 1400;
    private volatile bool _isSystemOverloaded;
    private bool _isUiPaused;
    private bool _isGpuTelemetryAvailable = true;
    private bool _disposed;
    private int _isSampling;
    private long _lastQueryRefreshTimestamp;
    private long _interactionBoostUntilStamp;
    private int _consecutiveOverloadTicks;
    private string _lastPublishedSummary = string.Empty;
    private double _lastPublishedEffectScale = 1.0;

    public event EventHandler<bool>? TelemetryUpdated;
    public event EventHandler? SchedulingChanged;

    private ShaderAccelerationService()
    {
        _displayMaxFps = DetectDisplayRefreshRate(null);
        _currentTargetFps = _displayMaxFps;
        _minFrameIntervalSeconds = ComputeFrameIntervalSeconds(_currentTargetFps, _displayMaxFps);
        _pausedModelFrameIntervalSeconds = 1.0 / ComputePausedMaxFps(_displayMaxFps);

        try
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }
        catch
        {
        }

        _sampleTimer = new Timer(OnSampleTimerTick, null, 800, 1400);
    }

    public bool IsEnabled => Volatile.Read(ref _isEnabled);

    /// <summary>
    /// WPF graphics rendering tier (0 = Software, 1 = Partial HW, 2 = Full HW / PS 2.0+).
    /// </summary>
    public int RenderTier => (int)(RenderCapability.Tier >> 16);

    public bool IsHardwareShaderTierSupported => RenderTier >= 2;

    /// <summary>
    /// True when GPU acceleration is enabled and hardware supports ps_2_0 custom ShaderEffects (Tier >= 2).
    /// </summary>
    public bool UseGpuShaderEffects => IsEnabled && IsHardwareShaderTierSupported;

    /// <summary>
    /// Current target display's native refresh rate ceiling in Hz/FPS (clamped between 60 and 999).
    /// </summary>
    public double DisplayMaxFps => Volatile.Read(ref _displayMaxFps);

    public double CurrentGpuPercent => Volatile.Read(ref _smoothedProcessGpuPercent);

    public double CurrentSystemGpuPercent => Volatile.Read(ref _smoothedSystemGpuPercent);

    public double CurrentSystemCpuPercent => Volatile.Read(ref _smoothedSystemCpuPercent);

    public double CurrentTargetFps => Volatile.Read(ref _currentTargetFps);

    /// <summary>
    /// Frame interval consumed lock-free on every CompositionTarget.Rendering callback.
    /// </summary>
    public double MinFrameIntervalSeconds => Volatile.Read(ref _minFrameIntervalSeconds);

    /// <summary>
    /// More relaxed frame interval used for idle/paused figurine micro-motion to save CPU & GPU.
    /// </summary>
    public double PausedModelFrameIntervalSeconds => Volatile.Read(ref _pausedModelFrameIntervalSeconds);

    /// <summary>
    /// Scale factor (0.0 .. 1.0) applied to expensive blur/glow pixel shaders.
    /// </summary>
    public double EffectScale => Volatile.Read(ref _effectScale);

    public int ProgressTimerIntervalMs => Volatile.Read(ref _progressTimerIntervalMs);

    public int RecommendedBackgroundParallelism => Volatile.Read(ref _backgroundParallelism);

    public bool IsUserInteractionActive => Stopwatch.GetTimestamp() < Interlocked.Read(ref _interactionBoostUntilStamp);

    public int DesiredAnimationFrameRate
    {
        get
        {
            int maxFps = Math.Clamp((int)Math.Round(Volatile.Read(ref _displayMaxFps)), 60, HardMaxFps);
            if (IsEnabled && !_isSystemOverloaded)
                return maxFps;

            double fps = Volatile.Read(ref _currentTargetFps);
            return Math.Clamp((int)Math.Round(fps), 12, maxFps);
        }
    }

    public string StatusSummary
    {
        get
        {
            double sysCpu = CurrentSystemCpuPercent;
            double maxFps = DisplayMaxFps;
            if (!IsEnabled)
            {
                return _isSystemOverloaded
                    ? $"纯 CPU 模式 · 系统 CPU {sysCpu:0}% · 节能 {CurrentTargetFps:0} FPS"
                    : "已关闭 · 仅 CPU 渲染（不占用显卡）";
            }

            if (_isUiPaused)
                return $"已启用（屏幕 {maxFps:0}Hz · 待机）";

            double procGpu = CurrentGpuPercent;
            double sysGpu = CurrentSystemGpuPercent;
            double fps = CurrentTargetFps;
            string procGpuText = _isGpuTelemetryAvailable ? $"{procGpu:0.0}%" : "未知";

            if (_isSystemOverloaded)
                return $"高负载调度 · CPU {sysCpu:0}% / GPU {sysGpu:0}% · {fps:0}/{maxFps:0} FPS";

            return $"硬件加速中 · 显卡 {procGpuText} · {fps:0}/{maxFps:0} FPS";
        }
    }

    public static int ClampDisplayRefreshRate(int rawFrequencyHz)
        => rawFrequencyHz <= 1 ? 60 : Math.Clamp(rawFrequencyHz, 60, HardMaxFps);

    public void RefreshDisplayRefreshRate(Window? targetWindow = null)
    {
        int detectedHz = DetectDisplayRefreshRate(targetWindow);
        bool changed = false;

        lock (_syncLock)
        {
            if (_disposed)
                return;

            if (Math.Abs(_displayMaxFps - detectedHz) > 0.1)
            {
                _displayMaxFps = detectedHz;
                changed = true;

                if (_isEnabled && !_isSystemOverloaded)
                {
                    _currentTargetFps = detectedHz;
                    Volatile.Write(ref _minFrameIntervalSeconds, ComputeFrameIntervalSeconds(_currentTargetFps, detectedHz));
                    Volatile.Write(ref _pausedModelFrameIntervalSeconds, 1.0 / ComputePausedMaxFps(detectedHz));
                }
                else if (_currentTargetFps > detectedHz)
                {
                    _currentTargetFps = detectedHz;
                    Volatile.Write(ref _minFrameIntervalSeconds, ComputeFrameIntervalSeconds(_currentTargetFps, detectedHz));
                }
            }
        }

        if (changed)
        {
            PublishTelemetryIfChanged(force: true);
        }
    }

    public void Configure(bool enabled)
    {
        bool modeChanged;

        lock (_syncLock)
        {
            if (_disposed)
                return;

            double maxFps = _displayMaxFps;
            modeChanged = _isEnabled != enabled;
            _isEnabled = enabled;

            if (!enabled)
            {
                _smoothedProcessGpuPercent = 0.0;
                _currentTargetFps = _isSystemOverloaded ? 16.0 : 24.0;
                Volatile.Write(ref _minFrameIntervalSeconds, 1.0 / _currentTargetFps);
                Volatile.Write(ref _pausedModelFrameIntervalSeconds, 1.0 / 12.0);
                Volatile.Write(ref _effectScale, 0.0);
                Volatile.Write(ref _progressTimerIntervalMs, _isSystemOverloaded ? 110 : 60);
                Volatile.Write(ref _backgroundParallelism, _isSystemOverloaded ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 2, 3));
                _gpuSampler.Reset();
            }
            else if (modeChanged)
            {
                _currentTargetFps = _isSystemOverloaded ? ComputeSystemCeilingFps(maxFps, 0.5) : maxFps;
                Volatile.Write(ref _minFrameIntervalSeconds, ComputeFrameIntervalSeconds(_currentTargetFps, maxFps));
                Volatile.Write(ref _pausedModelFrameIntervalSeconds, 1.0 / (_isSystemOverloaded ? 15.0 : ComputePausedMaxFps(maxFps)));
                Volatile.Write(ref _effectScale, _isSystemOverloaded ? 0.45 : 1.0);
                Volatile.Write(ref _progressTimerIntervalMs, _isSystemOverloaded ? 85 : 45);
                Volatile.Write(ref _backgroundParallelism, _isSystemOverloaded ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
                _consecutiveOverloadTicks = 0;
                _lastQueryRefreshTimestamp = 0;
            }

            UpdateScheduleTimerLocked();
        }

        ApplyWpfRenderMode(enabled);
        PublishTelemetryIfChanged(force: true);
    }

    public void SetUiIdle(bool isIdle)
    {
        lock (_syncLock)
        {
            if (_disposed || _isUiPaused == isIdle)
                return;

            _isUiPaused = isIdle;
            UpdateScheduleTimerLocked();
        }

        PublishTelemetryIfChanged(force: true);
    }

    /// <summary>
    /// Marks a short interactive window (e.g. scrubbing, dragging, scaling) so responsive animations stay smooth
    /// while non-essential background work yields CPU.
    /// </summary>
    public void NotifyUserInteraction(int durationMs = 750)
    {
        long until = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (Math.Clamp(durationMs, 100, 3000) / 1000.0));
        Interlocked.Exchange(ref _interactionBoostUntilStamp, until);
    }

    /// <summary>
    /// Feeds observed UI Dispatcher lag (actual tick elapsed minus expected interval) so scheduling reacts
    /// immediately to frame stalls even between 1.5s PDH polls.
    /// </summary>
    public void ReportUiDispatchLag(double lagMilliseconds)
    {
        if (!double.IsFinite(lagMilliseconds) || lagMilliseconds < 0)
            return;

        bool emergencyThrottle = false;
        lock (_syncLock)
        {
            if (_disposed || _isUiPaused)
                return;

            _smoothedUiLagMs = (_smoothedUiLagMs * 0.6) + (Math.Min(lagMilliseconds, 500.0) * 0.4);
            if (lagMilliseconds >= 65.0 && _currentTargetFps > 24.0)
            {
                double step = Math.Max(12.0, _currentTargetFps * 0.25);
                _currentTargetFps = Math.Max(20.0, _currentTargetFps - step);
                Volatile.Write(ref _minFrameIntervalSeconds, ComputeFrameIntervalSeconds(_currentTargetFps, _displayMaxFps));
                Volatile.Write(ref _pausedModelFrameIntervalSeconds, 1.0 / 15.0);
                Volatile.Write(ref _progressTimerIntervalMs, 95);
                Volatile.Write(ref _backgroundParallelism, 1);
                _isSystemOverloaded = true;
                emergencyThrottle = true;
            }
        }

        if (emergencyThrottle)
        {
            PublishTelemetryIfChanged(force: false);
        }
    }

    public void ApplyToWindow(Window window)
    {
        if (window == null)
            return;

        bool enabled = IsEnabled;
        if (PresentationSource.FromVisual(window) is HwndSource hwndSource && hwndSource.CompositionTarget != null)
        {
            hwndSource.CompositionTarget.RenderMode = enabled ? RenderMode.Default : RenderMode.SoftwareOnly;
        }
    }

    /// <summary>
    /// Applies current adaptive desired framerate to newly created WPF animations before BeginAnimation.
    /// </summary>
    public static void ConfigureTimeline(Timeline timeline)
    {
        if (timeline != null && !timeline.IsFrozen)
        {
            Timeline.SetDesiredFrameRate(timeline, Instance.DesiredAnimationFrameRate);
        }
    }

    private void UpdateScheduleTimerLocked()
    {
        if (_disposed || _isUiPaused)
        {
            if (_samplePeriodMs != Timeout.Infinite)
            {
                _samplePeriodMs = Timeout.Infinite;
                _sampleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            return;
        }

        int periodMs = !_isEnabled || _isSystemOverloaded ? 2400 : 1400;
        if (periodMs != _samplePeriodMs)
        {
            _samplePeriodMs = periodMs;
            _sampleTimer.Change(periodMs, periodMs);
        }
    }

    private void ApplyWpfRenderMode(bool enabled)
    {
        RenderMode target = enabled ? RenderMode.Default : RenderMode.SoftwareOnly;
        RenderOptions.ProcessRenderMode = target;

        Application? app = Application.Current;
        if (app == null)
            return;

        void ApplyOpenWindows()
        {
            RenderOptions.ProcessRenderMode = target;
            foreach (Window win in app.Windows)
            {
                if (PresentationSource.FromVisual(win) is HwndSource hs && hs.CompositionTarget != null)
                {
                    hs.CompositionTarget.RenderMode = target;
                }
            }
        }

        if (app.Dispatcher.CheckAccess())
        {
            ApplyOpenWindows();
        }
        else
        {
            app.Dispatcher.BeginInvoke(ApplyOpenWindows, DispatcherPriority.Send);
        }
    }

    private void OnSampleTimerTick(object? state)
    {
        if (Interlocked.Exchange(ref _isSampling, 1) == 1)
            return;

        try
        {
            // Keep telemetry sampling politely below normal UI priority under contention.
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;

            bool enabled;
            bool paused;
            lock (_syncLock)
            {
                if (_disposed || _isUiPaused)
                    return;

                enabled = _isEnabled;
                paused = _isUiPaused;
            }

            if (paused)
                return;

            double rawSystemCpu = _cpuSampler.SampleSystemCpuPercent();

            (bool gpuAvailable, double rawProcGpu, double rawSysGpu) gpuSample = (false, 0.0, 0.0);
            if (enabled)
            {
                long now = Stopwatch.GetTimestamp();
                double sinceRefresh = (now - Interlocked.Read(ref _lastQueryRefreshTimestamp)) / (double)Stopwatch.Frequency;
                // Only initialize once or recover every 30s if no counters existed; avoid 5s wildcard rebuild spikes.
                bool needRebuild = _lastQueryRefreshTimestamp == 0 || (!_gpuSampler.HasInstances && sinceRefresh > 30.0);
                if (needRebuild)
                {
                    Interlocked.Exchange(ref _lastQueryRefreshTimestamp, now);
                }

                gpuSample = _gpuSampler.SampleGpuUtilization(needRebuild);
            }

            lock (_syncLock)
            {
                if (_disposed)
                    return;

                _smoothedSystemCpuPercent = _smoothedSystemCpuPercent <= 0.1
                    ? rawSystemCpu
                    : Math.Clamp((_smoothedSystemCpuPercent * 0.45) + (rawSystemCpu * 0.55), 0.0, 100.0);

                _isGpuTelemetryAvailable = enabled && gpuSample.gpuAvailable;
                if (!enabled)
                {
                    _smoothedProcessGpuPercent = 0.0;
                    _smoothedSystemGpuPercent = 0.0;
                }
                else if (gpuSample.gpuAvailable)
                {
                    _smoothedProcessGpuPercent = _smoothedProcessGpuPercent <= 0.05
                        ? gpuSample.rawProcGpu
                        : Math.Clamp((_smoothedProcessGpuPercent * 0.45) + (gpuSample.rawProcGpu * 0.55), 0.0, 100.0);

                    _smoothedSystemGpuPercent = _smoothedSystemGpuPercent <= 0.05
                        ? gpuSample.rawSysGpu
                        : Math.Clamp((_smoothedSystemGpuPercent * 0.45) + (gpuSample.rawSysGpu * 0.55), 0.0, 100.0);
                }

                UpdateBudgetLocked();
                UpdateScheduleTimerLocked();
            }

            PublishTelemetryIfChanged(force: false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ShaderAccelerationService] Sample tick failed: {ex.Message}");
        }
        finally
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.Normal; } catch { }
            Interlocked.Exchange(ref _isSampling, 0);
        }
    }

    private void UpdateBudgetLocked()
    {
        double sysGpu = _smoothedSystemGpuPercent;
        double sysCpu = _smoothedSystemCpuPercent;
        double uiLag = _smoothedUiLagMs;

        // Exponentially decay transient UI lag each cycle when dispatcher recovers.
        _smoothedUiLagMs *= 0.65;

        // Detect external/system pressure: high PC CPU, saturated PC 3D GPU, or noticeable WPF dispatch delay.
        double systemPressure = Math.Max(
            Math.Max(
                sysCpu >= 72.0 ? (sysCpu - 70.0) / 30.0 : 0.0,
                sysGpu >= 75.0 ? (sysGpu - 72.0) / 28.0 : 0.0),
            uiLag >= 38.0 ? Math.Min(1.2, (uiLag - 32.0) / 60.0) : 0.0);

        bool systemBusy = systemPressure > 0.08;
        _isSystemOverloaded = systemBusy;

        if (!_isEnabled)
        {
            double swFps = systemPressure switch
            {
                >= 0.70 => 14.0,
                >= 0.25 => 18.0,
                _ => 24.0
            };
            _currentTargetFps = swFps;
            Volatile.Write(ref _minFrameIntervalSeconds, 1.0 / swFps);
            Volatile.Write(ref _pausedModelFrameIntervalSeconds, 1.0 / Math.Min(14.0, swFps));
            Volatile.Write(ref _effectScale, 0.0);
            Volatile.Write(ref _progressTimerIntervalMs, systemBusy ? 110 : 60);
            Volatile.Write(ref _backgroundParallelism, systemBusy ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 2, 3));
            return;
        }

        double maxFps = _displayMaxFps;
        double fps = Math.Min(_currentTargetFps, maxFps);
        double systemCeilingFps = ComputeSystemCeilingFps(maxFps, systemPressure);

        if (systemBusy)
        {
            _consecutiveOverloadTicks++;
            if (fps > systemCeilingFps)
            {
                fps = Math.Max(systemCeilingFps, fps - Math.Max(6.0, (fps - systemCeilingFps) * 0.55));
            }
            else if (fps < systemCeilingFps)
            {
                fps = Math.Min(systemCeilingFps, fps + Math.Max(4.0, (systemCeilingFps - fps) * 0.25));
            }

            double targetEffect = systemPressure >= 0.60 ? 0.0 : 0.45;
            Volatile.Write(ref _effectScale, targetEffect);
        }
        else
        {
            _consecutiveOverloadTicks = 0;
            if (fps < maxFps)
            {
                double recoverStep = Math.Max(8.0, (maxFps - fps) * 0.35);
                fps = Math.Min(maxFps, fps + recoverStep);
            }

            double curEffect = Volatile.Read(ref _effectScale);
            if (curEffect < 1.0)
            {
                Volatile.Write(ref _effectScale, Math.Min(1.0, curEffect + 0.30));
            }
        }

        _currentTargetFps = fps;
        Volatile.Write(ref _minFrameIntervalSeconds, ComputeFrameIntervalSeconds(fps, maxFps));

        double pausedMaxFps = ComputePausedMaxFps(maxFps);
        double pausedFps = Math.Clamp(fps * 0.40, 10.0, pausedMaxFps);
        Volatile.Write(ref _pausedModelFrameIntervalSeconds, 1.0 / pausedFps);

        int timerMs = (systemPressure, fps) switch
        {
            (>= 0.70, _) => 115,
            (>= 0.30, _) => 85,
            (_, <= 25.0) => 75,
            _ => 45
        };
        Volatile.Write(ref _progressTimerIntervalMs, timerMs);

        int bgParallelism = sysCpu switch
        {
            >= 78.0 => 1,
            >= 55.0 => 2,
            _ => Math.Clamp(Environment.ProcessorCount / 2, 2, 4)
        };
        Volatile.Write(ref _backgroundParallelism, bgParallelism);
    }

    private void PublishTelemetryIfChanged(bool force)
    {
        string summary = StatusSummary;
        double effect = Volatile.Read(ref _effectScale);
        bool effectChanged = Math.Abs(effect - _lastPublishedEffectScale) >= 0.02;
        bool summaryChanged = !string.Equals(summary, _lastPublishedSummary, StringComparison.Ordinal);

        if (!force && !effectChanged && !summaryChanged)
            return;

        _lastPublishedSummary = summary;
        _lastPublishedEffectScale = effect;

        Application? app = Application.Current;
        if (app == null)
        {
            TelemetryUpdated?.Invoke(this, effectChanged || force);
            SchedulingChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            return;

        try
        {
            app.Dispatcher.BeginInvoke(() =>
            {
                SchedulingChanged?.Invoke(this, EventArgs.Empty);
                TelemetryUpdated?.Invoke(this, effectChanged || force);
            }, DispatcherPriority.Background);
        }
        catch (InvalidOperationException)
        {
        }
        catch (TaskCanceledException)
        {
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _samplePeriodMs = Timeout.Infinite;
        }

        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        try { _sampleTimer.Dispose(); } catch { }

        SpinWait spin = default;
        long deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.25);
        while (Volatile.Read(ref _isSampling) != 0 && Stopwatch.GetTimestamp() < deadline)
        {
            spin.SpinOnce();
        }

        _gpuSampler.Reset();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Application? app = Application.Current;
        if (app == null)
        {
            RefreshDisplayRefreshRate(null);
            return;
        }

        app.Dispatcher.BeginInvoke(() => RefreshDisplayRefreshRate(app.MainWindow), DispatcherPriority.Background);
    }

    private static double ComputeFrameIntervalSeconds(double targetFps, double displayMaxFps)
    {
        double clampedTarget = Math.Clamp(targetFps, 8.0, HardMaxFps);
        if (clampedTarget >= displayMaxFps - 0.5)
        {
            // Slight headroom (~12%) prevents tiny vsync delivery jitter from halving native high-Hz cadence.
            return 0.88 / Math.Clamp(displayMaxFps, 60.0, HardMaxFps);
        }
        return 1.0 / clampedTarget;
    }

    private static double ComputeSystemCeilingFps(double displayMaxFps, double systemPressure)
    {
        return systemPressure switch
        {
            >= 0.75 => Math.Min(displayMaxFps, Math.Max(18.0, displayMaxFps * 0.16)),
            >= 0.45 => Math.Min(displayMaxFps, Math.Max(28.0, displayMaxFps * 0.30)),
            >= 0.15 => Math.Min(displayMaxFps, Math.Max(40.0, displayMaxFps * 0.55)),
            _ => displayMaxFps
        };
    }

    private static double ComputePausedMaxFps(double displayMaxFps)
        => Math.Clamp(Math.Round(displayMaxFps * 0.35), 24.0, 60.0);

    private static int DetectDisplayRefreshRate(Window? targetWindow)
    {
        try
        {
            string? deviceName = null;
            if (targetWindow != null)
            {
                IntPtr hwnd = new WindowInteropHelper(targetWindow).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    IntPtr hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                    if (hMonitor != IntPtr.Zero)
                    {
                        var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                        if (GetMonitorInfoW(hMonitor, ref mi) && !string.IsNullOrWhiteSpace(mi.szDevice))
                        {
                            deviceName = mi.szDevice;
                        }
                    }
                }
            }

            var devMode = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(deviceName, EnumCurrentSettings, ref devMode))
            {
                return ClampDisplayRefreshRate(unchecked((int)devMode.dmDisplayFrequency));
            }

            if (deviceName != null)
            {
                devMode = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
                if (EnumDisplaySettingsW(null, EnumCurrentSettings, ref devMode))
                {
                    return ClampDisplayRefreshRate(unchecked((int)devMode.dmDisplayFrequency));
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ShaderAccelerationService] Display refresh rate query failed: {ex.Message}");
        }

        return 60;
    }

    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int EnumCurrentSettings = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public DisplayRect rcMonitor;
        public DisplayRect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    /// <summary>
    /// Microsecond-overhead Win32 GetSystemTimes CPU utilization sampler (zero heap allocation, zero PDH cost).
    /// </summary>
    private sealed class SystemCpuSampler
    {
        private bool _hasPrev;
        private ulong _prevIdle;
        private ulong _prevKernel;
        private ulong _prevUser;

        public double SampleSystemCpuPercent()
        {
            if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
                return 0.0;

            ulong idle = ToUInt64(idleFt);
            ulong kernel = ToUInt64(kernelFt);
            ulong user = ToUInt64(userFt);

            if (!_hasPrev)
            {
                _hasPrev = true;
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                return 0.0;
            }

            ulong idleDiff = idle - _prevIdle;
            ulong kernelDiff = kernel - _prevKernel;
            ulong userDiff = user - _prevUser;
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            // Kernel time already includes idle time on Windows.
            ulong total = kernelDiff + userDiff;
            if (total == 0 || total < idleDiff)
                return 0.0;

            double busyRatio = (double)(total - idleDiff) / total;
            return Math.Clamp(busyRatio * 100.0, 0.0, 100.0);
        }

        private static ulong ToUInt64(FILETIME ft)
            => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);
    }

    /// <summary>
    /// Keeps one open PDH query for GPU 3D engine utilization across both this PID and overall system 3D adapters.
    /// Avoids frequent wildcard rebuilds so monitoring itself never causes UI micro-stutters.
    /// </summary>
    private sealed class GpuEngineSampler
    {
        private readonly object _samplerLock = new();
        private readonly string _ownPidPrefix = $"pid_{Environment.ProcessId}_";
        private IntPtr _queryHandle;
        private IntPtr _counterHandle;
        private bool _primed;

        public bool HasInstances { get; private set; }

        public (bool Available, double ProcessGpuPercent, double SystemGpuPercent) SampleGpuUtilization(bool rebuild)
        {
            lock (_samplerLock)
            {
                if (rebuild || _queryHandle == IntPtr.Zero)
                {
                    RebuildQueryLocked();
                }

                if (_queryHandle == IntPtr.Zero || _counterHandle == IntPtr.Zero)
                    return (false, 0.0, 0.0);

                uint status = PdhCollectQueryData(_queryHandle);
                if (status != ErrorSuccess)
                {
                    ResetLocked();
                    return (false, 0.0, 0.0);
                }

                if (!_primed)
                {
                    _primed = true;
                    Thread.Sleep(35);
                    status = PdhCollectQueryData(_queryHandle);
                    if (status != ErrorSuccess)
                        return (false, 0.0, 0.0);
                }

                uint bufferSize = 0;
                uint itemCount = 0;
                status = PdhGetFormattedCounterArrayW(_counterHandle, PdhFmtDouble, ref bufferSize, ref itemCount, IntPtr.Zero);
                if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
                {
                    HasInstances = false;
                    return (false, 0.0, 0.0);
                }

                IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
                try
                {
                    status = PdhGetFormattedCounterArrayW(_counterHandle, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
                    if (status != ErrorSuccess)
                        return (false, 0.0, 0.0);

                    HasInstances = true;
                    int stride = Marshal.SizeOf<PdhFmtCounterValueItemW>();
                    var processPerAdapter = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    var systemPerEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < itemCount; i++)
                    {
                        IntPtr itemPtr = IntPtr.Add(buffer, i * stride);
                        var item = Marshal.PtrToStructure<PdhFmtCounterValueItemW>(itemPtr);
                        if (item.FmtValue.CStatus != PdhCStatusValidData && item.FmtValue.CStatus != PdhCStatusNewData)
                            continue;

                        double val = item.FmtValue.DoubleValue;
                        if (!double.IsFinite(val) || val <= 0.001)
                            continue;

                        string? instanceName = item.SzName != IntPtr.Zero ? Marshal.PtrToStringUni(item.SzName) : null;
                        if (string.IsNullOrEmpty(instanceName))
                            continue;

                        string engineKey = ExtractLuidAndEngineKey(instanceName);
                        systemPerEngine.TryGetValue(engineKey, out double sysAcc);
                        systemPerEngine[engineKey] = sysAcc + val;

                        if (instanceName.StartsWith(_ownPidPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            processPerAdapter.TryGetValue(engineKey, out double procAcc);
                            processPerAdapter[engineKey] = procAcc + val;
                        }
                    }

                    double procPeak = 0.0;
                    foreach (double v in processPerAdapter.Values)
                    {
                        if (v > procPeak) procPeak = v;
                    }

                    double sysPeak = 0.0;
                    foreach (double v in systemPerEngine.Values)
                    {
                        if (v > sysPeak) sysPeak = v;
                    }

                    return (true, Math.Clamp(procPeak, 0.0, 100.0), Math.Clamp(sysPeak, 0.0, 100.0));
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        public void Reset()
        {
            lock (_samplerLock)
            {
                ResetLocked();
            }
        }

        private void ResetLocked()
        {
            if (_queryHandle != IntPtr.Zero)
            {
                _ = PdhCloseQuery(_queryHandle);
                _queryHandle = IntPtr.Zero;
                _counterHandle = IntPtr.Zero;
            }
            _primed = false;
            HasInstances = false;
        }

        private void RebuildQueryLocked()
        {
            ResetLocked();

            uint openStatus = PdhOpenQuery(IntPtr.Zero, IntPtr.Zero, out IntPtr query);
            if (openStatus != ErrorSuccess || query == IntPtr.Zero)
                return;

            // Single wildcard query captures 3D engine load across all PIDs (both own process & total system 3D GPU).
            const string path = @"\GPU Engine(*_engtype_3D)\Utilization Percentage";
            uint addStatus = PdhAddEnglishCounterW(query, path, IntPtr.Zero, out IntPtr counter);
            if (addStatus != ErrorSuccess || counter == IntPtr.Zero)
            {
                _ = PdhCloseQuery(query);
                return;
            }

            _queryHandle = query;
            _counterHandle = counter;
            _primed = false;
        }

        private static string ExtractLuidAndEngineKey(string instanceName)
        {
            int luidIdx = instanceName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            return luidIdx >= 0 ? instanceName[luidIdx..] : instanceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtCounterValueDouble
        {
            public uint CStatus;
            public double DoubleValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtCounterValueItemW
        {
            public IntPtr SzName;
            public PdhFmtCounterValueDouble FmtValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(IntPtr szDataSource, IntPtr dwUserData, out IntPtr phQuery);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr hQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr hQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArrayW(
            IntPtr hCounter,
            uint dwFormat,
            ref uint lpdwBufferSize,
            ref uint lpdwItemCount,
            IntPtr itemBuffer);
    }
}
