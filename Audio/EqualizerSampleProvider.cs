using NAudio.Dsp;
using NAudio.Wave;

namespace WatchiM.Audio;

/// <summary>
/// Thread-safe 10-band cascaded BiQuad PeakingEQ ISampleProvider with per-block coefficient smoothing
/// and automatic headroom preamp compensation to prevent clipping and switching pops.
/// </summary>
public sealed class EqualizerSampleProvider : ISampleProvider
{
    public static readonly float[] BandFrequencies =
    [
        31f, 62f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f
    ];

    public static readonly string[] BandLabels =
    [
        "31Hz", "62Hz", "125Hz", "250Hz", "500Hz", "1kHz", "2kHz", "4kHz", "8kHz", "16kHz"
    ];

    // Standard ~1-octave Q for smooth adjacent band transitions without resonant spikes.
    public const float DefaultBandQ = 1.05f;
    private const float BandQ = DefaultBandQ;
    private const int ControlBlockFrames = 32;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly float _smoothCoeff;
    private readonly BiQuadFilter[,] _filters;
    private readonly bool[] _bandSupported = new bool[10];
    private readonly float[] _targetGains = new float[10];
    private readonly float[] _currentGains = new float[10];
    private volatile bool _isEnabled = true;
    private float _currentEnabledMix;
    private float _currentPreamp = 1.0f;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public EqualizerSampleProvider(ISampleProvider source, IReadOnlyList<double>? initialGains = null, bool isEnabled = true)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
        _isEnabled = isEnabled;
        _currentEnabledMix = isEnabled ? 1.0f : 0.0f;

        // ~18ms smoothing time constant per 32-frame control block.
        double blockSeconds = ControlBlockFrames / (double)_sampleRate;
        _smoothCoeff = 1.0f - MathF.Exp((float)(-blockSeconds / 0.018));

        _filters = new BiQuadFilter[_channels, 10];
        float nyquistLimit = _sampleRate * 0.45f;

        for (int b = 0; b < 10; b++)
        {
            bool supported = BandFrequencies[b] <= nyquistLimit;
            _bandSupported[b] = supported;

            float gain = supported && initialGains != null && b < initialGains.Count
                ? ClampGain((float)initialGains[b])
                : 0f;
            _targetGains[b] = gain;
            _currentGains[b] = isEnabled ? gain : 0f;

            float freq = Math.Min(BandFrequencies[b], nyquistLimit);
            for (int c = 0; c < _channels; c++)
            {
                _filters[c, b] = BiQuadFilter.PeakingEQ(_sampleRate, freq, BandQ, _currentGains[b]);
            }
        }

