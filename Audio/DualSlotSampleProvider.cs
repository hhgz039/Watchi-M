using System.Diagnostics;
using System.Numerics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WatchiM.Audio;

/// <summary>
/// Event payload raised when the dual-slot audio engine promotes a prepared next track
/// seamlessly into active playback without stopping or recreating output hardware.
/// </summary>
public sealed class TrackTransitionEventArgs : EventArgs
{
    public TrackTransitionEventArgs(
        long prepareToken,
        string filePath,
        TimeSpan totalTime,
        int sourceSampleRate,
        int sourceBitsPerSample,
        string formatTag)
    {
        PrepareToken = prepareToken;
        FilePath = filePath;
        TotalTime = totalTime;
        SourceSampleRate = sourceSampleRate;
        SourceBitsPerSample = sourceBitsPerSample;
        FormatTag = formatTag;
    }

    public long PrepareToken { get; }
    public string FilePath { get; }
    public TimeSpan TotalTime { get; }
    public int SourceSampleRate { get; }
    public int SourceBitsPerSample { get; }
    public string FormatTag { get; }
}

/// <summary>
/// Single decoded audio slot inside <see cref="DualSlotSampleProvider"/>.
/// Supports lock-free seek/MF-stream-swap on the audio thread and adapts sample rate
/// via <see cref="WdlResamplingSampleProvider"/> only when the track's sample rate differs from the active output rate.
/// </summary>
internal sealed class TrackSlot : IDisposable
{
    private sealed class DelegatingStreamSource(TrackSlot owner, WaveFormat sourceWaveFormat) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = sourceWaveFormat;

