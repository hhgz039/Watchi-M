using System.IO;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WatchiM.Audio;

/// <summary>
/// Holds an opened audio stream and its 32-bit float ISampleProvider entry point.
/// </summary>
public sealed class DecodedAudioStream : IDisposable
{
    public required WaveStream Reader { get; init; }
    public required ISampleProvider SampleProvider { get; init; }
    public required string FormatTag { get; init; }
    public required int SourceSampleRate { get; init; }
    public required int SourceBitsPerSample { get; init; }

    public void Dispose()
    {
        Reader.Dispose();
    }
}

/// <summary>
/// Decodes local audio files (MP3, FLAC, WAV, OGG, etc.) into a unified 32-bit float ISampleProvider.
/// </summary>
public static class AudioDecoderFactory
{
    public static readonly string[] SupportedExtensions =
    [
        ".mp3", ".flac", ".wav", ".ogg", ".opus", ".m4a", ".aac", ".wma", ".aiff", ".aif"
    ];

    public static bool IsSupportedAudioFile(string path)
    {
        string ext = Path.GetExtension(path);
        return SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static DecodedAudioStream Open(string filePath, int knownSampleRate = 0, int knownBitsPerSample = 0)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        WaveStream? reader = null;

        try
        {
            ISampleProvider sampleProvider;
            string formatTag;
            int sourceBits;

            (reader, sampleProvider, formatTag, sourceBits) = OpenWithFallback(filePath, ext);

            // Normalize mono tracks to stereo so stereo WASAPI endpoints and EQ work consistently.
            if (sampleProvider.WaveFormat.Channels == 1)
            {
                sampleProvider = new MonoToStereoSampleProvider(sampleProvider);
            }

            // Always prefer the actual decoded WaveFormat rate for output matching; use TagLib for bit depth/telemetry.
            int sourceRate = sampleProvider.WaveFormat.SampleRate > 0
                ? sampleProvider.WaveFormat.SampleRate
                : (knownSampleRate > 0 ? knownSampleRate : 44100);

            if (knownBitsPerSample > 0)
            {
                sourceBits = knownBitsPerSample;
            }
            else if (sourceBits <= 0)
            {
                try
                {
                    using var tagFile = TagLib.File.Create(filePath);
                    if (tagFile.Properties.BitsPerSample > 0)
                    {
                        sourceBits = tagFile.Properties.BitsPerSample;
                    }
                }
                catch
                {
                    // Keep decoded stream telemetry if TagLib inspection fails.
                }
            }

            DecodedAudioStream stream = new()
            {
                Reader = reader,
                SampleProvider = sampleProvider,
                FormatTag = formatTag,
                SourceSampleRate = sourceRate,
                SourceBitsPerSample = sourceBits
            };
            reader = null;
            return stream;
        }
        finally
        {
            reader?.Dispose();
        }
    }

    private static (WaveStream Reader, ISampleProvider Provider, string FormatTag, int SourceBits) OpenWithFallback(
        string filePath,
        string ext)
    {
        switch (ext)
        {
            case ".ogg":
            {
                VorbisWaveReader? vorbis = null;
                try
                {
                    vorbis = new VorbisWaveReader(filePath);
                    WaveStream reader = vorbis;
                    ISampleProvider provider = vorbis;
                    vorbis = null;
                    int bits = provider.WaveFormat.BitsPerSample > 0 ? provider.WaveFormat.BitsPerSample : 32;
                    return (reader, provider, "OGG", bits);
                }
                catch
                {
                    vorbis?.Dispose();
                    // Fall back to MediaFoundation (e.g. Opus-in-Ogg when OS codec extension is present).
                    return OpenMediaFoundation(filePath, "OGG");
                }
            }

            case ".mp3":
            {
                Mp3FileReaderBase? mp3 = null;
                try
                {
                    mp3 = new Mp3FileReaderBase(filePath, static wf => new AcmMp3FrameDecompressor(wf));
                    ISampleProvider provider = mp3.ToSampleProvider();
                    WaveStream reader = mp3;
                    mp3 = null;
                    int bits = reader.WaveFormat.BitsPerSample > 0 ? reader.WaveFormat.BitsPerSample : 16;
                    return (reader, provider, "MP3", bits);
                }
                catch
                {
                    mp3?.Dispose();
                    // Broken Xing headers or malformed frames may still open through MediaFoundation.
                    return OpenMediaFoundation(filePath, "MP3");
                }
            }

            case ".wav":
            {
                WaveFileReader? wav = null;
                try
                {
                    wav = new WaveFileReader(filePath);
                    ISampleProvider provider = wav.ToSampleProvider();
                    WaveStream reader = wav;
                    wav = null;
                    return (reader, provider, "WAV", reader.WaveFormat.BitsPerSample);
                }
                catch
                {
                    wav?.Dispose();
                    // Compressed WAV formats (ADPCM, MP3-in-WAV) fall back to MediaFoundation.
                    return OpenMediaFoundation(filePath, "WAV");
                }
            }

            case ".aiff":
            case ".aif":
            {
                AiffFileReader? aiff = null;
                try
                {
                    aiff = new AiffFileReader(filePath);
                    ISampleProvider provider = aiff.ToSampleProvider();
                    WaveStream reader = aiff;
                    aiff = null;
                    return (reader, provider, ext.TrimStart('.').ToUpperInvariant(), reader.WaveFormat.BitsPerSample);
                }
                catch
                {
                    aiff?.Dispose();
                    return OpenMediaFoundation(filePath, ext.TrimStart('.').ToUpperInvariant());
                }
            }

            default:
                string tag = string.IsNullOrWhiteSpace(ext) ? "AUDIO" : ext.TrimStart('.').ToUpperInvariant();
                return OpenMediaFoundation(filePath, tag);
        }
    }

    private static (WaveStream Reader, ISampleProvider Provider, string FormatTag, int SourceBits) OpenMediaFoundation(
        string filePath,
        string formatTag)
    {
        MediaFoundationReader? mf = null;
        try
        {
            mf = new MediaFoundationReader(filePath);
            ISampleProvider provider = mf.ToSampleProvider();
            WaveStream reader = mf;
            mf = null;
            return (reader, provider, formatTag, reader.WaveFormat.BitsPerSample);
        }
        catch
        {
            mf?.Dispose();
            throw;
        }
    }
}
