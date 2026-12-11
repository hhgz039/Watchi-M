using NAudio.Wave;

namespace WatchiM.Audio;

/// <summary>
/// Stereo-linked lookahead envelope peak limiter placed after the equalizer in the 32-bit float DSP chain.
/// Applies DC blocking, a 1.5 ms lookahead window for transparent transient gain reduction, and a hard safety ceiling.
/// </summary>
public sealed class SoftLimiterSampleProvider : ISampleProvider
{
    private const float Threshold = 0.94f;
    private const float HardCeiling = 0.995f;
    private const float DcBlockerCoeff = 0.9985f;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly float _attackCoeff;
    private readonly float _releaseCoeff;
    private readonly int _lookaheadFrames;
    private readonly float[] _delayBuffer;
    private readonly float[] _dcPrevIn;
    private readonly float[] _dcPrevOut;
    private int _delayWriteFrame;
    private int _queuedLookaheadFrames;
    private volatile bool _isEnabled;
    private float _envelopeGain = 1.0f;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public SoftLimiterSampleProvider(ISampleProvider source, bool isEnabled = true)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        int sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
        _attackCoeff = MathF.Exp(-1.0f / (0.0005f * sampleRate));  // 0.5 ms fast peak catch
        _releaseCoeff = MathF.Exp(-1.0f / (0.100f * sampleRate));  // 100 ms smooth recovery
        _lookaheadFrames = Math.Max(1, (int)(sampleRate * 0.0015)); // 1.5 ms lookahead buffer
        _delayBuffer = new float[_lookaheadFrames * _channels];
        _dcPrevIn = new float[_channels];
        _dcPrevOut = new float[_channels];
        _isEnabled = isEnabled;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead == 0)
        {
            if (_queuedLookaheadFrames <= 0)
                return 0;

            int maxDrainFrames = Math.Min(_queuedLookaheadFrames, count / _channels);
            int drainedSamples = maxDrainFrames * _channels;
            for (int f = 0; f < maxDrainFrames; f++)
            {
                int readFrame = (_delayWriteFrame - _queuedLookaheadFrames + _lookaheadFrames) % _lookaheadFrames;
                int bufBase = readFrame * _channels;
                int outBase = offset + f * _channels;
                float gain = StepGainForCurrentLookaheadWindow();
                for (int c = 0; c < _channels; c++)
                {
                    float sample = _delayBuffer[bufBase + c];
                    _delayBuffer[bufBase + c] = 0f;
                    buffer[outBase + c] = _isEnabled ? Math.Clamp(sample * gain, -HardCeiling, HardCeiling) : sample;
                }
                _queuedLookaheadFrames--;
            }
            return drainedSamples;
        }

        int frames = samplesRead / _channels;
        for (int f = 0; f < frames; f++)
        {
            int framePos = offset + f * _channels;
            int writeBase = _delayWriteFrame * _channels;

            for (int c = 0; c < _channels; c++)
            {
                float input = buffer[framePos + c];
                // First-order DC blocker removes DC offset so it never triggers sustained gain reduction.
                float dcRemoved = input - _dcPrevIn[c] + DcBlockerCoeff * _dcPrevOut[c];
                _dcPrevIn[c] = input;
                _dcPrevOut[c] = dcRemoved;

                if (_queuedLookaheadFrames < _lookaheadFrames)
                {
                    _delayBuffer[writeBase + c] = dcRemoved;
                    buffer[framePos + c] = 0f;
                }
                else
                {
                    float delayed = _delayBuffer[writeBase + c];
                    _delayBuffer[writeBase + c] = dcRemoved;
                    buffer[framePos + c] = delayed;
                }
            }

            if (_queuedLookaheadFrames < _lookaheadFrames)
            {
                _queuedLookaheadFrames++;
            }

            float gain = StepGainForCurrentLookaheadWindow();
            for (int c = 0; c < _channels; c++)
            {
                buffer[framePos + c] = Math.Clamp(buffer[framePos + c] * gain, -HardCeiling, HardCeiling);
            }

            _delayWriteFrame = (_delayWriteFrame + 1) % _lookaheadFrames;
        }

        int processed = frames * _channels;
        for (int i = processed; i < samplesRead; i++)
        {
            buffer[offset + i] = Math.Clamp(buffer[offset + i] * _envelopeGain, -HardCeiling, HardCeiling);
        }

        return samplesRead;
    }

    private float StepGainForCurrentLookaheadWindow()
    {
        if (!_isEnabled)
        {
            // Smoothly recover toward unity gain instead of jumping instantaneously.
            _envelopeGain = _releaseCoeff * _envelopeGain + (1.0f - _releaseCoeff);
            return _envelopeGain;
        }

        float windowPeak = 0f;
        for (int i = 0; i < _delayBuffer.Length; i++)
        {
            float abs = MathF.Abs(_delayBuffer[i]);
            if (abs > windowPeak)
            {
                windowPeak = abs;
            }
        }

        float targetGain = windowPeak > Threshold ? Threshold / windowPeak : 1.0f;
        float coeff = targetGain < _envelopeGain ? _attackCoeff : _releaseCoeff;
        _envelopeGain = coeff * _envelopeGain + (1.0f - coeff) * targetGain;
        return _envelopeGain;
    }
}