        public int Read(Span<float> buffer)
        {
            DecodedAudioStream active = Volatile.Read(ref owner._decoded);
            return active.SampleProvider.Read(buffer);
        }
    }

    private sealed class StereoDownmixSampleProvider : ISampleProvider
    {
        private const float CenterGain = 0.70710678f;   // -3 dB equal-power center fold-down
        private const float LfeGain = 0.35355339f;      // -9 dB per side to preserve sub-bass without clipping
        private const float BackCenterGain = 0.5f;      // -6 dB per side for single rear-center channel
        private const float ExtraChannelGain = 0.35355339f;

        private readonly ISampleProvider _source;
        private readonly int _sourceChannels;
        private readonly float[] _leftGains;
        private readonly float[] _rightGains;
        private readonly float[] _scratch;

        public WaveFormat WaveFormat { get; }

        public StereoDownmixSampleProvider(ISampleProvider source, WaveFormat? layoutFormat = null)
        {
            _source = source;
            _sourceChannels = Math.Max(3, source.WaveFormat.Channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
            _scratch = new float[4096 * _sourceChannels];

            WaveFormatExtensible? extensible =
                source.WaveFormat as WaveFormatExtensible
                ?? layoutFormat as WaveFormatExtensible;
            (_leftGains, _rightGains) = BuildDownmixGains(_sourceChannels, extensible);
        }

        private static (float[] Left, float[] Right) BuildDownmixGains(int channels, WaveFormatExtensible? extensible)
        {
            Speakers[] layout = ResolveSpeakerLayout(channels, extensible);
            bool hasBackSurround = false;
            bool hasSideSurround = false;
            for (int i = 0; i < channels; i++)
            {
                if (layout[i] == Speakers.BackLeft || layout[i] == Speakers.BackRight)
                {
                    hasBackSurround = true;
                }
                else if (layout[i] == Speakers.SideLeft || layout[i] == Speakers.SideRight)
                {
                    hasSideSurround = true;
                }
            }

            // Use -6 dB per pair when both back and side surrounds exist (7.1), or -3 dB when only one pair exists (5.1/Quad).
            float surroundGain = hasBackSurround && hasSideSurround ? 0.5f : CenterGain;

            var left = new float[channels];
            var right = new float[channels];
            float sumL = 0f;
            float sumR = 0f;

            for (int i = 0; i < channels; i++)
            {
                (float l, float r) = layout[i] switch
                {
                    Speakers.FrontLeft => (1.0f, 0.0f),
                    Speakers.FrontRight => (0.0f, 1.0f),
                    Speakers.FrontCenter => (CenterGain, CenterGain),
                    Speakers.LowFrequency => (LfeGain, LfeGain),
                    Speakers.BackLeft or Speakers.SideLeft => (surroundGain, 0.0f),
                    Speakers.BackRight or Speakers.SideRight => (0.0f, surroundGain),
                    Speakers.BackCenter => (BackCenterGain, BackCenterGain),
                    Speakers.FrontLeftOfCenter => (0.85355339f, 0.35355339f),
                    Speakers.FrontRightOfCenter => (0.35355339f, 0.85355339f),
                    Speakers.TopFrontLeft or Speakers.TopBackLeft => (0.5f, 0.0f),
                    Speakers.TopFrontRight or Speakers.TopBackRight => (0.0f, 0.5f),
                    Speakers.TopCenter or Speakers.TopFrontCenter or Speakers.TopBackCenter => (ExtraChannelGain, ExtraChannelGain),
                    _ => (ExtraChannelGain, ExtraChannelGain)
                };

                left[i] = l;
                right[i] = r;
                sumL += MathF.Abs(l);
                sumR += MathF.Abs(r);
            }

            float maxSum = MathF.Max(sumL, sumR);
            if (maxSum > 1.0f)
            {
                float norm = 1.0f / maxSum;
                for (int i = 0; i < channels; i++)
                {
                    left[i] *= norm;
                    right[i] *= norm;
                }
            }

            return (left, right);
        }

        private static Speakers[] ResolveSpeakerLayout(int channels, WaveFormatExtensible? extensible)
        {
            var layout = new Speakers[channels];
            uint mask = extensible != null ? (uint)extensible.ChannelMask : 0u;
            if (mask != 0 && BitOperations.PopCount(mask) == channels)
            {
                int idx = 0;
                for (int bit = 0; bit < 32 && idx < channels; bit++)
                {
                    uint flag = 1u << bit;
                    if ((mask & flag) != 0)
                    {
                        layout[idx++] = (Speakers)flag;
                    }
                }
                return layout;
            }

            // Fallback speaker layouts following standard WAVEFORMATEXTENSIBLE / FLAC / Vorbis channel ordering.
            Speakers[] standard = channels switch
            {
                3 => [Speakers.FrontLeft, Speakers.FrontRight, Speakers.FrontCenter], // 3.0
                4 => [Speakers.FrontLeft, Speakers.FrontRight, Speakers.BackLeft, Speakers.BackRight], // Quad 4.0
                5 => [Speakers.FrontLeft, Speakers.FrontRight, Speakers.FrontCenter, Speakers.BackLeft, Speakers.BackRight], // 5.0
                6 => [Speakers.FrontLeft, Speakers.FrontRight, Speakers.FrontCenter, Speakers.LowFrequency, Speakers.BackLeft, Speakers.BackRight], // 5.1
                7 => [Speakers.FrontLeft, Speakers.FrontRight, Speakers.FrontCenter, Speakers.LowFrequency, Speakers.BackCenter, Speakers.SideLeft, Speakers.SideRight], // 6.1
                _ => [Speakers.FrontLeft, Speakers.FrontRight, Speakers.FrontCenter, Speakers.LowFrequency, Speakers.BackLeft, Speakers.BackRight, Speakers.SideLeft, Speakers.SideRight] // 7.1+
            };

            int copyCount = Math.Min(channels, standard.Length);
            Array.Copy(standard, layout, copyCount);
            return layout;
        }

        public int Read(Span<float> buffer)
        {
            int framesRequested = buffer.Length / 2;
            if (framesRequested <= 0)
                return 0;

            int maxScratchFrames = _scratch.Length / _sourceChannels;
            int totalFramesRead = 0;

            while (totalFramesRead < framesRequested)
            {
                int batchFrames = Math.Min(framesRequested - totalFramesRead, maxScratchFrames);
                int samplesRead = _source.Read(_scratch.AsSpan(0, batchFrames * _sourceChannels));
                int framesRead = samplesRead / _sourceChannels;
                if (framesRead <= 0)
                    break;

                for (int f = 0; f < framesRead; f++)
                {
                    int srcBase = f * _sourceChannels;
                    int dstBase = (totalFramesRead + f) * 2;
                    float left = 0f;
                    float right = 0f;
                    for (int c = 0; c < _sourceChannels; c++)
                    {
                        float sample = _scratch[srcBase + c];
                        left += sample * _leftGains[c];
                        right += sample * _rightGains[c];
                    }
                    buffer[dstBase] = left;
                    buffer[dstBase + 1] = right;
                }

                totalFramesRead += framesRead;
                if (framesRead < batchFrames)
                    break;
            }

            return totalFramesRead * 2;
        }
    }

    private readonly WaveFormat _engineWaveFormat;
    private readonly Action<IDisposable> _retireAction;
    private readonly ISampleProvider _streamAdapter;
    private readonly bool _usesResampler;

    private DecodedAudioStream _decoded;
    private ISampleProvider _outputProvider;
    private DecodedAudioStream? _pendingSwapStream;
    private long _pendingSeekTicks = -1;
    private long _lastTimeTicks;
    private int _newlyPromotedFlag;
    private int _awaitingInitialCommit;
    private int _hasCommittedAnchor;
    private long _committedAnchorMediaTicks;
    private long _committedAnchorStamp;
    private long _committedLeadSecBits;
    private long _pendingLeadSecBits;
    private volatile bool _disposed;

    public TrackSlot(
        string filePath,
        long prepareToken,
        DecodedAudioStream decoded,
        TimeSpan initialPosition,
        TimeSpan totalTime,
        WaveFormat engineWaveFormat,
        Action<IDisposable> retireAction)
    {
        FilePath = filePath;
        PrepareToken = prepareToken;
        _decoded = decoded;
        TotalTime = totalTime;
        SourceSampleRate = decoded.SourceSampleRate;
        SourceBitsPerSample = decoded.SourceBitsPerSample;
        FormatTag = decoded.FormatTag;
        _engineWaveFormat = engineWaveFormat;
        _retireAction = retireAction;
        _lastTimeTicks = Math.Max(0, initialPosition.Ticks);

        WaveFormat srcFmt = decoded.SampleProvider.WaveFormat;
        ISampleProvider delegating = new DelegatingStreamSource(this, srcFmt);
        if (srcFmt.Channels > 2)
        {
            delegating = new StereoDownmixSampleProvider(delegating, decoded.Reader.WaveFormat);
        }

        _streamAdapter = delegating;
        _usesResampler = srcFmt.SampleRate != engineWaveFormat.SampleRate;
        _outputProvider = _usesResampler
            ? new WdlResamplingSampleProvider(_streamAdapter, engineWaveFormat.SampleRate)
            : _streamAdapter;
    }

    public string FilePath { get; }
    public long PrepareToken { get; }
    public TimeSpan TotalTime { get; }
    public int SourceSampleRate { get; }
    public int SourceBitsPerSample { get; }
    public string FormatTag { get; }

    public DecodedAudioStream CurrentStream => Volatile.Read(ref _decoded);

    public bool HasPendingSeek =>
        Interlocked.Read(ref _pendingSeekTicks) >= 0 || Volatile.Read(ref _pendingSwapStream) != null;

    public bool IsAwaitingInitialCommit => Volatile.Read(ref _awaitingInitialCommit) != 0;

    public TimeSpan LastKnownTime => TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _lastTimeTicks)));

    public long LastKnownTimeTicks => Interlocked.Read(ref _lastTimeTicks);

    public void MarkPromotedWithLead(int leadSamples, int outputRate, int outputChannels)
    {
        double leadSeconds = (leadSamples > 0 && outputRate > 0 && outputChannels > 0)
            ? (double)leadSamples / (outputRate * outputChannels)
            : 0.0;

        Interlocked.Exchange(ref _hasCommittedAnchor, 0);
        Volatile.Write(ref _awaitingInitialCommit, 1);
        Interlocked.Exchange(ref _pendingLeadSecBits, BitConverter.DoubleToInt64Bits(leadSeconds));
        Interlocked.Exchange(ref _lastTimeTicks, 0);
        Interlocked.Exchange(ref _newlyPromotedFlag, 1);
    }

    public bool TryConsumeCommittedAnchor(out long mediaTicks, out long stamp, out double leadSeconds)
    {
        if (Interlocked.Exchange(ref _hasCommittedAnchor, 0) == 1 &&
            Interlocked.Read(ref _pendingSeekTicks) < 0 &&
            Volatile.Read(ref _pendingSwapStream) == null)
        {
            mediaTicks = Interlocked.Read(ref _committedAnchorMediaTicks);
            stamp = Interlocked.Read(ref _committedAnchorStamp);
            leadSeconds = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _committedLeadSecBits));
            return true;
        }

        mediaTicks = 0;
        stamp = 0;
        leadSeconds = 0.0;
        return false;
    }

    public void RequestSeek(TimeSpan target)
    {
        if (_disposed)
            return;

        long ticks = Math.Max(0, target.Ticks);
        Interlocked.Exchange(ref _hasCommittedAnchor, 0);
        Volatile.Write(ref _awaitingInitialCommit, 1);
        Interlocked.Exchange(ref _pendingLeadSecBits, 0);
        Interlocked.Exchange(ref _pendingSeekTicks, ticks);
        Interlocked.Exchange(ref _lastTimeTicks, ticks);
    }

    public void QueueStreamSwap(DecodedAudioStream freshStream, TimeSpan target)
    {
        if (_disposed)
        {
            _retireAction(freshStream);
            return;
        }

        long ticks = Math.Max(0, target.Ticks);
        Interlocked.Exchange(ref _hasCommittedAnchor, 0);
        Volatile.Write(ref _awaitingInitialCommit, 1);
        Interlocked.Exchange(ref _pendingLeadSecBits, 0);
        Interlocked.Exchange(ref _pendingSeekTicks, -1);
        Interlocked.Exchange(ref _lastTimeTicks, ticks);
        DecodedAudioStream? unconsumed = Interlocked.Exchange(ref _pendingSwapStream, freshStream);

        if (unconsumed != null && !ReferenceEquals(unconsumed, freshStream))
        {
            _retireAction(unconsumed);
        }
    }

    public int Read(Span<float> buffer)
    {
        if (_disposed || buffer.IsEmpty)
            return 0;

        DecodedAudioStream? swapped = Interlocked.Exchange(ref _pendingSwapStream, null);
        if (swapped != null)
        {
            DecodedAudioStream previous = Interlocked.Exchange(ref _decoded, swapped);
            if (!ReferenceEquals(previous, swapped))
            {
                _retireAction(previous);
            }

            if (_usesResampler)
            {
                // Flush WDL filter state cleanly across MediaFoundation seek swaps on resampled slots.
                Volatile.Write(ref _outputProvider, new WdlResamplingSampleProvider(_streamAdapter, _engineWaveFormat.SampleRate));
            }
        }

        DecodedAudioStream active = Volatile.Read(ref _decoded);
        long seekTicks = Interlocked.Exchange(ref _pendingSeekTicks, -1);
        bool promoted = Interlocked.Exchange(ref _newlyPromotedFlag, 0) != 0;
        bool repositioned = swapped != null || seekTicks >= 0 || promoted;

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
            if (promoted && swapped == null && seekTicks < 0)
            {
                preReadTicks = 0;
            }
            else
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
        }

        int read;
        try
        {
            ISampleProvider chain = Volatile.Read(ref _outputProvider);
            read = chain.Read(buffer);
            if (read == 0 && repositioned && !_disposed && !promoted)
            {
                read = chain.Read(buffer);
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

            if (repositioned && preReadTicks >= 0 &&
                Interlocked.Read(ref _pendingSeekTicks) < 0 &&
                Volatile.Read(ref _pendingSwapStream) == null)
            {
                long commitStamp = Stopwatch.GetTimestamp();
                long leadBits = Interlocked.Exchange(ref _pendingLeadSecBits, 0);
                Interlocked.Exchange(ref _committedAnchorMediaTicks, preReadTicks);
                Interlocked.Exchange(ref _committedAnchorStamp, commitStamp);
                Interlocked.Exchange(ref _committedLeadSecBits, leadBits);
                Interlocked.Exchange(ref _hasCommittedAnchor, 1);
                Volatile.Write(ref _awaitingInitialCommit, 0);
            }
        }

        return read;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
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
}

