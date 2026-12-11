using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WatchiM.Models;

namespace WatchiM.Audio;

/// <summary>
/// Encapsulates the full audio decoding, DSP chain, and WASAPI Shared/Exclusive output engine.
/// Pipeline: Decoder -> 32-bit Float -> 10-Band BiQuad EQ -> Soft Limiter -> Volume -> Output Adapter -> WasapiOut
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private sealed class SeekableDecoderProvider : ISampleProvider, IDisposable
    {
        private readonly object _commitLock = new();
        private DecodedAudioStream _decoded;
        private DecodedAudioStream? _pendingSwapStream;
        private long _pendingSeekTicks = -1;
        private long _lastTimeTicks;
        private long _committedAnchorMediaTicks = -1;
        private long _committedAnchorStamp;
        private bool _hasCommittedAnchor;
        private int _activeReads;
        private volatile bool _disposed;

        public SeekableDecoderProvider(DecodedAudioStream decoded, TimeSpan initialPosition)
        {
            _decoded = decoded;
            _lastTimeTicks = Math.Max(0, initialPosition.Ticks);
        }

        public DecodedAudioStream CurrentStream => Volatile.Read(ref _decoded);

        public WaveFormat WaveFormat => Volatile.Read(ref _decoded).SampleProvider.WaveFormat;

        public bool HasPendingSeek =>
            Interlocked.Read(ref _pendingSeekTicks) >= 0 || Volatile.Read(ref _pendingSwapStream) != null;

        public TimeSpan LastKnownTime => TimeSpan.FromTicks(Interlocked.Read(ref _lastTimeTicks));

        public bool TryConsumeCommittedAnchor(out long mediaTicks, out long stamp)
        {
            lock (_commitLock)
            {
                if (_hasCommittedAnchor &&
                    Interlocked.Read(ref _pendingSeekTicks) < 0 &&
                    Volatile.Read(ref _pendingSwapStream) == null)
                {
                    mediaTicks = _committedAnchorMediaTicks;
                    stamp = _committedAnchorStamp;
                    _hasCommittedAnchor = false;
                    return true;
                }

                mediaTicks = 0;
                stamp = 0;
                return false;
            }
        }

        public void RequestSeek(TimeSpan target)
        {
            if (_disposed)
                return;

            long ticks = Math.Max(0, target.Ticks);
            lock (_commitLock)
            {
                _hasCommittedAnchor = false;
                _committedAnchorMediaTicks = -1;
                _committedAnchorStamp = 0;
                Interlocked.Exchange(ref _pendingSeekTicks, ticks);
                Interlocked.Exchange(ref _lastTimeTicks, ticks);
            }
        }

        public void QueueStreamSwap(DecodedAudioStream freshStream, TimeSpan target)
        {
            if (_disposed)
            {
                DisposeInBackground(freshStream);
                return;
            }

            long ticks = Math.Max(0, target.Ticks);
            DecodedAudioStream? unconsumed;
            lock (_commitLock)
            {
                _hasCommittedAnchor = false;
                _committedAnchorMediaTicks = -1;
                _committedAnchorStamp = 0;
                Interlocked.Exchange(ref _pendingSeekTicks, -1);
                Interlocked.Exchange(ref _lastTimeTicks, ticks);
                unconsumed = Interlocked.Exchange(ref _pendingSwapStream, freshStream);
            }

            if (unconsumed != null && !ReferenceEquals(unconsumed, freshStream))
            {
                DisposeInBackground(unconsumed);
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            if (_disposed)
                return 0;

            Interlocked.Increment(ref _activeReads);
            try
            {
                if (_disposed)
                    return 0;

                DecodedAudioStream? swapped = Interlocked.Exchange(ref _pendingSwapStream, null);
                if (swapped != null)
                {
                    DecodedAudioStream previous = Interlocked.Exchange(ref _decoded, swapped);
                    if (!ReferenceEquals(previous, swapped))
                    {
                        DisposeInBackground(previous);
                    }
                }

                DecodedAudioStream active = Volatile.Read(ref _decoded);
                long seekTicks = Interlocked.Exchange(ref _pendingSeekTicks, -1);
                bool repositioned = swapped != null || seekTicks >= 0;
                if (seekTicks >= 0)
                {
                    try
                    {
                        active.Reader.CurrentTime = TimeSpan.FromTicks(seekTicks);
                    }
                    catch
                    {
                        // Ignore transient seek errors near EOF.
                    }
                }

                long preReadTicks = -1;
                if (repositioned)
                {
                    try
                    {
                        preReadTicks = Math.Max(0, active.Reader.CurrentTime.Ticks);
                    }
                    catch
                    {
                        preReadTicks = seekTicks >= 0 ? seekTicks : Interlocked.Read(ref _lastTimeTicks);
                    }
                }

                int read;
                try
                {
                    read = active.SampleProvider.Read(buffer, offset, count);
                    if (read == 0 && repositioned && !_disposed)
                    {
                        // Retry once if decoder needs an extra pull right after reposition.
                        read = active.SampleProvider.Read(buffer, offset, count);
                    }
                }
                catch (ObjectDisposedException)
                {
                    return 0;
                }

                if (!_disposed &&
                    Interlocked.Read(ref _pendingSeekTicks) < 0 &&
                    Volatile.Read(ref _pendingSwapStream) == null)
                {
                    try
                    {
                        Interlocked.Exchange(ref _lastTimeTicks, Math.Max(0, active.Reader.CurrentTime.Ticks));
                    }
                    catch
                    {
                        // Keep last known position if reader is disposing.
                    }

                    if (repositioned && preReadTicks >= 0)
                    {
                        long commitStamp = Stopwatch.GetTimestamp();
                        lock (_commitLock)
                        {
                            if (Interlocked.Read(ref _pendingSeekTicks) < 0 && Volatile.Read(ref _pendingSwapStream) == null)
                            {
                                _committedAnchorMediaTicks = preReadTicks;
                                _committedAnchorStamp = commitStamp;
                                _hasCommittedAnchor = true;
                            }
                        }
                    }
                }

                return read;
            }
            finally
            {
                Interlocked.Decrement(ref _activeReads);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            // Briefly allow an active Read() call on the audio thread to unwind before closing decoders.
            var sw = new SpinWait();
            long deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.15);
            while (Volatile.Read(ref _activeReads) > 0 && Stopwatch.GetTimestamp() < deadline)
            {
                sw.SpinOnce();
            }

            DecodedAudioStream? pending = Interlocked.Exchange(ref _pendingSwapStream, null);
            if (pending != null)
            {
                try { pending.Dispose(); } catch { }
            }

            DecodedAudioStream current = Volatile.Read(ref _decoded);
            if (!ReferenceEquals(current, pending))
            {
                try { current.Dispose(); } catch { }
            }
        }

        private static void DisposeInBackground(DecodedAudioStream stream)
        {
            ThreadPool.QueueUserWorkItem(static state =>
            {
                if (state is DecodedAudioStream s)
                {
                    try { s.Dispose(); } catch { }
                }
            }, stream);
        }
    }

    private sealed class AudioDeviceNotificationClient(AudioEngine owner) : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
            => owner.OnEndpointStateChanged(deviceId, newState);

        public void OnDeviceAdded(string pwstrDeviceId) { }

        public void OnDeviceRemoved(string deviceId)
            => owner.OnEndpointStateChanged(deviceId, DeviceState.NotPresent);

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
            => owner.OnDefaultEndpointChanged(flow, role, defaultDeviceId);

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    private readonly object _syncLock = new();
    private readonly object _seekQueueLock = new();
    private readonly double[] _eqGains = new double[10];

    private SeekableDecoderProvider? _decoderProvider;
    private EqualizerSampleProvider? _equalizer;
    private SoftLimiterSampleProvider? _softLimiter;
    private VolumeSampleProvider? _volumeProvider;
    private WasapiOut? _wasapiOut;
    private TimeSpan _cachedTotalTime;
    private int _cachedSourceSampleRate;
    private int _cachedSourceBitsPerSample;

    private string? _currentFilePath;
    private string? _selectedDeviceId;
    private string? _activeEndpointId;
    private bool _useExclusiveMode;
    private bool _isExclusiveActuallyActive;
    private bool _isEqEnabled = true;
    private bool _isSoftLimiterEnabled = true;
    private float _volume = 0.8f;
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
    private AudioDeviceNotificationClient? _notificationClient;

    public AudioEngine()
    {
        try
        {
            _notificationEnumerator = new MMDeviceEnumerator();
            _notificationClient = new AudioDeviceNotificationClient(this);
            _notificationEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
        }
        catch (Exception ex)
        {
            // Device hot-plug notifications may be unavailable in restricted COM environments.
            System.Diagnostics.Trace.WriteLine($"[AudioEngine] Endpoint notification registration failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Raised when playback reaches natural end of track. Always fires on a background/WASAPI thread;
    /// subscribers touching UI elements must marshal via Dispatcher.
    /// </summary>
    public event EventHandler? TrackEnded;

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
                SeekableDecoderProvider? decoder = _decoderProvider;
                WasapiOut? output = _wasapiOut;
                if (decoder == null)
                    return TimeSpan.Zero;

                TimeSpan decoderTime = decoder.LastKnownTime;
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
                if (decoder.HasPendingSeek)
                {
                    Interlocked.Exchange(ref _lastReportedTimeTicks, anchorTime.Ticks);
                    return anchorTime;
                }

                double bufferTailSec = _isExclusiveActuallyActive ? 0.025 : 0.040;
                try
                {
                    long hwBytes = output.GetPosition();
                    if (hwBytes <= 0)
                    {
                        if (decoder.TryConsumeCommittedAnchor(out long committedTicks, out _))
                        {
                            TimeSpan committed = TimeSpan.FromTicks(committedTicks);
                            Interlocked.Exchange(ref _clockAnchorMediaTicks, committed.Ticks);
                            Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(0.0));
                            Interlocked.Exchange(ref _lastReportedTimeTicks, committed.Ticks);
                            return committed;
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
                    if (decoder.TryConsumeCommittedAnchor(out long postSeekTicks, out long postSeekStamp))
                    {
                        double ageSec = Math.Max(0.0, (double)(Stopwatch.GetTimestamp() - postSeekStamp) / Stopwatch.Frequency);
                        double hwAtReadSec = Math.Max(0.0, hwSec - ageSec);
                        double newAnchorHwSec = hwAtReadSec + bufferTailSec;
                        Interlocked.Exchange(ref _clockAnchorMediaTicks, postSeekTicks);
                        Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(newAnchorHwSec));
                        anchorTicks = postSeekTicks;
                        anchorTime = TimeSpan.FromTicks(anchorTicks);
                    }

                    double anchorHwSec = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _clockAnchorHwSecBits));
                    double elapsedSinceAnchor = Math.Max(0.0, hwSec - anchorHwSec);
                    TimeSpan hwSynced = anchorTime + TimeSpan.FromSeconds(elapsedSinceAnchor);
                    TimeSpan total = _cachedTotalTime;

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

    public bool UseExclusiveMode => _useExclusiveMode;
    public bool IsExclusiveActuallyActive => _isExclusiveActuallyActive;
    public string? SelectedDeviceId => _selectedDeviceId;

    public void ConfigureAudioSettings(
        string? deviceId,
        bool useExclusiveMode,
        bool isEqEnabled,
        IReadOnlyList<double> eqGains,
        bool isSoftLimiterEnabled,
        double volume)
    {
        _selectedDeviceId = deviceId;
        _useExclusiveMode = useExclusiveMode;
        _isEqEnabled = isEqEnabled;
        _isSoftLimiterEnabled = isSoftLimiterEnabled;
        _volume = double.IsFinite(volume) ? Math.Clamp((float)volume, 0f, 1f) : 0.8f;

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

    public Task LoadAndPlayAsync(string filePath, bool autoPlay = true, int knownSampleRate = 0, int knownBitsPerSample = 0)
    {
        if (_disposed)
            return Task.CompletedTask;

        return Task.Run(() => LoadAndPlay(filePath, autoPlay, knownSampleRate, knownBitsPerSample));
    }

    public void LoadAndPlay(string filePath, bool autoPlay = true, int knownSampleRate = 0, int knownBitsPerSample = 0)
    {
        if (_disposed)
            return;

        RunOnMta(() =>
        {
            lock (_syncLock)
            {
                if (_disposed)
                    return;

                ReleaseOutputAndStreamLocked();
                _currentFilePath = filePath;
                _cachedSourceSampleRate = knownSampleRate;
                _cachedSourceBitsPerSample = knownBitsPerSample;
                InitializePipelineLocked(filePath, TimeSpan.Zero, autoPlay, knownSampleRate, knownBitsPerSample);
            }
        });
    }

    public void SwitchOutputConfiguration(string? deviceId, bool useExclusiveMode)
    {
        if (_disposed)
            return;

        RunOnMta(() =>
        {
            lock (_syncLock)
            {
                if (_disposed)
                    return;

                _selectedDeviceId = deviceId;
                _useExclusiveMode = useExclusiveMode;

                if (_decoderProvider == null || string.IsNullOrWhiteSpace(_currentFilePath))
                {
                    _isExclusiveActuallyActive = false;
                    PublishStatusLocked(null, null);
                    return;
                }

                bool wasPlaying = _wasapiOut?.PlaybackState == PlaybackState.Playing;
                TimeSpan position = CurrentTime;

                string path = _currentFilePath;
                int rate = _cachedSourceSampleRate;
                int bits = _cachedSourceBitsPerSample;
                ReleaseOutputAndStreamLocked();
                InitializePipelineLocked(path, position, wasPlaying, rate, bits);
            }
        });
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

        lock (_syncLock)
        {
            SeekableDecoderProvider? provider = _decoderProvider;
            if (_disposed || provider == null)
                return;

            bool wasPlaying = _wasapiOut?.PlaybackState == PlaybackState.Playing;
            TimeSpan total = _cachedTotalTime;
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
            // Defer hardware-clock re-anchoring until SeekableDecoderProvider.Read() actually commits sample 0
            // on the audio thread so decoder open/prime latency never shifts the clock ahead.
            DecodedAudioStream current = provider.CurrentStream;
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
                        provider.QueueStreamSwap(fresh, aligned);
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
            provider.RequestSeek(target);
        }
    }

    public Task StopAndUnloadAsync()
    {
        Interlocked.Exchange(ref _latestQueuedSeekTicks, -1);
        return Task.Run(StopAndUnload);
    }

    public void StopAndUnload()
    {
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
                _ = stream.SampleProvider.Read(prime, 0, prime.Length);
                stream.Reader.CurrentTime = target;
                float[] flush = new float[ch * 4608];
                _ = stream.SampleProvider.Read(flush, 0, flush.Length);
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

    private void InitializePipelineLocked(string filePath, TimeSpan startPosition, bool autoPlay, int knownSampleRate = 0, int knownBitsPerSample = 0)
    {
        if (_disposed)
            return;

        DecodedAudioStream? decoded = null;
        MMDevice? device = null;
        try
        {
            decoded = AudioDecoderFactory.Open(filePath, knownSampleRate, knownBitsPerSample);
            if (_disposed)
                return;

            TimeSpan total = TimeSpan.Zero;
            try { total = decoded.Reader.TotalTime; } catch { }
            _cachedTotalTime = total;

            TimeSpan clampedStart = TimeSpan.Zero;
            if (startPosition > TimeSpan.Zero && (total <= TimeSpan.Zero || startPosition < total))
            {
                clampedStart = startPosition;
            }

            // Strict DSP chain order (audio-thread seekable decoder wrapper -> EQ -> Soft Limiter -> Volume):
            TimeSpan effectiveStart = clampedStart > TimeSpan.Zero
                ? PrimeAndPositionStream(decoded, clampedStart)
                : TimeSpan.Zero;

            var decoderProvider = new SeekableDecoderProvider(decoded, effectiveStart);
            decoded = null; // Ownership transferred to decoderProvider.
            var eq = new EqualizerSampleProvider(decoderProvider, _eqGains, _isEqEnabled);
            var limiter = new SoftLimiterSampleProvider(eq, _isSoftLimiterEnabled);
            var volume = new VolumeSampleProvider(limiter) { Volume = _volume };

            _decoderProvider = decoderProvider;
            _cachedSourceSampleRate = decoderProvider.CurrentStream.SourceSampleRate;
            _cachedSourceBitsPerSample = decoderProvider.CurrentStream.SourceBitsPerSample;
            _equalizer = eq;
            _softLimiter = limiter;
            _volumeProvider = volume;

            device = WasapiDeviceEnumerator.ResolveDevice(_selectedDeviceId);
            if (device == null)
            {
                ReleaseOutputAndStreamLocked();
                _currentFilePath = null;
                PublishStatusLocked(null, null);
                StatusMessageRaised?.Invoke(this, "未检测到可用的音频输出设备。");
                PlaybackStateChanged?.Invoke(this, false);
                return;
            }

            if (_disposed)
            {
                ReleaseOutputAndStreamLocked();
                return;
            }

            (WasapiOut output, bool exclusiveActive, int actualRate, int actualBits) =
                CreateAndInitWasapiOut(device, volume, _cachedSourceSampleRate);

            _wasapiOut = output;
            _wasapiOut.PlaybackStopped += OnWasapiPlaybackStopped;
            _activeEndpointId = device.ID;
            _isExclusiveActuallyActive = exclusiveActive;
            _isLoadedCached = true;

            long hwBytesPerSec = output.OutputWaveFormat?.AverageBytesPerSecond ?? 0;
            Interlocked.Exchange(ref _hwAvgBytesPerSec, hwBytesPerSec);
            Interlocked.Exchange(ref _clockAnchorMediaTicks, effectiveStart.Ticks);
            Interlocked.Exchange(ref _clockAnchorHwSecBits, BitConverter.DoubleToInt64Bits(0.0));
            Interlocked.Exchange(ref _lastReportedTimeTicks, effectiveStart.Ticks);
            _hwClockBroken = hwBytesPerSec <= 0;
            _hwClockFailCount = 0;

            PublishStatusLocked(decoderProvider.CurrentStream, device.FriendlyName, actualRate, actualBits);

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
            StatusMessageRaised?.Invoke(this, $"无法打开或播放该音频：{ex.Message}");
        }
        finally
        {
            try { decoded?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
        }
    }

    private (WasapiOut Output, bool ExclusiveActive, int ActualRate, int ActualBits) CreateAndInitWasapiOut(
        MMDevice device,
        ISampleProvider floatChain,
        int preferredRate)
    {
        if (_useExclusiveMode)
        {
            var exclusiveAttempt = TryInitExclusive(device, floatChain, preferredRate);
            if (exclusiveAttempt != null)
            {
                return exclusiveAttempt.Value;
            }

            // Friendly automatic fallback to WASAPI Shared mode.
            _useExclusiveMode = false;
            StatusMessageRaised?.Invoke(
                this,
                "WASAPI 独占模式初始化失败（设备可能正被其他应用占用或不支持该格式），已自动回退到 WASAPI 共享模式。");
        }

        // Shared mode: timer-driven scheduling (useEventSync: false) avoids missed OS event wakeups across Pause/Seek/Stop transitions.
        var sharedOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: false, latency: 60);
        try
        {
            sharedOut.Init(floatChain);
            using AudioClient audioClient = device.AudioClient;
            int mixRate = audioClient.MixFormat.SampleRate;
            int mixBits = audioClient.MixFormat.BitsPerSample;
            return (sharedOut, false, mixRate, mixBits);
        }
        catch
        {
            sharedOut.Dispose();
            throw;
        }
    }

    private static (WasapiOut Output, bool ExclusiveActive, int ActualRate, int ActualBits)? TryInitExclusive(
        MMDevice device,
        ISampleProvider floatChain,
        int preferredRate)
    {
        int sourceRate = floatChain.WaveFormat.SampleRate;
        using AudioClient audioClient = device.AudioClient;
        int mixRate = audioClient.MixFormat.SampleRate;

        // Build candidate sample rates: prefer source rate first, then device mix rate.
        var candidateRates = new List<int> { sourceRate };
        if (preferredRate > 0 && !candidateRates.Contains(preferredRate))
            candidateRates.Add(preferredRate);
        if (mixRate > 0 && !candidateRates.Contains(mixRate))
            candidateRates.Add(mixRate);

        foreach (int targetRate in candidateRates)
        {
            ISampleProvider rateMatched = targetRate == sourceRate
                ? floatChain
                : new WdlResamplingSampleProvider(floatChain, targetRate);

            // Try 24-bit PCM -> 16-bit PCM -> 32-bit IEEE Float in order of DAC compatibility & fidelity.
            var adapters = new Func<(IWaveProvider Provider, int Bits)>[]
            {
                () => (new SampleToWaveProvider24(rateMatched), 24),
                () => (new SampleToWaveProvider16(rateMatched), 16),
                () => (new SampleToWaveProvider(rateMatched), 32)
            };

            foreach (var buildAdapter in adapters)
            {
                (IWaveProvider provider, int bits) = buildAdapter();
                WasapiOut? exclusiveOut = null;
                try
                {
                    if (!audioClient.IsFormatSupported(AudioClientShareMode.Exclusive, provider.WaveFormat))
                    {
                        continue;
                    }

                    exclusiveOut = new WasapiOut(device, AudioClientShareMode.Exclusive, useEventSync: true, latency: 50);
                    exclusiveOut.Init(provider);
                    return (exclusiveOut, true, targetRate, bits);
                }
                catch
                {
                    exclusiveOut?.Dispose();
                }
            }
        }

        // Fallback explicit Init only on the primary rate for strict drivers that reject IsFormatSupported probes.
        var primaryAdapters = new Func<(IWaveProvider Provider, int Bits)>[]
        {
            () => (new SampleToWaveProvider24(floatChain), 24),
            () => (new SampleToWaveProvider16(floatChain), 16)
        };
        foreach (var buildAdapter in primaryAdapters)
        {
            (IWaveProvider provider, int bits) = buildAdapter();
            WasapiOut? exclusiveOut = null;
            try
            {
                exclusiveOut = new WasapiOut(device, AudioClientShareMode.Exclusive, useEventSync: true, latency: 50);
                exclusiveOut.Init(provider);
                return (exclusiveOut, true, sourceRate, bits);
            }
            catch
            {
                exclusiveOut?.Dispose();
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
        SeekableDecoderProvider? snapshotProvider = _decoderProvider;
        if (snapshotProvider != null && snapshotProvider.LastKnownTime > approxTime)
        {
            approxTime = snapshotProvider.LastKnownTime;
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
                DecodedAudioStream? currentStream = _decoderProvider?.CurrentStream;
                if (currentStream != null && !isManualPause)
                {
                    try
                    {
                        var reader = currentStream.Reader;
                        TimeSpan readerTime = reader.CurrentTime;
                        TimeSpan readerTotal = total > TimeSpan.Zero ? total : reader.TotalTime;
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
                QueueDeviceRecovery(clearExplicitDeviceIfMissing: true, resumePlayback: true, reason: "音频输出设备已断开，已自动切换到系统默认设备继续播放。");
                return;
            }

            StatusMessageRaised?.Invoke(this, $"播放中断：{e.Exception.Message}");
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
                        TimeSpan cur = _decoderProvider?.LastKnownTime ?? TimeSpan.FromTicks(Interlocked.Read(ref _lastReportedTimeTicks));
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
            QueueDeviceRecovery(clearSelected, resumePlayback: _isPlayingCached, reason: "当前音频设备已拔出，已切换至默认输出设备。");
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

        QueueDeviceRecovery(clearExplicitDeviceIfMissing: false, resumePlayback: _isPlayingCached, reason: "系统默认音频输出设备已切换，已自动平滑切换设备。");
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
                    if (_decoderProvider != null && _decoderProvider.LastKnownTime > pos)
                    {
                        pos = _decoderProvider.LastKnownTime;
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

    private void ReleaseOutputAndStreamLocked()
    {
        _suppressPlaybackStopped = true;
        _isPlayingCached = false;
        _isLoadedCached = false;
        _activeEndpointId = null;
        try
        {
            if (_wasapiOut != null)
            {
                _wasapiOut.PlaybackStopped -= OnWasapiPlaybackStopped;
                try { _wasapiOut.Stop(); } catch { }
                try { _wasapiOut.Dispose(); } catch { }
                _wasapiOut = null;
            }

            if (_decoderProvider != null)
            {
                try { _decoderProvider.Dispose(); } catch { }
                _decoderProvider = null;
            }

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
        }
        finally
        {
            _suppressPlaybackStopped = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Interlocked.Exchange(ref _latestQueuedSeekTicks, -1);

        try
        {
            if (_notificationEnumerator != null && _notificationClient != null)
            {
                _notificationEnumerator.UnregisterEndpointNotificationCallback(_notificationClient);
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
