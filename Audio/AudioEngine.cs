using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WatchiM.Models;

namespace WatchiM.Audio;

/// <summary>
/// Encapsulates the full audio decoding, dual-slot seamless playback, DSP chain, and WASAPI Shared/Exclusive output engine.
/// Pipeline: DualSlotSampleProvider (Active + Prepared Slot, 32-bit Float) -> 10-Band BiQuad EQ -> Soft Limiter -> Volume -> Output Adapter -> WasapiPlayer
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private readonly object _syncLock = new();
    private readonly object _seekQueueLock = new();
    private readonly object _switchQueueLock = new();
    private readonly double[] _eqGains = new double[10];

    private DualSlotSampleProvider? _dualSlotProvider;
    private EqualizerSampleProvider? _equalizer;
    private SoftLimiterSampleProvider? _softLimiter;
    private VolumeSampleProvider? _volumeProvider;
    private WasapiPlayer? _wasapiOut;
    private TimeSpan _cachedTotalTime;
    private int _cachedSourceSampleRate;
    private int _cachedSourceBitsPerSample;
    private string? _activeDeviceName;
    private int _activeActualRate;
    private int _activeActualBits;
    private long _prepareEpoch;
    private long _loadRequestVersion;
    private long _switchRequestVersion;
    private int _isSwitchingOutput;
    private string? _pendingSwitchDeviceId;
    private bool _pendingSwitchExclusiveMode;
    private bool _hasSwitchResumeSnapshot;
    private string? _switchResumePath;
    private TimeSpan _switchResumePosition;
    private bool _switchResumeWasPlaying;
    private int _switchResumeRate;
    private int _switchResumeBits;
    private bool _switchPrevExclusive;

    private string? _currentFilePath;
    private string? _selectedDeviceId;
    private string? _activeEndpointId;
    private bool _useExclusiveMode;
    private bool _isExclusiveActuallyActive;
    private bool _isEqEnabled = true;
    private bool _isSoftLimiterEnabled = true;
    private float _volume = 0.8f;
    private double _crossfadeSeconds;
    private volatile bool _isPlayingCached;
    private volatile bool _isLoadedCached;
    private volatile bool _suppressPlaybackStopped;
    private volatile bool _disposed;
    private long _clockAnchorMediaTicks;
    private long _clockAnchorHwSecBits;
    private long _hwAvgBytesPerSec;
    private long _lastReportedTimeTicks;
    private long _lastObservedHwBytes;
    private long _latestQueuedSeekTicks = -1;
    private int _isDrainingSeek;
    private Task? _activeSeekTask;
    private volatile bool _hwClockBroken;
    private int _hwClockFailCount;
    private long _hwClockRetryAtStamp;
    private int _deviceRecoveryQueued;
    private long _lastAutoRecoveryStamp;
    private MMDeviceEnumerator? _notificationEnumerator;
    private MMDeviceNotificationClient? _notificationClient;

    public AudioEngine()
    {
        try
        {
            _notificationEnumerator = new MMDeviceEnumerator();
            _notificationClient = _notificationEnumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notificationClient.DeviceStateChanged += OnNotificationDeviceStateChanged;
            _notificationClient.DeviceRemoved += OnNotificationDeviceRemoved;
            _notificationClient.DefaultDeviceChanged += OnNotificationDefaultDeviceChanged;
        }
        catch (Exception ex)
        {
            // Device hot-plug notifications may be unavailable in restricted COM environments.
            System.Diagnostics.Trace.WriteLine($"[AudioEngine] Endpoint notification registration failed: {ex.Message}");
        }
    }

    private void OnNotificationDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e)
        => OnEndpointStateChanged(e.DeviceId, e.NewState);

    private void OnNotificationDeviceRemoved(object? sender, DeviceNotificationEventArgs e)
        => OnEndpointStateChanged(e.DeviceId, DeviceState.NotPresent);

    private void OnNotificationDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
        => OnDefaultEndpointChanged(e.Flow, e.Role, e.DeviceId ?? string.Empty);

    /// <summary>
    /// Raised ONLY when playback stops at the end of the active stream with no prepared next slot
    /// seamlessly continuing output — i.e., when the caller must decide what plays next
    /// (stopping at Sequential end or starting a track that was not pre-opened).
    /// Never fires when a gapless (or crossfaded) transition to a prepared slot has already taken over.
    /// Always fires on a background/WASAPI thread; subscribers touching UI elements must marshal via Dispatcher.
    /// </summary>
    public event EventHandler? TrackEnded;

    /// <summary>
    /// Raised off the audio thread when the dual-slot engine seamlessly promotes a prepared next track
    /// into active playback without stopping or recreating output hardware.
    /// </summary>
    public event EventHandler<TrackTransitionEventArgs>? PreparedTrackActivated;

    /// <summary>
    /// Raised when Play/Pause/Stop state changes. May fire on worker or WASAPI threads.
    /// </summary>
    public event EventHandler<bool>? PlaybackStateChanged;

    /// <summary>
    /// Raised when active format/sample-rate/device status updates. May fire on worker threads.
    /// </summary>
    public event EventHandler<AudioPipelineStatus>? PipelineStatusChanged;

    /// <summary>
    /// Raised with human-readable error/fallback notifications. May fire on worker or WASAPI threads.
    /// </summary>
    public event EventHandler<string>? StatusMessageRaised;

    public bool IsPlaying => _isPlayingCached;

    public bool IsLoaded => _isLoadedCached;

    public string? CurrentFilePath => Volatile.Read(ref _currentFilePath);

    public TimeSpan CurrentTime
    {
        get
        {
            // Non-blocking lock: never contend with Seek/LoadAndPlay/Dispose on UI timer ticks,
            // and never call WasapiOut.GetPosition() concurrently with Dispose().
            if (Interlocked.Read(ref _latestQueuedSeekTicks) >= 0 ||
                Volatile.Read(ref _isDrainingSeek) != 0 ||
                !Monitor.TryEnter(_syncLock))
            {
                return TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _lastReportedTimeTicks)));
            }

            try
            {
                DualSlotSampleProvider? dualSlot = _dualSlotProvider;
                TrackSlot? active = dualSlot?.ActiveSlot;
                WasapiPlayer? output = _wasapiOut;
                if (active == null)
                    return TimeSpan.Zero;

                TimeSpan decoderTime = active.LastKnownTime;
                long avgBytes = Interlocked.Read(ref _hwAvgBytesPerSec);
                if (output == null || avgBytes <= 0)
                {
                    Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                    return decoderTime;
                }

                if (_hwClockBroken)
                {
                    // Periodically re-probe hardware clock after transient driver glitches instead of latching forever.
                    long nowStamp = Stopwatch.GetTimestamp();
                    if (nowStamp >= Interlocked.Read(ref _hwClockRetryAtStamp))
                    {
                        try
                        {
                            long probeHwBytes = output.GetPosition();
                            if (probeHwBytes > Interlocked.Read(ref _lastObservedHwBytes))
                            {
                                double probeHwSec = (double)probeHwBytes / avgBytes;
                                double tailSec = _isExclusiveActuallyActive ? 0.025 : 0.040;
                                long repairedTicks = Math.Max(0, decoderTime.Ticks - TimeSpan.FromSeconds(tailSec).Ticks);
                                Interlocked.Exchange(ref _clockAnchorMediaTicks, repairedTicks);
                                Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(probeHwSec));
                                Interlocked.Exchange(ref _lastObservedHwBytes, probeHwBytes);
                                _hwClockBroken = false;
                                _hwClockFailCount = 0;
                            }
                            else
                            {
                                Interlocked.Exchange(ref _hwClockRetryAtStamp, nowStamp + Stopwatch.Frequency * 2);
                                Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                                return decoderTime;
                            }
                        }
                        catch
                        {
                            Interlocked.Exchange(ref _hwClockRetryAtStamp, nowStamp + Stopwatch.Frequency * 2);
                            Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                            return decoderTime;
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                        return decoderTime;
                    }
                }

                long anchorTicks = Interlocked.Read(ref _clockAnchorMediaTicks);
                TimeSpan anchorTime = TimeSpan.FromTicks(anchorTicks);
                double bufferTailSec = _isExclusiveActuallyActive ? 0.025 : 0.040;
                try
                {
                    long hwBytes = output.GetPosition();
                    if (hwBytes <= 0)
                    {
                        if (active.TryConsumeCommittedAnchor(out long committedTicks, out _, out _))
                        {
                            TimeSpan committed = TimeSpan.FromTicks(committedTicks);
                            Interlocked.Exchange(ref _clockAnchorMediaTicks, committed.Ticks);
                            Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(0.0));
                            Interlocked.Exchange(ref _lastReportedTimeTicks, committed.Ticks);
                            return committed;
                        }

                        if (active.HasPendingSeek || active.IsAwaitingInitialCommit)
                        {
                            Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                            return decoderTime;
                        }

                        // If driver clock stays at 0 even after >400ms decoded ahead while playing, fall back to decoder clock.
                        if (_isPlayingCached && (decoderTime - anchorTime) > TimeSpan.FromMilliseconds(400))
                        {
                            MarkHwClockAnomaly(forceImmediate: true);
                            Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                            return decoderTime;
                        }
                        Interlocked.Exchange(ref _lastReportedTimeTicks, anchorTime.Ticks);
                        return anchorTime;
                    }

                    double hwSec = (double)hwBytes / avgBytes;
                    if (active.TryConsumeCommittedAnchor(out long postSeekTicks, out long postSeekStamp, out double leadSec))
                    {
                        double ageSec = Math.Max(0.0, (double)(Stopwatch.GetTimestamp() - postSeekStamp) / Stopwatch.Frequency);
                        double hwAtReadSec = Math.Max(0.0, hwSec - ageSec);
                        double newAnchorHwSec = hwAtReadSec + bufferTailSec + leadSec;
                        Interlocked.Exchange(ref _clockAnchorMediaTicks, postSeekTicks);
                        Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(newAnchorHwSec));
                        anchorTicks = postSeekTicks;
                        anchorTime = TimeSpan.FromTicks(anchorTicks);
                    }
                    else if (active.HasPendingSeek || active.IsAwaitingInitialCommit)
                    {
                        Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                        return decoderTime;
                    }

                    double anchorHwSec = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _clockAnchorHwSecBits));
                    double elapsedSinceAnchor = Math.Max(0.0, hwSec - anchorHwSec);
                    TimeSpan hwSynced = anchorTime + TimeSpan.FromSeconds(elapsedSinceAnchor);
                    TimeSpan total = active.TotalTime > TimeSpan.Zero ? active.TotalTime : _cachedTotalTime;

                    long prevHwBytes = Interlocked.Read(ref _lastObservedHwBytes);

                    if (_isPlayingCached)
                    {
                        if ((hwBytes < prevHwBytes || hwSec + 0.02 < anchorHwSec) && decoderTime > anchorTime + TimeSpan.FromMilliseconds(250))
                        {
                            // Hardware clock reset (e.g., driver power/pause glitch): re-anchor smoothly to decoder stream.
                            long repairedTicks = Math.Max(0, decoderTime.Ticks - TimeSpan.FromSeconds(bufferTailSec).Ticks);
                            Interlocked.Exchange(ref _clockAnchorMediaTicks, repairedTicks);
                            Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(hwSec));
                            hwSynced = TimeSpan.FromTicks(repairedTicks);
                            _hwClockFailCount = 0;
                        }
                        else if ((decoderTime - hwSynced) > TimeSpan.FromSeconds(0.45))
                        {
                            if (prevHwBytes == hwBytes)
                            {
                                MarkHwClockAnomaly(forceImmediate: false);
                                Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                                return decoderTime;
                            }

                            long repairedTicks = Math.Max(0, decoderTime.Ticks - TimeSpan.FromSeconds(bufferTailSec).Ticks);
                            Interlocked.Exchange(ref _clockAnchorMediaTicks, repairedTicks);
                            Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(hwSec));
                            hwSynced = TimeSpan.FromTicks(repairedTicks);
                        }
                        else if ((hwSynced - decoderTime) > TimeSpan.FromSeconds(0.25)
                                 && (total <= TimeSpan.Zero || total - decoderTime > TimeSpan.FromSeconds(0.5)))
                        {
                            // Output clock cannot run significantly ahead of decoded samples (except brief EOF drain).
                            long repairedTicks = decoderTime.Ticks;
                            Interlocked.Exchange(ref _clockAnchorMediaTicks, repairedTicks);
                            Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(hwSec));
                            hwSynced = decoderTime;
                        }
                        else
                        {
                            _hwClockFailCount = 0;
                        }
                    }

                    Interlocked.Exchange(ref _lastObservedHwBytes, hwBytes);

                    if (total > TimeSpan.Zero && hwSynced > total)
                    {
                        hwSynced = total;
                    }
                    Interlocked.Exchange(ref _lastReportedTimeTicks, hwSynced.Ticks);
                    return hwSynced;
                }
                catch
                {
                    MarkHwClockAnomaly(forceImmediate: true);
                    Interlocked.Exchange(ref _lastReportedTimeTicks, decoderTime.Ticks);
                    return decoderTime;
                }
            }
            finally
            {
                Monitor.Exit(_syncLock);
            }
        }
    }

    private void MarkHwClockAnomaly(bool forceImmediate)
    {
        int next = Interlocked.Increment(ref _hwClockFailCount);
        if (forceImmediate || next >= 3)
        {
            _hwClockBroken = true;
            Interlocked.Exchange(ref _hwClockRetryAtStamp, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2);
        }
    }

    public TimeSpan TotalTime => _cachedTotalTime;

    public double Volume
    {
        get => _volume;
        set
        {
            float safe = double.IsFinite(value) ? (float)value : _volume;
            float clamped = Math.Clamp(safe, 0f, 1f);
            _volume = clamped;
            if (_volumeProvider != null)
            {
                _volumeProvider.Volume = clamped;
            }
        }
    }

    public bool IsEqualizerEnabled
    {
        get => _isEqEnabled;
        set
        {
            _isEqEnabled = value;
            if (_equalizer != null)
            {
                _equalizer.IsEnabled = value;
            }
        }
    }

    public bool IsSoftLimiterEnabled
    {
        get => _isSoftLimiterEnabled;
        set
        {
            _isSoftLimiterEnabled = value;
            if (_softLimiter != null)
            {
                _softLimiter.IsEnabled = value;
            }
        }
    }

    public double CrossfadeSeconds
    {
        get => Volatile.Read(ref _crossfadeSeconds);
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.0, 12.0) : 0.0;
            Volatile.Write(ref _crossfadeSeconds, clamped);
            if (_dualSlotProvider != null)
            {
                _dualSlotProvider.CrossfadeSeconds = clamped;
            }
        }
    }

    public bool UseExclusiveMode => _useExclusiveMode;
    public bool IsExclusiveActuallyActive => _isExclusiveActuallyActive;
    public string? SelectedDeviceId => _selectedDeviceId;

    public void ConfigureAudioSettings(
        string? deviceId,
        bool useExclusiveMode,
        bool isEqEnabled,
        IReadOnlyList<double> eqGains,
        bool isSoftLimiterEnabled,
        double volume,
        double crossfadeSeconds = 0.0)
    {
        _selectedDeviceId = deviceId;
        _useExclusiveMode = useExclusiveMode;
        _isEqEnabled = isEqEnabled;
        _isSoftLimiterEnabled = isSoftLimiterEnabled;
        _volume = double.IsFinite(volume) ? Math.Clamp((float)volume, 0f, 1f) : 0.8f;
        CrossfadeSeconds = crossfadeSeconds;

        int providedCount = eqGains?.Count ?? 0;
        for (int i = 0; i < 10; i++)
        {
            double raw = i < providedCount && double.IsFinite(eqGains![i]) ? eqGains[i] : 0.0;
            _eqGains[i] = Math.Clamp(raw, -12.0, 12.0);
        }

        if (_equalizer != null)
        {
            _equalizer.IsEnabled = _isEqEnabled;
            _equalizer.UpdateAllBands(_eqGains);
        }
        if (_softLimiter != null)
        {
            _softLimiter.IsEnabled = _isSoftLimiterEnabled;
        }
        if (_volumeProvider != null)
        {
            _volumeProvider.Volume = _volume;
        }
    }

    public void SetBandGain(int bandIndex, double gainDb)
    {
        if (bandIndex < 0 || bandIndex >= 10)
            return;

        double safe = double.IsFinite(gainDb) ? gainDb : 0.0;
        double clamped = Math.Clamp(safe, -12.0, 12.0);
        _eqGains[bandIndex] = clamped;
        _equalizer?.UpdateBandGain(bandIndex, clamped);
    }

    public Task<bool> LoadAndPlayAsync(
        string filePath,
        bool autoPlay = true,
        int knownSampleRate = 0,
        int knownBitsPerSample = 0,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(filePath))
            return Task.FromResult(false);

        return Task.Run(() => LoadAndPlay(filePath, autoPlay, knownSampleRate, knownBitsPerSample, cancellationToken), cancellationToken);
    }

    public bool LoadAndPlay(
        string filePath,
        bool autoPlay = true,
        int knownSampleRate = 0,
        int knownBitsPerSample = 0,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(filePath))
            return false;

        long requestVersion = Interlocked.Increment(ref _loadRequestVersion);
        Interlocked.Increment(ref _prepareEpoch);

        bool succeeded = false;
        RunOnMta(() =>
        {
            if (_disposed || cancellationToken.IsCancellationRequested || requestVersion != Interlocked.Read(ref _loadRequestVersion))
                return;

            DecodedAudioStream? decoded = null;
            try
            {
                // Decode off _syncLock so rapid track switches drop stale opens without interrupting active playback.
                decoded = AudioDecoderFactory.Open(filePath, knownSampleRate, knownBitsPerSample);
            }
            catch (Exception ex)
            {
                if (_disposed || cancellationToken.IsCancellationRequested || requestVersion != Interlocked.Read(ref _loadRequestVersion))
                    return;

                StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.Format("StrAudio_OpenFailed", ex.Message));
                return;
            }

            if (_disposed || cancellationToken.IsCancellationRequested || requestVersion != Interlocked.Read(ref _loadRequestVersion))
            {
                try { decoded.Dispose(); } catch { }
                return;
            }

            lock (_syncLock)
            {
                if (_disposed || cancellationToken.IsCancellationRequested || requestVersion != Interlocked.Read(ref _loadRequestVersion))
                {
                    try { decoded.Dispose(); } catch { }
                    return;
                }

                ReleaseOutputAndStreamLocked();
                _currentFilePath = filePath;
                _cachedSourceSampleRate = knownSampleRate;
                _cachedSourceBitsPerSample = knownBitsPerSample;
                succeeded = InitializePipelineWithDecodedLocked(
                    decoded,
                    filePath,
                    TimeSpan.Zero,
                    autoPlay,
                    knownSampleRate,
                    knownBitsPerSample,
                    () => _disposed || cancellationToken.IsCancellationRequested || requestVersion != Interlocked.Read(ref _loadRequestVersion));
            }
        });

        return succeeded;
    }

    /// <summary>
    /// Pre-opens and primes the next track into the engine's standby slot off the UI and audio threads.
    /// Does not recreate output hardware or affect playback; automatically adapts sample rate only when
    /// the prepared track differs from the active output sample rate.
    /// </summary>
    public Task<bool> PrepareNextTrackAsync(
        string filePath,
        long prepareToken,
        int knownSampleRate = 0,
        int knownBitsPerSample = 0,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath))
            return Task.FromResult(false);

        long epoch = Interlocked.Read(ref _prepareEpoch);

        return Task.Run(() =>
        {
            if (_disposed || cancellationToken.IsCancellationRequested || epoch != Interlocked.Read(ref _prepareEpoch))
                return false;

            DualSlotSampleProvider? targetProvider;
            WaveFormat? engineFormat;
            lock (_syncLock)
            {
                if (_disposed || _dualSlotProvider == null || _wasapiOut == null || epoch != Interlocked.Read(ref _prepareEpoch))
                    return false;

                targetProvider = _dualSlotProvider;
                engineFormat = targetProvider.WaveFormat;
            }

            DecodedAudioStream? decoded = null;
            try
            {
                // Decode/open outside _syncLock so UI CurrentTime / Seek / Pause never stall.
                decoded = AudioDecoderFactory.Open(filePath, knownSampleRate, knownBitsPerSample);
                if (_disposed || cancellationToken.IsCancellationRequested || epoch != Interlocked.Read(ref _prepareEpoch))
                {
                    decoded.Dispose();
                    return false;
                }

                TimeSpan total = TimeSpan.Zero;
                try { total = decoded.Reader.TotalTime; } catch { }

                var slot = new TrackSlot(
                    filePath,
                    prepareToken,
                    decoded,
                    TimeSpan.Zero,
                    total,
                    engineFormat,
                    targetProvider.RetireFromAudioThread);
                decoded = null;

                lock (_syncLock)
                {
                    if (_disposed ||
                        cancellationToken.IsCancellationRequested ||
                        !ReferenceEquals(_dualSlotProvider, targetProvider) ||
                        _wasapiOut == null ||
                        epoch != Interlocked.Read(ref _prepareEpoch))
                    {
                        slot.Dispose();
                        return false;
                    }

                    targetProvider.SetPreparedSlot(slot);
                    return true;
                }
            }
            catch (Exception ex)
            {
                try { decoded?.Dispose(); } catch { }
                Trace.WriteLine($"[AudioEngine] PrepareNextTrackAsync failed for '{filePath}': {ex.Message}");
                return false;
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Invalidates any pre-opened standby slot and aborts any in-flight preparation for prior epochs.
    /// </summary>
    public void InvalidatePreparedTrack()
    {
        Interlocked.Increment(ref _prepareEpoch);
        _dualSlotProvider?.ClearPreparedSlot();
    }

    public void SwitchOutputConfiguration(string? deviceId, bool useExclusiveMode)
    {
        _ = SwitchOutputConfigurationAsync(deviceId, useExclusiveMode);
    }

    public Task SwitchOutputConfigurationAsync(string? deviceId, bool useExclusiveMode)
    {
        if (_disposed)
            return Task.CompletedTask;

        Interlocked.Increment(ref _loadRequestVersion);
        Interlocked.Increment(ref _prepareEpoch);

        lock (_switchQueueLock)
        {
            _pendingSwitchDeviceId = deviceId;
            _pendingSwitchExclusiveMode = useExclusiveMode;
            Interlocked.Increment(ref _switchRequestVersion);
        }

        if (Interlocked.CompareExchange(ref _isSwitchingOutput, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(DrainOutputSwitchQueue);
    }

    private void DrainOutputSwitchQueue()
    {
        try
        {
            while (!_disposed)
            {
                string? targetDeviceId;
                bool targetExclusive;
                long reqVersion;
                lock (_switchQueueLock)
                {
                    targetDeviceId = _pendingSwitchDeviceId;
                    targetExclusive = _pendingSwitchExclusiveMode;
                    reqVersion = Volatile.Read(ref _switchRequestVersion);
                }

                bool IsStale() => _disposed || Volatile.Read(ref _switchRequestVersion) != reqVersion;

                // Phase 1: Snapshot resume state and detach old pipeline under _syncLock (microseconds only).
                WasapiPlayer? oldOutput = null;
                DualSlotSampleProvider? oldDualSlot = null;
                string? resumePath;
                TimeSpan resumePos;
                bool resumeWasPlaying;
                int resumeRate;
                int resumeBits;
                bool prevExclusive;

                lock (_syncLock)
                {
                    if (IsStale())
                        continue;

                    prevExclusive = _isExclusiveActuallyActive || _useExclusiveMode;
                    _selectedDeviceId = targetDeviceId;
                    _useExclusiveMode = targetExclusive;

                    if (!_hasSwitchResumeSnapshot)
                    {
                        if (_dualSlotProvider != null && !string.IsNullOrWhiteSpace(_currentFilePath))
                        {
                            _hasSwitchResumeSnapshot = true;
                            _switchResumePath = _currentFilePath;
                            _switchResumePosition = CurrentTime;
                            _switchResumeWasPlaying = _wasapiOut?.PlaybackState == PlaybackState.Playing;
                            _switchResumeRate = _cachedSourceSampleRate;
                            _switchResumeBits = _cachedSourceBitsPerSample;
                            _switchPrevExclusive = prevExclusive;
                        }
                        else
                        {
                            _isExclusiveActuallyActive = false;
                            PublishStatusLocked(null, null);
                            lock (_switchQueueLock)
                            {
                                if (reqVersion == Volatile.Read(ref _switchRequestVersion))
                                {
                                    Interlocked.Exchange(ref _isSwitchingOutput, 0);
                                    return;
                                }
                            }
                            continue;
                        }
                    }

                    resumePath = _switchResumePath;
                    resumePos = _switchResumePosition;
                    resumeWasPlaying = _switchResumeWasPlaying;
                    resumeRate = _switchResumeRate;
                    resumeBits = _switchResumeBits;
                    prevExclusive = _switchPrevExclusive;

                    (oldOutput, oldDualSlot) = DetachOutputAndStreamLocked();
                    _currentFilePath = resumePath;
                    _cachedSourceSampleRate = resumeRate;
                    _cachedSourceBitsPerSample = resumeBits;
                }

                // Phase 2: Teardown old WASAPI player and stream OUTSIDE _syncLock with bounded timeout
                // so a hung USB DAC PlayThread.Join() can NEVER permanently deadlock LoadAndPlay/Seek/Pause.
                bool cleanTeardown = true;
                if (oldOutput != null)
                {
                    cleanTeardown = StopAndDisposePlayerBounded(oldOutput, 1800);
                }
                if (oldDualSlot != null)
                {
                    try { oldDualSlot.Dispose(); } catch { }
                }

                if (!cleanTeardown)
                {
                    Trace.WriteLine("[AudioEngine] Old WasapiPlayer teardown timed out; forcing Shared mode fallback.");
                    StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.GetString("StrAudio_ReleaseTimeoutFallback"));
                    targetExclusive = false;
                    _switchPrevExclusive = false;
                }

                if (IsStale())
                    continue;

                if (string.IsNullOrWhiteSpace(resumePath))
                {
                    lock (_syncLock)
                    {
                        if (!IsStale())
                        {
                            _isExclusiveActuallyActive = false;
                            PublishStatusLocked(null, null);
                        }
                    }
                    lock (_switchQueueLock)
                    {
                        if (reqVersion == Volatile.Read(ref _switchRequestVersion))
                        {
                            _hasSwitchResumeSnapshot = false;
                            _switchResumePath = null;
                            Interlocked.Exchange(ref _isSwitchingOutput, 0);
                            return;
                        }
                    }
                    continue;
                }

                // Brief settle window when transitioning into or out of Exclusive mode so audiodg.exe / USB DAC
                // firmware finishes releasing the endpoint before opening the next mode.
                if (prevExclusive || targetExclusive)
                {
                    Thread.Sleep(80);
                    if (IsStale())
                        continue;
                }

                // Phase 3: Open decoder, build DSP chain, and initialize WASAPI endpoint OUTSIDE _syncLock.
                DecodedAudioStream? decoded = null;
                DualSlotSampleProvider? newDualSlot = null;
                MMDevice? device = null;
                WasapiPlayer? newOutput = null;
                bool initSucceeded = false;
                bool exclusiveActive = false;
                bool effectiveExclusiveSetting = targetExclusive;
                int actualRate = 0;
                int actualBits = 0;
                TimeSpan total = TimeSpan.Zero;
                TimeSpan effectiveStart = TimeSpan.Zero;
                EqualizerSampleProvider? eq = null;
                SoftLimiterSampleProvider? limiter = null;
                VolumeSampleProvider? volume = null;
                TrackSlot? initialSlot = null;
                string? deviceEndpointId = null;
                string? deviceName = null;

                try
                {
                    decoded = AudioDecoderFactory.Open(resumePath, resumeRate, resumeBits);
                    if (IsStale())
                        continue;

                    try { total = decoded.Reader.TotalTime; } catch { }
                    TimeSpan clampedStart = (resumePos > TimeSpan.Zero && (total <= TimeSpan.Zero || resumePos < total))
                        ? resumePos
                        : TimeSpan.Zero;
                    effectiveStart = clampedStart > TimeSpan.Zero
                        ? PrimeAndPositionStream(decoded, clampedStart)
                        : TimeSpan.Zero;

                    int engineRate = decoded.SampleProvider.WaveFormat.SampleRate > 0
                        ? decoded.SampleProvider.WaveFormat.SampleRate
                        : (decoded.SourceSampleRate > 0 ? decoded.SourceSampleRate : 44100);
                    WaveFormat engineFormat = WaveFormat.CreateIeeeFloatWaveFormat(engineRate, 2);

                    DualSlotSampleProvider? slotRef = null;
                    initialSlot = new TrackSlot(
                        resumePath,
                        prepareToken: 0,
                        decoded,
                        effectiveStart,
                        total,
                        engineFormat,
                        item => slotRef?.RetireFromAudioThread(item));
                    decoded = null;

                    newDualSlot = new DualSlotSampleProvider(engineFormat, initialSlot, CrossfadeSeconds, OnSlotPromotedFromAudioThread);
                    slotRef = newDualSlot;
                    eq = new EqualizerSampleProvider(newDualSlot, _eqGains, _isEqEnabled);
                    limiter = new SoftLimiterSampleProvider(eq, _isSoftLimiterEnabled);
                    volume = new VolumeSampleProvider(limiter) { Volume = _volume };

                    if (IsStale())
                        continue;

                    device = WasapiDeviceEnumerator.ResolveDevice(targetDeviceId);
                    if (device == null)
                    {
                        lock (_syncLock)
                        {
                            if (!IsStale())
                            {
                                _currentFilePath = null;
                                _isExclusiveActuallyActive = false;
                                PublishStatusLocked(null, null);
                            }
                        }
                        StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.GetString("StrAudio_NoDevice"));
                        PlaybackStateChanged?.Invoke(this, false);
                        lock (_switchQueueLock)
                        {
                            if (reqVersion == Volatile.Read(ref _switchRequestVersion))
                            {
                                _hasSwitchResumeSnapshot = false;
                                _switchResumePath = null;
                                Interlocked.Exchange(ref _isSwitchingOutput, 0);
                                return;
                            }
                        }
                        continue;
                    }

                    deviceEndpointId = device.ID;
                    deviceName = device.FriendlyName;

                    (newOutput, exclusiveActive, actualRate, actualBits, effectiveExclusiveSetting) =
                        CreateAndInitWasapiOutCore(device, volume, initialSlot.SourceSampleRate, targetExclusive, IsStale);

                    if (IsStale())
                        continue;

                    initSucceeded = true;
                }
                catch (Exception ex)
                {
                    if (!IsStale())
                    {
                        Trace.WriteLine($"[AudioEngine] Output switch init failed: {ex.Message}");
                        StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.Format("StrAudio_SwitchFailed", ex.Message));
                        PlaybackStateChanged?.Invoke(this, false);
                    }
                }
                finally
                {
                    if (!initSucceeded)
                    {
                        if (newOutput != null)
                        {
                            _ = StopAndDisposePlayerBounded(newOutput, 1200);
                            newOutput = null;
                        }
                        if (newDualSlot != null)
                        {
                            try { newDualSlot.Dispose(); } catch { }
                            newDualSlot = null;
                        }
                        try { decoded?.Dispose(); } catch { }
                    }
                    try { device?.Dispose(); } catch { }
                }

                if (!initSucceeded)
                {
                    if (IsStale())
                        continue;

                    lock (_switchQueueLock)
                    {
                        if (reqVersion == Volatile.Read(ref _switchRequestVersion))
                        {
                            _hasSwitchResumeSnapshot = false;
                            _switchResumePath = null;
                            Interlocked.Exchange(ref _isSwitchingOutput, 0);
                            return;
                        }
                    }
                    continue;
                }

                // Phase 4: Commit newly initialized pipeline under _syncLock (microseconds only).
                bool committed = false;
                lock (_syncLock)
                {
                    if (!IsStale() && newOutput != null && newDualSlot != null && initialSlot != null)
                    {
                        _selectedDeviceId = targetDeviceId;
                        _useExclusiveMode = effectiveExclusiveSetting;
                        _dualSlotProvider = newDualSlot;
                        _cachedSourceSampleRate = initialSlot.SourceSampleRate;
                        _cachedSourceBitsPerSample = initialSlot.SourceBitsPerSample;
                        _equalizer = eq;
                        _softLimiter = limiter;
                        _volumeProvider = volume;
                        _cachedTotalTime = total;
                        _currentFilePath = resumePath;

                        _wasapiOut = newOutput;
                        _wasapiOut.PlaybackStopped += OnWasapiPlaybackStopped;
                        _activeEndpointId = deviceEndpointId;
                        _activeDeviceName = deviceName;
                        _activeActualRate = actualRate;
                        _activeActualBits = actualBits;
                        _isExclusiveActuallyActive = exclusiveActive;
                        _isLoadedCached = true;

                        long hwBytesPerSec = newOutput.OutputWaveFormat?.AverageBytesPerSecond ?? 0;
                        Interlocked.Exchange(ref _hwAvgBytesPerSec, hwBytesPerSec);
                        Interlocked.Exchange(ref _clockAnchorMediaTicks, effectiveStart.Ticks);
                        Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(0.0));
                        Interlocked.Exchange(ref _lastReportedTimeTicks, effectiveStart.Ticks);
                        _hwClockBroken = hwBytesPerSec <= 0;
                        _hwClockFailCount = 0;

                        PublishStatusLocked(initialSlot.CurrentStream, deviceName, actualRate, actualBits);

                        if (resumeWasPlaying)
                        {
                            _wasapiOut.Play();
                            _isPlayingCached = true;
                            PlaybackStateChanged?.Invoke(this, true);
                        }
                        else
                        {
                            _isPlayingCached = false;
                            PlaybackStateChanged?.Invoke(this, false);
                        }

                        _switchPrevExclusive = exclusiveActive || effectiveExclusiveSetting;
                        committed = true;
                    }
                }

                if (!committed)
                {
                    if (newOutput != null) _ = StopAndDisposePlayerBounded(newOutput, 1200);
                    if (newDualSlot != null) { try { newDualSlot.Dispose(); } catch { } }
                    continue;
                }

                // Atomically verify no newer switch arrived before relinquishing the drain worker.
                lock (_switchQueueLock)
                {
                    if (reqVersion == Volatile.Read(ref _switchRequestVersion))
                    {
                        _hasSwitchResumeSnapshot = false;
                        _switchResumePath = null;
                        Interlocked.Exchange(ref _isSwitchingOutput, 0);
                        return;
                    }
                }
            }
        }
        finally
        {
            lock (_switchQueueLock)
            {
                if (Interlocked.CompareExchange(ref _isSwitchingOutput, 0, 1) == 1)
                {
                    _hasSwitchResumeSnapshot = false;
                    _switchResumePath = null;
                }
            }
        }
    }

    public void Play()
    {
        RunOnMta(() =>
        {
            lock (_syncLock)
            {
                if (_wasapiOut == null)
                    return;

                _wasapiOut.Play();
                _isPlayingCached = true;
                PlaybackStateChanged?.Invoke(this, true);
            }
        });
    }

    public void Pause()
    {
        RunOnMta(() =>
        {
            lock (_syncLock)
            {
                if (_wasapiOut == null)
                    return;

                _wasapiOut.Pause();
                _isPlayingCached = false;
                PlaybackStateChanged?.Invoke(this, false);
            }
        });
    }

    public void TogglePlayPause()
    {
        RunOnMta(() =>
        {
            lock (_syncLock)
            {
                if (_wasapiOut == null)
                    return;

                if (_wasapiOut.PlaybackState == PlaybackState.Playing)
                {
                    _wasapiOut.Pause();
                    _isPlayingCached = false;
                    PlaybackStateChanged?.Invoke(this, false);
                }
                else
                {
                    _wasapiOut.Play();
                    _isPlayingCached = true;
                    PlaybackStateChanged?.Invoke(this, true);
                }
            }
        });
    }

    public void Seek(TimeSpan position)
    {
        RunOnMta(() => SeekCore(position));
    }

    public Task SeekAsync(TimeSpan position)
    {
        if (_disposed)
            return Task.CompletedTask;

        TimeSpan total = _cachedTotalTime;
        TimeSpan maxSeek = total > TimeSpan.FromMilliseconds(250)
            ? total - TimeSpan.FromMilliseconds(250)
            : TimeSpan.Zero;
        TimeSpan clamped = position < TimeSpan.Zero
            ? TimeSpan.Zero
            : (total > TimeSpan.Zero && position > maxSeek ? maxSeek : position);

        Interlocked.Exchange(ref _lastReportedTimeTicks, clamped.Ticks);
        Interlocked.Exchange(ref _latestQueuedSeekTicks, clamped.Ticks);

        // Coalesce rapid scrub/seek requests so every queued target is guaranteed to be processed or superseded.
        lock (_seekQueueLock)
        {
            if (_activeSeekTask == null || _activeSeekTask.IsCompleted)
            {
                Volatile.Write(ref _isDrainingSeek, 1);
                _activeSeekTask = Task.Run(DrainSeekQueue);
            }
            return _activeSeekTask;
        }
    }

    private void DrainSeekQueue()
    {
        try
        {
            while (!_disposed)
            {
                long nextTicks = Interlocked.Exchange(ref _latestQueuedSeekTicks, -1);
                if (nextTicks < 0)
                {
                    lock (_seekQueueLock)
                    {
                        if (Interlocked.Read(ref _latestQueuedSeekTicks) < 0)
                        {
                            Volatile.Write(ref _isDrainingSeek, 0);
                            _activeSeekTask = null;
                            break;
                        }
                    }
                    continue;
                }

                SeekCore(TimeSpan.FromTicks(nextTicks));
            }
        }
        finally
        {
            lock (_seekQueueLock)
            {
                Volatile.Write(ref _isDrainingSeek, 0);
                _activeSeekTask = null;
            }
        }
    }

    private void SeekCore(TimeSpan position)
    {
        if (_disposed)
            return;

        Interlocked.Increment(ref _prepareEpoch);
        lock (_syncLock)
        {
            DualSlotSampleProvider? provider = _dualSlotProvider;
            TrackSlot? activeSlot = provider?.ActiveSlot;
            if (_disposed || provider == null || activeSlot == null)
                return;

            provider.ClearPreparedSlot();
            provider.RequestCancelCrossfade();

            bool wasPlaying = _wasapiOut?.PlaybackState == PlaybackState.Playing;
            TimeSpan total = activeSlot.TotalTime > TimeSpan.Zero ? activeSlot.TotalTime : _cachedTotalTime;
            _cachedTotalTime = total;
            TimeSpan maxSeek = total > TimeSpan.FromMilliseconds(250)
                ? total - TimeSpan.FromMilliseconds(250)
                : TimeSpan.Zero;
            TimeSpan target = position < TimeSpan.Zero
                ? TimeSpan.Zero
                : (total > TimeSpan.Zero && position > maxSeek ? maxSeek : position);

            if ((_wasapiOut?.PlaybackState == PlaybackState.Stopped || _wasapiOut?.PlaybackState == PlaybackState.Paused)
                && !string.IsNullOrWhiteSpace(_currentFilePath))
            {
                string path = _currentFilePath;
                int rate = _cachedSourceSampleRate;
                int bits = _cachedSourceBitsPerSample;
                ReleaseOutputAndStreamLocked();
                InitializePipelineLocked(path, target, autoPlay: false, rate, bits);
                return;
            }

            // Windows MediaFoundationReader (FLAC/M4A/AAC/WMA) can deadlock inside IMFSourceReader::ReadSample
            // if repositioned repeatedly on the same instance; open a clean fresh instance on seek instead.
            // Defer hardware-clock re-anchoring until TrackSlot.Read() actually commits sample 0
            // on the audio thread so decoder open/prime latency never shifts the clock ahead.
            DecodedAudioStream current = activeSlot.CurrentStream;
            if (current.Reader is MediaFoundationReader && !string.IsNullOrWhiteSpace(_currentFilePath))
            {
                try
                {
                    DecodedAudioStream fresh = AudioDecoderFactory.Open(
                        _currentFilePath,
                        _cachedSourceSampleRate,
                        _cachedSourceBitsPerSample);

                    if (fresh.SampleProvider.WaveFormat.SampleRate == current.SampleProvider.WaveFormat.SampleRate &&
                        fresh.SampleProvider.WaveFormat.Channels == current.SampleProvider.WaveFormat.Channels)
                    {
                        TimeSpan aligned = PrimeAndPositionStream(fresh, target);
                        Interlocked.Exchange(ref _clockAnchorMediaTicks, aligned.Ticks);
                        Interlocked.Exchange(ref _lastReportedTimeTicks, aligned.Ticks);
                        activeSlot.QueueStreamSwap(fresh, aligned);
                        return;
                    }

                    fresh.Dispose();
                }
                catch
                {
                    // Fall back to full pipeline rebuild if clean stream open fails.
                }

                string path = _currentFilePath;
                int rate = _cachedSourceSampleRate;
                int bits = _cachedSourceBitsPerSample;
                ReleaseOutputAndStreamLocked();
                InitializePipelineLocked(path, target, autoPlay: wasPlaying, rate, bits);
                return;
            }

            Interlocked.Exchange(ref _clockAnchorMediaTicks, target.Ticks);
            Interlocked.Exchange(ref _lastReportedTimeTicks, target.Ticks);
            activeSlot.RequestSeek(target);
        }
    }

    public Task StopAndUnloadAsync()
    {
        Interlocked.Exchange(ref _latestQueuedSeekTicks, -1);
        return Task.Run(StopAndUnload);
    }

    public void StopAndUnload()
    {
        Interlocked.Increment(ref _loadRequestVersion);
        RunOnMta(() =>
        {
            lock (_syncLock)
            {
                _currentFilePath = null;
                ReleaseOutputAndStreamLocked();
                _isExclusiveActuallyActive = false;
                _isPlayingCached = false;
                PlaybackStateChanged?.Invoke(this, false);
                PublishStatusLocked(null, null);
            }
        });
    }

    private static void RunOnMta(Action action)
    {
        // Keep all MediaFoundationReader & WasapiOut COM calls in MTA so PlayThread never deadlocks marshaling back to STA.
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            action();
            return;
        }

        Task.Run(action).GetAwaiter().GetResult();
    }

    private static TimeSpan PrimeAndPositionStream(DecodedAudioStream stream, TimeSpan target)
    {
        if (target <= TimeSpan.Zero)
            return TimeSpan.Zero;

        try
        {
            if (stream.Reader is MediaFoundationReader)
            {
                // MediaFoundationReader (FLAC/M4A/AAC) ignores SetCurrentPosition if no sample
                // has been pulled yet. Pull a tiny prime slice, seek, then flush the initial packet.
                int ch = Math.Max(1, stream.SampleProvider.WaveFormat.Channels);
                float[] prime = new float[ch * 64];
                _ = stream.SampleProvider.Read(prime);
                stream.Reader.CurrentTime = target;
                float[] flush = new float[ch * 4608];
                _ = stream.SampleProvider.Read(flush);
                TimeSpan actual = stream.Reader.CurrentTime;
                return actual >= TimeSpan.Zero ? actual : target;
            }

            stream.Reader.CurrentTime = target;
            TimeSpan landed = stream.Reader.CurrentTime;
            return landed >= TimeSpan.Zero ? landed : target;
        }
        catch
        {
            return target;
        }
    }

    private void InitializePipelineLocked(
        string filePath,
        TimeSpan startPosition,
        bool autoPlay,
        int knownSampleRate = 0,
        int knownBitsPerSample = 0,
        Func<bool>? shouldAbort = null,
        bool preserveCurrentPathOnAbort = false)
    {
        if (_disposed || shouldAbort?.Invoke() == true)
            return;

        DecodedAudioStream? decoded = null;
        try
        {
            decoded = AudioDecoderFactory.Open(filePath, knownSampleRate, knownBitsPerSample);
        }
        catch (Exception ex)
        {
            ReleaseOutputAndStreamLocked();
            _currentFilePath = null;
            _isExclusiveActuallyActive = false;
            _isPlayingCached = false;
            PublishStatusLocked(null, null);
            PlaybackStateChanged?.Invoke(this, false);
            StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.Format("StrAudio_OpenFailed", ex.Message));
            return;
        }

        _ = InitializePipelineWithDecodedLocked(
            decoded,
            filePath,
            startPosition,
            autoPlay,
            knownSampleRate,
            knownBitsPerSample,
            shouldAbort,
            preserveCurrentPathOnAbort);
    }

    private bool InitializePipelineWithDecodedLocked(
        DecodedAudioStream? decoded,
        string filePath,
        TimeSpan startPosition,
        bool autoPlay,
        int knownSampleRate = 0,
        int knownBitsPerSample = 0,
        Func<bool>? shouldAbort = null,
        bool preserveCurrentPathOnAbort = false)
    {
        if (_disposed || decoded == null || shouldAbort?.Invoke() == true)
        {
            try { decoded?.Dispose(); } catch { }
            return false;
        }

        MMDevice? device = null;
        try
        {
            TimeSpan total = TimeSpan.Zero;
            try { total = decoded.Reader.TotalTime; } catch { }
            _cachedTotalTime = total;

            TimeSpan clampedStart = TimeSpan.Zero;
            if (startPosition > TimeSpan.Zero && (total <= TimeSpan.Zero || startPosition < total))
            {
                clampedStart = startPosition;
            }

            // Strict DSP chain order (dual-slot 32-bit float provider -> EQ -> Soft Limiter -> Volume):
            TimeSpan effectiveStart = clampedStart > TimeSpan.Zero
                ? PrimeAndPositionStream(decoded, clampedStart)
                : TimeSpan.Zero;

            int engineRate = decoded.SampleProvider.WaveFormat.SampleRate > 0
                ? decoded.SampleProvider.WaveFormat.SampleRate
                : (decoded.SourceSampleRate > 0 ? decoded.SourceSampleRate : 44100);
            WaveFormat engineFormat = WaveFormat.CreateIeeeFloatWaveFormat(engineRate, 2);

            DualSlotSampleProvider? dualSlot = null;
            var initialSlot = new TrackSlot(
                filePath,
                prepareToken: 0,
                decoded,
                effectiveStart,
                total,
                engineFormat,
                item => dualSlot?.RetireFromAudioThread(item));
            decoded = null; // Ownership transferred to initialSlot.

            dualSlot = new DualSlotSampleProvider(engineFormat, initialSlot, CrossfadeSeconds, OnSlotPromotedFromAudioThread);
            var eq = new EqualizerSampleProvider(dualSlot, _eqGains, _isEqEnabled);
            var limiter = new SoftLimiterSampleProvider(eq, _isSoftLimiterEnabled);
            var volume = new VolumeSampleProvider(limiter) { Volume = _volume };

            _dualSlotProvider = dualSlot;
            _cachedSourceSampleRate = initialSlot.SourceSampleRate;
            _cachedSourceBitsPerSample = initialSlot.SourceBitsPerSample;
            _equalizer = eq;
            _softLimiter = limiter;
            _volumeProvider = volume;

            if (shouldAbort?.Invoke() == true)
            {
                ReleaseOutputAndStreamLocked();
                _currentFilePath = null;
                return false;
            }

            device = WasapiDeviceEnumerator.ResolveDevice(_selectedDeviceId);
            if (device == null)
            {
                ReleaseOutputAndStreamLocked();
                _currentFilePath = null;
                PublishStatusLocked(null, null);
                StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.GetString("StrAudio_NoDevice"));
                PlaybackStateChanged?.Invoke(this, false);
                return false;
            }

            if (_disposed || shouldAbort?.Invoke() == true)
            {
                ReleaseOutputAndStreamLocked();
                if (!preserveCurrentPathOnAbort)
                {
                    _currentFilePath = null;
                }
                return false;
            }

            (WasapiPlayer output, bool exclusiveActive, int actualRate, int actualBits) =
                CreateAndInitWasapiOut(device, volume, _cachedSourceSampleRate);

            _wasapiOut = output;
            _wasapiOut.PlaybackStopped += OnWasapiPlaybackStopped;
            _activeEndpointId = device.ID;
            _activeDeviceName = device.FriendlyName;
            _activeActualRate = actualRate;
            _activeActualBits = actualBits;
            _isExclusiveActuallyActive = exclusiveActive;

            if (_disposed || shouldAbort?.Invoke() == true)
            {
                ReleaseOutputAndStreamLocked();
                if (!preserveCurrentPathOnAbort)
                {
                    _currentFilePath = null;
                }
                _isExclusiveActuallyActive = false;
                return false;
            }

            _isLoadedCached = true;

            long hwBytesPerSec = output.OutputWaveFormat?.AverageBytesPerSecond ?? 0;
            Interlocked.Exchange(ref _hwAvgBytesPerSec, hwBytesPerSec);
            Interlocked.Exchange(ref _clockAnchorMediaTicks, effectiveStart.Ticks);
            Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(0.0));
            Interlocked.Exchange(ref _lastReportedTimeTicks, effectiveStart.Ticks);
            _hwClockBroken = hwBytesPerSec <= 0;
            _hwClockFailCount = 0;

            PublishStatusLocked(initialSlot.CurrentStream, device.FriendlyName, actualRate, actualBits);

            if (autoPlay)
            {
                _wasapiOut.Play();
                _isPlayingCached = true;
                PlaybackStateChanged?.Invoke(this, true);
            }
            else
            {
                _isPlayingCached = false;
                PlaybackStateChanged?.Invoke(this, false);
            }

            return true;
        }
        catch (Exception ex)
        {
            decoded?.Dispose();
            ReleaseOutputAndStreamLocked();
            _currentFilePath = null;
            _isExclusiveActuallyActive = false;
            _isPlayingCached = false;
            PublishStatusLocked(null, null);
            PlaybackStateChanged?.Invoke(this, false);
            StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.Format("StrAudio_OpenFailed", ex.Message));
            return false;
        }
        finally
        {
            try { decoded?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
        }
    }

    private (WasapiPlayer Output, bool ExclusiveActive, int ActualRate, int ActualBits) CreateAndInitWasapiOut(
        MMDevice device,
        ISampleProvider floatChain,
        int preferredRate)
    {
        (WasapiPlayer output, bool exclusiveActive, int actualRate, int actualBits, bool effectiveExclusive) =
            CreateAndInitWasapiOutCore(device, floatChain, preferredRate, _useExclusiveMode, shouldAbort: null);
        _useExclusiveMode = effectiveExclusive;
        return (output, exclusiveActive, actualRate, actualBits);
    }

    private (WasapiPlayer Output, bool ExclusiveActive, int ActualRate, int ActualBits, bool EffectiveExclusive) CreateAndInitWasapiOutCore(
        MMDevice device,
        ISampleProvider floatChain,
        int preferredRate,
        bool requestExclusive,
        Func<bool>? shouldAbort)
    {
        bool effectiveExclusive = requestExclusive;
        if (requestExclusive)
        {
            if (shouldAbort?.Invoke() != true)
            {
                var exclusiveAttempt = TryInitExclusive(device, floatChain, preferredRate, shouldAbort);
                if (exclusiveAttempt != null)
                {
                    return (exclusiveAttempt.Value.Output, exclusiveAttempt.Value.ExclusiveActive, exclusiveAttempt.Value.ActualRate, exclusiveAttempt.Value.ActualBits, true);
                }
            }

            if (shouldAbort?.Invoke() == true)
            {
                throw new OperationCanceledException("Output switch superseded by a newer request.");
            }

            // Friendly automatic fallback to WASAPI Shared mode.
            effectiveExclusive = false;
            StatusMessageRaised?.Invoke(
                this,
                Services.LocalizationService.Instance.GetString("StrAudio_ExclusiveFallback"));
        }

        // Shared mode: polling-driven scheduling matches prior useEventSync: false behavior to avoid missed OS event wakeups across Pause/Seek/Stop transitions.
        var sharedOut = new WasapiPlayerBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithPollingSync()
            .WithLatency(60)
            .Build();
        try
        {
            sharedOut.Init(floatChain);
            using AudioClient audioClient = device.CreateAudioClient();
            int mixRate = audioClient.MixFormat.SampleRate;
            int mixBits = audioClient.MixFormat.BitsPerSample;
            return (sharedOut, false, mixRate, mixBits, effectiveExclusive);
        }
        catch
        {
            _ = StopAndDisposePlayerBounded(sharedOut, 1200);
            throw;
        }
    }

    private static (WasapiPlayer Output, bool ExclusiveActive, int ActualRate, int ActualBits)? TryInitExclusive(
        MMDevice device,
        ISampleProvider floatChain,
        int preferredRate,
        Func<bool>? shouldAbort)
    {
        int sourceRate = floatChain.WaveFormat.SampleRate;
        var supportedCandidates = new List<(IWaveProvider Provider, int Rate, int Bits)>();

        // Probe supported formats with a short-lived AudioClient and DISPOSE it BEFORE calling WasapiPlayer.Init(),
        // avoiding double-open IAudioClient conflicts/deadlocks on strict USB DAC drivers (e.g. TANCHJIM-ONE DSP).
        try
        {
            using AudioClient probeClient = device.CreateAudioClient();
            int mixRate = probeClient.MixFormat.SampleRate;

            var candidateRates = new List<int> { sourceRate };
            if (preferredRate > 0 && !candidateRates.Contains(preferredRate))
                candidateRates.Add(preferredRate);
            if (mixRate > 0 && !candidateRates.Contains(mixRate))
                candidateRates.Add(mixRate);

            foreach (int targetRate in candidateRates)
            {
                if (shouldAbort?.Invoke() == true)
                    return null;

                ISampleProvider rateMatched = targetRate == sourceRate
                    ? floatChain
                    : new WdlResamplingSampleProvider(floatChain, targetRate);

                (IWaveProvider Provider, int Bits)[] candidates =
                [
                    (new SampleToWaveProvider24(rateMatched), 24),
                    (new SampleToWaveProvider16(rateMatched), 16),
                    (new SampleToWaveProvider(rateMatched), 32)
                ];

                foreach ((IWaveProvider provider, int bits) in candidates)
                {
                    try
                    {
                        if (probeClient.IsFormatSupported(AudioClientShareMode.Exclusive, provider.WaveFormat))
                        {
                            supportedCandidates.Add((provider, targetRate, bits));
                        }
                    }
                    catch
                    {
                        // Ignore format probe failures on strict drivers.
                    }
                }
            }
        }
        catch
        {
            // Fall through to primary adapter direct Init attempts.
        }

        foreach ((IWaveProvider provider, int targetRate, int bits) in supportedCandidates)
        {
            if (shouldAbort?.Invoke() == true)
                return null;

            WasapiPlayer? exclusiveOut = null;
            try
            {
                exclusiveOut = new WasapiPlayerBuilder()
                    .WithDevice(device)
                    .WithExclusiveMode()
                    .WithEventSync()
                    .WithLatency(50)
                    .Build();
                exclusiveOut.Init(provider);
                return (exclusiveOut, true, targetRate, bits);
            }
            catch
            {
                if (exclusiveOut != null) _ = StopAndDisposePlayerBounded(exclusiveOut, 1000);
            }
        }

        // Fallback explicit Init only on the primary rate for strict drivers that reject IsFormatSupported probes.
        (IWaveProvider Provider, int Bits)[] primaryAdapters =
        [
            (new SampleToWaveProvider24(floatChain), 24),
            (new SampleToWaveProvider16(floatChain), 16)
        ];
        foreach ((IWaveProvider provider, int bits) in primaryAdapters)
        {
            if (shouldAbort?.Invoke() == true)
                return null;

            WasapiPlayer? exclusiveOut = null;
            try
            {
                exclusiveOut = new WasapiPlayerBuilder()
                    .WithDevice(device)
                    .WithExclusiveMode()
                    .WithEventSync()
                    .WithLatency(50)
                    .Build();
                exclusiveOut.Init(provider);
                return (exclusiveOut, true, sourceRate, bits);
            }
            catch
            {
                if (exclusiveOut != null) _ = StopAndDisposePlayerBounded(exclusiveOut, 1000);
            }
        }

        return null;
    }

    private void OnWasapiPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed)
            return;

        if (_suppressPlaybackStopped)
        {
            _isPlayingCached = false;
            return;
        }

        TimeSpan total = _cachedTotalTime;
        TimeSpan approxTime = TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _lastReportedTimeTicks)));
        TrackSlot? snapshotSlot = _dualSlotProvider?.ActiveSlot;
        if (snapshotSlot != null)
        {
            if (snapshotSlot.TotalTime > TimeSpan.Zero)
                total = snapshotSlot.TotalTime;
            if (snapshotSlot.LastKnownTime > approxTime)
                approxTime = snapshotSlot.LastKnownTime;
        }

        bool lockAcquired = false;
        bool reachedEnd = false;
        bool isManualPause = false;

        if (Monitor.TryEnter(_syncLock, 250))
        {
            lockAcquired = true;
            try
            {
                if (_suppressPlaybackStopped || _disposed)
                {
                    _isPlayingCached = false;
                    return;
                }

                isManualPause = _wasapiOut?.PlaybackState == PlaybackState.Paused;
                TrackSlot? activeSlot = _dualSlotProvider?.ActiveSlot;
                DecodedAudioStream? currentStream = activeSlot?.CurrentStream;
                if (currentStream != null && !isManualPause)
                {
                    try
                    {
                        var reader = currentStream.Reader;
                        TimeSpan readerTime = reader.CurrentTime;
                        TimeSpan readerTotal = activeSlot!.TotalTime > TimeSpan.Zero
                            ? activeSlot.TotalTime
                            : (total > TimeSpan.Zero ? total : reader.TotalTime);
                        bool nearTimeEnd = readerTotal > TimeSpan.Zero && readerTime >= readerTotal - TimeSpan.FromMilliseconds(450);
                        bool nearByteEnd = reader is not MediaFoundationReader && reader.Length > 0 &&
                                           reader.Position >= reader.Length - Math.Max(1, reader.WaveFormat.AverageBytesPerSecond / 4);
                        reachedEnd = nearTimeEnd || nearByteEnd;
                    }
                    catch
                    {
                        reachedEnd = total > TimeSpan.Zero && approxTime >= total - TimeSpan.FromMilliseconds(550);
                    }
                }
            }
            finally
            {
                Monitor.Exit(_syncLock);
            }
        }
        else if (e.Exception == null)
        {
            // Lock contended: fall back to lock-free position snapshot instead of dropping natural TrackEnded.
            reachedEnd = total > TimeSpan.Zero && approxTime >= total - TimeSpan.FromMilliseconds(650);
        }

        _isPlayingCached = false;
        PlaybackStateChanged?.Invoke(this, false);

        if (e.Exception != null)
        {
            if (IsDeviceDisconnectException(e.Exception))
            {
                QueueDeviceRecovery(clearExplicitDeviceIfMissing: true, resumePlayback: true, reason: Services.LocalizationService.Instance.GetString("StrAudio_DeviceDisconnected"));
                return;
            }

            StatusMessageRaised?.Invoke(this, Services.LocalizationService.Instance.Format("StrAudio_PlaybackInterrupted", e.Exception.Message));
            return;
        }

        if (isManualPause)
            return;

        if (reachedEnd)
        {
            TrackEnded?.Invoke(this, EventArgs.Empty);
        }
        else if (!lockAcquired)
        {
            // Deferred verification when lock could not be acquired within 250ms.
            _ = Task.Run(async () =>
            {
                await Task.Delay(80).ConfigureAwait(false);
                if (_disposed || _suppressPlaybackStopped)
                    return;

                bool confirmedEnd = false;
                lock (_syncLock)
                {
                    if (_disposed || _suppressPlaybackStopped || _wasapiOut?.PlaybackState == PlaybackState.Paused)
                        return;

                    if (_wasapiOut == null || _wasapiOut.PlaybackState == PlaybackState.Stopped)
                    {
                        TimeSpan t = _cachedTotalTime;
                        TimeSpan cur = _dualSlotProvider?.ActiveSlot?.LastKnownTime ?? TimeSpan.FromTicks(Interlocked.Read(ref _lastReportedTimeTicks));
                        confirmedEnd = t > TimeSpan.Zero && cur >= t - TimeSpan.FromMilliseconds(650);
                    }
                }

                if (confirmedEnd && !_disposed)
                {
                    TrackEnded?.Invoke(this, EventArgs.Empty);
                }
            });
        }
    }

    private static bool IsDeviceDisconnectException(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is COMException comEx)
            {
                int hr = comEx.HResult;
                // AUDCLNT_E_DEVICE_INVALIDATED (0x88890004), AUDCLNT_E_SERVICE_NOT_RUNNING (0x88890010),
                // AUDCLNT_E_ENDPOINT_CREATE_FAILED (0x8889000F), E_NOTFOUND (0x80070490)
                if (hr is unchecked((int)0x88890004) or unchecked((int)0x88890010) or unchecked((int)0x8889000F) or unchecked((int)0x80070490))
                    return true;
            }
        }
        return false;
    }

    private void OnEndpointStateChanged(string deviceId, DeviceState newState)
    {
        if (_disposed || !_isLoadedCached)
            return;

        if (newState != DeviceState.Active &&
            string.Equals(deviceId, _activeEndpointId, StringComparison.OrdinalIgnoreCase))
        {
            bool clearSelected = string.Equals(deviceId, _selectedDeviceId, StringComparison.OrdinalIgnoreCase);
            QueueDeviceRecovery(clearSelected, resumePlayback: _isPlayingCached, reason: Services.LocalizationService.Instance.GetString("StrAudio_DeviceUnplugged"));
        }
    }

    private void OnDefaultEndpointChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (_disposed || flow != DataFlow.Render || role != Role.Multimedia)
            return;

        if (!string.IsNullOrWhiteSpace(_selectedDeviceId))
            return;

        if (!_isLoadedCached || string.Equals(defaultDeviceId, _activeEndpointId, StringComparison.OrdinalIgnoreCase))
            return;

        QueueDeviceRecovery(clearExplicitDeviceIfMissing: false, resumePlayback: _isPlayingCached, reason: Services.LocalizationService.Instance.GetString("StrAudio_DefaultSwitched"));
    }

    private void QueueDeviceRecovery(bool clearExplicitDeviceIfMissing, bool resumePlayback, string reason)
    {
        if (_disposed)
            return;

        long nowStamp = Stopwatch.GetTimestamp();
        long prevStamp = Interlocked.Read(ref _lastAutoRecoveryStamp);
        if (prevStamp > 0 && (nowStamp - prevStamp) < Stopwatch.Frequency * 1.5)
            return;

        if (Interlocked.CompareExchange(ref _deviceRecoveryQueued, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180).ConfigureAwait(false);
                if (_disposed)
                    return;

                Interlocked.Exchange(ref _lastAutoRecoveryStamp, Stopwatch.GetTimestamp());
                lock (_syncLock)
                {
                    if (_disposed || string.IsNullOrWhiteSpace(_currentFilePath))
                        return;

                    if (clearExplicitDeviceIfMissing)
                    {
                        _selectedDeviceId = null;
                    }

                    bool shouldPlay = resumePlayback || _isPlayingCached;
                    TimeSpan pos = TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _lastReportedTimeTicks)));
                    TrackSlot? activeSlot = _dualSlotProvider?.ActiveSlot;
                    if (activeSlot != null && activeSlot.LastKnownTime > pos)
                    {
                        pos = activeSlot.LastKnownTime;
                    }

                    string path = _currentFilePath;
                    int rate = _cachedSourceSampleRate;
                    int bits = _cachedSourceBitsPerSample;
                    ReleaseOutputAndStreamLocked();
                    InitializePipelineLocked(path, pos, shouldPlay, rate, bits);
                    if (_isLoadedCached)
                    {
                        StatusMessageRaised?.Invoke(this, reason);
                    }
                }
            }
            catch
            {
                // Device recovery is best-effort.
            }
            finally
            {
                Interlocked.Exchange(ref _deviceRecoveryQueued, 0);
            }
        });
    }

    private void PublishStatusLocked(
        DecodedAudioStream? decoded,
        string? deviceName,
        int? actualRate = null,
        int? actualBits = null)
    {
        var status = decoded == null
            ? new AudioPipelineStatus
            {
                Format = "-",
                SampleRate = 0,
                BitsPerSample = 0,
                IsExclusive = _isExclusiveActuallyActive,
                DeviceName = deviceName ?? string.Empty
            }
            : new AudioPipelineStatus
            {
                Format = decoded.FormatTag,
                SampleRate = decoded.SourceSampleRate > 0 ? decoded.SourceSampleRate : (actualRate ?? 44100),
                BitsPerSample = decoded.SourceBitsPerSample > 0 ? decoded.SourceBitsPerSample : (actualBits ?? 0),
                IsExclusive = _isExclusiveActuallyActive,
                IsPlaying = _wasapiOut?.PlaybackState == PlaybackState.Playing,
                DeviceName = deviceName ?? string.Empty
            };

        PipelineStatusChanged?.Invoke(this, status);
    }

    private void OnSlotPromotedFromAudioThread(TrackSlot promotedSlot)
    {
        if (_disposed)
            return;

        lock (_syncLock)
        {
            if (_disposed || _dualSlotProvider == null)
                return;

            // Update active metadata only if this slot is still the active slot at callback time.
            if (ReferenceEquals(_dualSlotProvider.ActiveSlot, promotedSlot))
            {
                _currentFilePath = promotedSlot.FilePath;
                _cachedTotalTime = promotedSlot.TotalTime;
                _cachedSourceSampleRate = promotedSlot.SourceSampleRate;
                _cachedSourceBitsPerSample = promotedSlot.SourceBitsPerSample;
                _isLoadedCached = true;

                PublishStatusLocked(
                    promotedSlot.CurrentStream,
                    _activeDeviceName,
                    _activeActualRate,
                    _activeActualBits);
            }
        }

        PreparedTrackActivated?.Invoke(this, new TrackTransitionEventArgs(
            promotedSlot.PrepareToken,
            promotedSlot.FilePath,
            promotedSlot.TotalTime,
            promotedSlot.SourceSampleRate,
            promotedSlot.SourceBitsPerSample,
            promotedSlot.FormatTag));
    }

    private (WasapiPlayer? OldOutput, DualSlotSampleProvider? OldDualSlot) DetachOutputAndStreamLocked()
    {
        Interlocked.Increment(ref _prepareEpoch);
        _suppressPlaybackStopped = true;
        _isPlayingCached = false;
        _isLoadedCached = false;
        _activeEndpointId = null;
        _activeDeviceName = null;
        _activeActualRate = 0;
        _activeActualBits = 0;

        WasapiPlayer? oldOutput = _wasapiOut;
        if (oldOutput != null)
        {
            oldOutput.PlaybackStopped -= OnWasapiPlaybackStopped;
            _wasapiOut = null;
        }

        DualSlotSampleProvider? oldDualSlot = _dualSlotProvider;
        _dualSlotProvider = null;

        _equalizer = null;
        _softLimiter = null;
        _volumeProvider = null;
        _cachedTotalTime = TimeSpan.Zero;
        Interlocked.Exchange(ref _hwAvgBytesPerSec, 0);
        Interlocked.Exchange(ref _clockAnchorMediaTicks, 0);
        Interlocked.Exchange(ref _clockAnchorHwSecBits, 0);
        Interlocked.Exchange(ref _lastReportedTimeTicks, 0);
        Interlocked.Exchange(ref _lastObservedHwBytes, 0);
        Interlocked.Exchange(ref _latestQueuedSeekTicks, -1);
        _hwClockBroken = false;
        _hwClockFailCount = 0;
        _suppressPlaybackStopped = false;
        return (oldOutput, oldDualSlot);
    }

    private static bool StopAndDisposePlayerBounded(WasapiPlayer output, int timeoutMs)
    {
        Task teardownTask = Task.Run(() =>
        {
            try { output.Stop(); } catch { }
            try { output.Dispose(); } catch { }
        });

        try
        {
            return teardownTask.Wait(timeoutMs);
        }
        catch
        {
            return false;
        }
    }

    private void ReleaseOutputAndStreamLocked()
    {
        (WasapiPlayer? oldOutput, DualSlotSampleProvider? oldDualSlot) = DetachOutputAndStreamLocked();
        if (oldOutput != null)
        {
            _ = StopAndDisposePlayerBounded(oldOutput, 1800);
        }
        if (oldDualSlot != null)
        {
            try { oldDualSlot.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Interlocked.Increment(ref _loadRequestVersion);
        Interlocked.Exchange(ref _latestQueuedSeekTicks, -1);

        try
        {
            if (_notificationClient != null)
            {
                _notificationClient.DeviceStateChanged -= OnNotificationDeviceStateChanged;
                _notificationClient.DeviceRemoved -= OnNotificationDeviceRemoved;
                _notificationClient.DefaultDeviceChanged -= OnNotificationDefaultDeviceChanged;
                _notificationClient.Dispose();
            }
        }
        catch { }
        try { _notificationEnumerator?.Dispose(); } catch { }
        _notificationEnumerator = null;
        _notificationClient = null;

        // Never stall UI shutdown indefinitely; try fast cleanup and guarantee eventual lock-held release on a worker thread.
        Task cleanupTask = Task.Run(() =>
        {
            const int maxAttempts = 20;
            for (int i = 0; i < maxAttempts; i++)
            {
                if (Monitor.TryEnter(_syncLock, 250))
                {
                    try
                    {
                        ReleaseOutputAndStreamLocked();
                        return;
                    }
                    finally
                    {
                        Monitor.Exit(_syncLock);
                    }
                }
            }

            Trace.WriteLine("[AudioEngine] Dispose delayed: _syncLock still contended; forcing finalizer-free background lock wait.");
            lock (_syncLock)
            {
                ReleaseOutputAndStreamLocked();
            }
        });

        _ = cleanupTask.Wait(800);
    }
}