/// <summary>
/// Reusable per-input equal-power gain shaper feeding <see cref="MixingSampleProvider"/> during crossfades.
/// Applies sample-accurate cos(t * pi/2) fade-out or sin(t * pi/2) fade-in without audio-thread allocations.
/// </summary>
internal sealed class CrossfadeGainSampleProvider : ISampleProvider
{
    private readonly int _channels;
    private TrackSlot? _slot;
    private long _framesProcessed;
    private long _totalFadeFrames;
    private bool _isFadeOut;
    private bool _sourceEnded;

    public CrossfadeGainSampleProvider(WaveFormat engineWaveFormat)
    {
        WaveFormat = engineWaveFormat;
        _channels = Math.Max(1, engineWaveFormat.Channels);
    }

    public WaveFormat WaveFormat { get; }

    public bool IsFadeCompleted => _framesProcessed >= _totalFadeFrames;

    public bool SourceEnded => _sourceEnded;

    public void Reset(TrackSlot slot, long totalFadeFrames, bool isFadeOut)
    {
        _slot = slot;
        _framesProcessed = 0;
        _totalFadeFrames = Math.Max(1, totalFadeFrames);
        _isFadeOut = isFadeOut;
        _sourceEnded = false;
    }

    public void Clear()
    {
        _slot = null;
        _framesProcessed = 0;
        _totalFadeFrames = 1;
        _sourceEnded = true;
    }