        _currentPreamp = ComputeAutoPreampLinear(_currentGains);
    }

    public void UpdateBandGain(int bandIndex, double gainDb)
    {
        if (bandIndex < 0 || bandIndex >= 10)
            return;

        float target = _bandSupported[bandIndex] ? ClampGain((float)gainDb) : 0f;
        Volatile.Write(ref _targetGains[bandIndex], target);
    }

    public void UpdateAllBands(IReadOnlyList<double> gains)
    {
        int count = Math.Min(10, gains.Count);
        for (int i = 0; i < count; i++)
        {
            UpdateBandGain(i, gains[i]);
        }
        for (int i = count; i < 10; i++)
        {
            UpdateBandGain(i, 0.0);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead == 0)
            return 0;

        float targetMix = _isEnabled ? 1.0f : 0.0f;
        int totalFrames = samplesRead / _channels;
        int frameIndex = 0;

        while (frameIndex < totalFrames)
        {
            int blockFrames = Math.Min(ControlBlockFrames, totalFrames - frameIndex);
            float targetPreamp = StepSmoothingAndUpdateFilters(targetMix);

            // Fast clean pass-through when EQ is bypassed OR all 10 bands are settled flat at 0 dB.
            bool isSettledIdentity = MathF.Abs(_currentEnabledMix - targetMix) < 0.001f
                                     && MathF.Abs(_currentPreamp - 1.0f) < 0.001f
                                     && AreAllCurrentGainsNearZero();
            if (isSettledIdentity)
            {
                frameIndex += blockFrames;
                continue;
            }

            float preampStep = (targetPreamp - _currentPreamp) / blockFrames;
            int sampleBase = offset + frameIndex * _channels;

            for (int f = 0; f < blockFrames; f++)
            {
                _currentPreamp += preampStep;
                int framePos = sampleBase + f * _channels;

                for (int c = 0; c < _channels; c++)
                {
                    float sample = buffer[framePos + c] * _currentPreamp;
                    for (int b = 0; b < 10; b++)
                    {
                        if (_bandSupported[b] && MathF.Abs(_currentGains[b]) >= 0.01f)
                        {
                            sample = _filters[c, b].Transform(sample);
                        }
                    }
                    buffer[framePos + c] = sample;
                }
            }

            _currentPreamp = targetPreamp;
            frameIndex += blockFrames;
        }

        // Apply current preamp attenuation to any sub-frame trailing samples so no sample bypasses headroom control.
        int processedSamples = totalFrames * _channels;
        for (int i = processedSamples; i < samplesRead; i++)
        {
            buffer[offset + i] *= _currentPreamp;
        }

        return samplesRead;
    }

    private float StepSmoothingAndUpdateFilters(float targetMix)
    {
        if (MathF.Abs(targetMix - _currentEnabledMix) > 0.0005f)
        {
            _currentEnabledMix += (targetMix - _currentEnabledMix) * _smoothCoeff;
        }
        else
        {
            _currentEnabledMix = targetMix;
        }

        for (int b = 0; b < 10; b++)
        {
            if (!_bandSupported[b])
            {
                _currentGains[b] = 0f;
                continue;
            }

            float desired = Volatile.Read(ref _targetGains[b]) * _currentEnabledMix;
            float current = _currentGains[b];
            float diff = desired - current;

            if (MathF.Abs(diff) > 0.005f)
            {
                float next = current + diff * _smoothCoeff;
                _currentGains[b] = next;
                for (int c = 0; c < _channels; c++)
                {
                    _filters[c, b].SetPeakingEq(_sampleRate, BandFrequencies[b], BandQ, next);
                }
            }
            else if (diff != 0f)
            {
                _currentGains[b] = desired;
                for (int c = 0; c < _channels; c++)
                {
                    _filters[c, b].SetPeakingEq(_sampleRate, BandFrequencies[b], BandQ, desired);
                }
            }
        }

        return ComputeAutoPreampLinear(_currentGains);
    }

    private bool AreAllCurrentGainsNearZero()
    {
        for (int b = 0; b < 10; b++)
        {
            if (MathF.Abs(_currentGains[b]) >= 0.01f)
                return false;
        }
        return true;
    }

    private static float ComputeAutoPreampLinear(float[] gains)
    {
        float maxPositiveDb = 0f;
        float overlapBoostDb = 0f;

        for (int b = 0; b < 10; b++)
        {
            float g = gains[b];
            if (g > maxPositiveDb)
            {
                maxPositiveDb = g;
            }
            if (g > 0f && b + 1 < 10 && gains[b + 1] > 0f)
            {
                // Adjacent PeakingEQ bands overlap by ~35% of the smaller boost.
                overlapBoostDb = MathF.Max(overlapBoostDb, MathF.Min(g, gains[b + 1]) * 0.35f);
            }
        }

        float effectivePeakDb = maxPositiveDb + overlapBoostDb;
        if (effectivePeakDb <= 0.1f)
            return 1.0f;

        // Attenuate headroom proportionally to prevent 0dBFS music from clipping in headphones.
        float preampDb = -MathF.Min(12.0f, effectivePeakDb * 0.78f);
        return MathF.Pow(10f, preampDb / 20f);
    }

    private static float ClampGain(float db) => Math.Clamp(db, -12f, 12f);
}