    public int Read(Span<float> buffer)
    {
        TrackSlot? slot = _slot;
        if (slot == null || buffer.IsEmpty)
        {
            _sourceEnded = true;
            return 0;
        }

        if (_isFadeOut && _framesProcessed >= _totalFadeFrames)
        {
            _sourceEnded = true;
            return 0;
        }

        int samplesToRead = buffer.Length;
        if (_isFadeOut)
        {
            long remainingFadeSamples = (_totalFadeFrames - _framesProcessed) * _channels;
            if (remainingFadeSamples <= 0)
            {
                _sourceEnded = true;
                return 0;
            }
            if (samplesToRead > remainingFadeSamples)
            {
                samplesToRead = (int)remainingFadeSamples;
            }
        }

        int samplesRead = slot.Read(buffer[..samplesToRead]);
        if (samplesRead <= 0)
        {
            _sourceEnded = true;
            return 0;
        }

        int frames = samplesRead / _channels;
        if (_framesProcessed < _totalFadeFrames)
        {
            double invTotal = 1.0 / _totalFadeFrames;
            const double halfPi = Math.PI * 0.5;
            for (int f = 0; f < frames; f++)
            {
                long frameIdx = _framesProcessed + f;
                float gain;
                if (frameIdx >= _totalFadeFrames)
                {
                    gain = _isFadeOut ? 0.0f : 1.0f;
                }
                else
                {
                    double t = frameIdx * invTotal;
                    double angle = t * halfPi;
                    gain = _isFadeOut ? (float)Math.Cos(angle) : (float)Math.Sin(angle);
                }

                int baseIdx = f * _channels;
                for (int c = 0; c < _channels; c++)
                {
                    buffer[baseIdx + c] *= gain;
                }
            }
        }
        else if (_isFadeOut)
        {
            buffer[..samplesRead].Clear();
        }

        _framesProcessed += frames;
        if (_isFadeOut && _framesProcessed >= _totalFadeFrames)
        {
            _sourceEnded = true;
        }

        return samplesRead;
    }
}

/// <summary>
/// Dual-slot 32-bit float audio stream provider (Active Slot + Prepared Next Slot).
/// Supports both sample-accurate Gapless playback and equal-power Crossfade via <see cref="MixingSampleProvider"/>,
/// with lock-free, allocation-free audio-thread processing and off-thread cleanup/UI notification.
/// </summary>
internal sealed class DualSlotSampleProvider : ISampleProvider, IDisposable
{
    private const double MinTrackSecondsForCrossfade = 30.0;
    private const double MinEffectiveCrossfadeSeconds = 0.35;

    private readonly IDisposable?[] _retireRing = new IDisposable?[16];
    private readonly TrackSlot?[] _transitionRing = new TrackSlot?[8];
    private readonly AutoResetEvent _workerSignal = new(false);
    private readonly RegisteredWaitHandle _workerWaitHandle;
    private readonly Action<TrackSlot> _onSlotPromoted;
    private readonly MixingSampleProvider _mixer;
    private readonly CrossfadeGainSampleProvider _fadeOutGainInput;
    private readonly CrossfadeGainSampleProvider _fadeInGainInput;

    private TrackSlot? _activeSlot;
    private TrackSlot? _preparedSlot;
    private TrackSlot? _fadingOutSlot;
    private long _crossfadeSecondsBits;
    private volatile bool _isCrossfading;
    private int _cancelCrossfadeRequested;
    private int _retireWriteIdx = -1;
    private int _transitionWriteIdx = -1;
    private int _transitionReadIdx = -1;
    private int _retirePending;
    private int _isProcessingSignals;
    private int _activeReads;
    private volatile bool _disposed;

    public WaveFormat WaveFormat { get; }

    public DualSlotSampleProvider(
        WaveFormat engineWaveFormat,
        TrackSlot initialSlot,
        double crossfadeSeconds,
        Action<TrackSlot> onSlotPromoted)
    {
        WaveFormat = engineWaveFormat;
        _activeSlot = initialSlot;
        _onSlotPromoted = onSlotPromoted;
        _crossfadeSecondsBits = BitConverter.DoubleToInt64Bits(Math.Clamp(crossfadeSeconds, 0.0, 12.0));
        _mixer = new MixingSampleProvider(engineWaveFormat) { ReadFully = false };
        _fadeOutGainInput = new CrossfadeGainSampleProvider(engineWaveFormat);
        _fadeInGainInput = new CrossfadeGainSampleProvider(engineWaveFormat);
        _workerWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _workerSignal,
            static (state, _) => ((DualSlotSampleProvider)state!).ProcessBackgroundSignals(),
            this,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public TrackSlot? ActiveSlot => Volatile.Read(ref _activeSlot);

    public bool HasPreparedSlot => Volatile.Read(ref _preparedSlot) != null;

    public bool IsCrossfading => _isCrossfading;

    public double CrossfadeSeconds
    {
        get => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _crossfadeSecondsBits));
        set => Interlocked.Exchange(ref _crossfadeSecondsBits, BitConverter.DoubleToInt64Bits(Math.Clamp(value, 0.0, 12.0)));
    }

    public void RequestCancelCrossfade()
    {
        if (_isCrossfading)
        {
            Volatile.Write(ref _cancelCrossfadeRequested, 1);
        }
    }

    public void SetPreparedSlot(TrackSlot? next)
    {
        if (_disposed)
        {
            if (next != null)
            {
                DisposeInBackground(next);
            }
            return;
        }

        TrackSlot? previous = Interlocked.Exchange(ref _preparedSlot, next);
        if (previous != null && !ReferenceEquals(previous, next))
        {
            DisposeInBackground(previous);
        }
    }

    public void ClearPreparedSlot()
    {
        TrackSlot? previous = Interlocked.Exchange(ref _preparedSlot, null);
        if (previous != null)
        {
            DisposeInBackground(previous);
        }
    }

    public void RetireFromAudioThread(IDisposable disposable)
    {
        int idx = (int)((uint)Interlocked.Increment(ref _retireWriteIdx) % (uint)_retireRing.Length);
        IDisposable? overflow = Interlocked.Exchange(ref _retireRing[idx], disposable);
        Volatile.Write(ref _retirePending, 1);
        _workerSignal.Set();
        if (overflow != null)
        {
            // Defensive fallback only if >16 retirements queued faster than ThreadPool drains them.
            DisposeInBackground(overflow);
        }
    }

    public int Read(Span<float> buffer)
    {
        if (_disposed || buffer.IsEmpty)
            return 0;

        Interlocked.Increment(ref _activeReads);
        try
        {
            if (_disposed)
                return 0;

            if (Interlocked.Exchange(ref _cancelCrossfadeRequested, 0) != 0 && _isCrossfading)
            {
                EndCrossfadeOnAudioThread();
            }

            if (_isCrossfading)
            {
                int mixed = _mixer.Read(buffer);
                if (_fadeOutGainInput.SourceEnded && _fadeInGainInput.IsFadeCompleted)
                {
                    EndCrossfadeOnAudioThread();
                }

                if (mixed > 0 || Volatile.Read(ref _activeSlot) == null)
                    return mixed;
            }

            // Check if a prepared track should begin equal-power crossfade before active slot EOF.
            TrackSlot? currentActive = Volatile.Read(ref _activeSlot);
            TrackSlot? currentPrepared = Volatile.Read(ref _preparedSlot);
            if (currentActive != null && currentPrepared != null &&
                TryStartCrossfadeOnAudioThread(currentActive))
            {
                int mixed = _mixer.Read(buffer);
                if (_fadeOutGainInput.SourceEnded && _fadeInGainInput.IsFadeCompleted)
                {
                    EndCrossfadeOnAudioThread();
                }
                return mixed;
            }

            int totalWritten = 0;
            while (totalWritten < buffer.Length && !_disposed)
            {
                TrackSlot? active = Volatile.Read(ref _activeSlot);
                if (active == null)
                    break;

                int read = active.Read(buffer[totalWritten..]);
                totalWritten += read;
                if (totalWritten >= buffer.Length)
                    break;

                // Current active slot drained to EOF (gapless or too short for crossfade). Promote standby slot cleanly.
                TrackSlot? next = Interlocked.Exchange(ref _preparedSlot, null);
                if (next == null)
                    break;

                next.MarkPromotedWithLead(totalWritten, WaveFormat.SampleRate, WaveFormat.Channels);
                TrackSlot? previous = Interlocked.Exchange(ref _activeSlot, next);
                if (previous != null && !ReferenceEquals(previous, next))
                {
                    EnqueueRetireLockFree(previous);
                }

                EnqueueTransitionAnnouncementLockFree(next);
                _workerSignal.Set();
            }

            return totalWritten;
        }
        finally
        {
            Interlocked.Decrement(ref _activeReads);
        }
    }

    private bool TryStartCrossfadeOnAudioThread(TrackSlot active)
    {
        double configuredFade = CrossfadeSeconds;
        if (configuredFade <= 0.05)
            return false;

        if (active.HasPendingSeek || active.IsAwaitingInitialCommit)
            return false;

        TimeSpan totalA = active.TotalTime;
        if (totalA <= TimeSpan.Zero || totalA.TotalSeconds < MinTrackSecondsForCrossfade)
            return false;

        TrackSlot? peekPrepared = Volatile.Read(ref _preparedSlot);
        if (peekPrepared == null)
            return false;

        TimeSpan totalB = peekPrepared.TotalTime;
        if (totalB > TimeSpan.Zero && totalB.TotalSeconds < MinTrackSecondsForCrossfade)
            return false;

        long remainingTicks = totalA.Ticks - active.LastKnownTimeTicks;
        if (remainingTicks > TimeSpan.FromSeconds(configuredFade).Ticks)
            return false;

        double remainingSec = Math.Max(0.0, TimeSpan.FromTicks(remainingTicks).TotalSeconds);
        double effectiveFadeSec = Math.Min(configuredFade, Math.Max(0.0, remainingSec - 0.15));
        if (effectiveFadeSec < MinEffectiveCrossfadeSeconds)
            return false;

        TrackSlot? next = Interlocked.Exchange(ref _preparedSlot, null);
        if (next == null)
            return false;

        // Re-check short track guard on the claimed slot in case _preparedSlot swapped concurrently.
        if (next.TotalTime > TimeSpan.Zero && next.TotalTime.TotalSeconds < MinTrackSecondsForCrossfade)
        {
            if (Interlocked.CompareExchange(ref _preparedSlot, next, null) != null)
            {
                EnqueueRetireLockFree(next);
                _workerSignal.Set();
            }
            return false;
        }

        long totalFadeFrames = Math.Max(1, (long)Math.Round(effectiveFadeSec * WaveFormat.SampleRate));
        next.MarkPromotedWithLead(0, WaveFormat.SampleRate, WaveFormat.Channels);

        _fadeOutGainInput.Reset(active, totalFadeFrames, isFadeOut: true);
        _fadeInGainInput.Reset(next, totalFadeFrames, isFadeOut: false);

        _mixer.RemoveAllMixerInputs();
        _mixer.AddMixerInput(_fadeOutGainInput);
        _mixer.AddMixerInput(_fadeInGainInput);

        TrackSlot? staleFadingOut = Interlocked.Exchange(ref _fadingOutSlot, active);
        if (staleFadingOut != null && !ReferenceEquals(staleFadingOut, active))
        {
            EnqueueRetireLockFree(staleFadingOut);
        }

        Volatile.Write(ref _activeSlot, next);
        Volatile.Write(ref _cancelCrossfadeRequested, 0);
        _isCrossfading = true;

        EnqueueTransitionAnnouncementLockFree(next);
        _workerSignal.Set();
        return true;
    }

    private void EndCrossfadeOnAudioThread()
    {
        _isCrossfading = false;
        _mixer.RemoveAllMixerInputs();
        _fadeOutGainInput.Clear();
        _fadeInGainInput.Clear();

        TrackSlot? finished = Interlocked.Exchange(ref _fadingOutSlot, null);
        if (finished != null && !ReferenceEquals(finished, Volatile.Read(ref _activeSlot)))
        {
            EnqueueRetireLockFree(finished);
            _workerSignal.Set();
        }
    }

    private void EnqueueRetireLockFree(IDisposable item)
    {
        int idx = (int)((uint)Interlocked.Increment(ref _retireWriteIdx) % (uint)_retireRing.Length);
        IDisposable? previous = Interlocked.Exchange(ref _retireRing[idx], item);
        Volatile.Write(ref _retirePending, 1);
        if (previous != null)
        {
            DisposeInBackground(previous);
        }
    }

    private void EnqueueTransitionAnnouncementLockFree(TrackSlot promoted)
    {
        int nextWrite = _transitionWriteIdx + 1;
        int idx = (int)((uint)nextWrite % (uint)_transitionRing.Length);
        Volatile.Write(ref _transitionRing[idx], promoted);
        Volatile.Write(ref _transitionWriteIdx, nextWrite);
    }

    private void ProcessBackgroundSignals()
    {
        if (_disposed || Interlocked.CompareExchange(ref _isProcessingSignals, 1, 0) != 0)
            return;

        try
        {
            while (!_disposed)
            {
                bool didWork = false;
                Volatile.Write(ref _retirePending, 0);
                for (int i = 0; i < _retireRing.Length; i++)
                {
                    IDisposable? retired = Interlocked.Exchange(ref _retireRing[i], null);
                    if (retired != null)
                    {
                        didWork = true;
                        try { retired.Dispose(); } catch { }
                    }
                }

                while (!_disposed)
                {
                    int writeSnapshot = Volatile.Read(ref _transitionWriteIdx);
                    int readSnapshot = Volatile.Read(ref _transitionReadIdx);
                    if (readSnapshot >= writeSnapshot)
                        break;

                    didWork = true;
                    int nextRead = readSnapshot + 1;
                    int idx = (int)((uint)nextRead % (uint)_transitionRing.Length);
                    TrackSlot? slot = Interlocked.Exchange(ref _transitionRing[idx], null);
                    Volatile.Write(ref _transitionReadIdx, nextRead);

                    if (slot != null && !_disposed)
                    {
                        try
                        {
                            _onSlotPromoted(slot);
                        }
                        catch (Exception ex)
                        {
                            Trace.WriteLine($"[DualSlotSampleProvider] Transition callback error: {ex.Message}");
                        }
                    }
                }

                if (!didWork)
                    break;
            }
        }
        finally
        {
            Volatile.Write(ref _isProcessingSignals, 0);
        }

        if (!_disposed &&
            (Volatile.Read(ref _retirePending) != 0 ||
             Volatile.Read(ref _transitionReadIdx) < Volatile.Read(ref _transitionWriteIdx)))
        {
            _workerSignal.Set();
        }
    }

    private static void DisposeInBackground(IDisposable disposable)
    {
        ThreadPool.QueueUserWorkItem(static state =>
        {
            if (state is IDisposable d)
            {
                try { d.Dispose(); } catch { }
            }
        }, disposable);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        var sw = new SpinWait();
        long deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.15);
        while (Volatile.Read(ref _activeReads) > 0 && Stopwatch.GetTimestamp() < deadline)
        {
            sw.SpinOnce();
        }

        try { _workerWaitHandle.Unregister(null); } catch { }
        try { _workerSignal.Dispose(); } catch { }

        TrackSlot? fadingOut = Interlocked.Exchange(ref _fadingOutSlot, null);
        if (fadingOut != null)
        {
            try { fadingOut.Dispose(); } catch { }
        }

        TrackSlot? prepared = Interlocked.Exchange(ref _preparedSlot, null);
        if (prepared != null && !ReferenceEquals(prepared, fadingOut))
        {
            try { prepared.Dispose(); } catch { }
        }

        TrackSlot? active = Interlocked.Exchange(ref _activeSlot, null);
        if (active != null && !ReferenceEquals(active, prepared) && !ReferenceEquals(active, fadingOut))
        {
            try { active.Dispose(); } catch { }
        }

        for (int i = 0; i < _retireRing.Length; i++)
        {
            IDisposable? retired = Interlocked.Exchange(ref _retireRing[i], null);
            if (retired != null)
            {
                try { retired.Dispose(); } catch { }
            }
        }
    }
}
