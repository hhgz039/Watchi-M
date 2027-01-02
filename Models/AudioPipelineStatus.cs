namespace WatchiM.Models;

/// <summary>
/// Represents the active audio pipeline telemetry shown in the sound settings panel.
/// </summary>
public sealed class AudioPipelineStatus
{
    public string Format { get; init; } = "-";
    public int SampleRate { get; init; }
    public int BitsPerSample { get; init; }
    public bool IsExclusive { get; init; }
    public bool IsPlaying { get; init; }
    public string DeviceName { get; init; } = string.Empty;

    public string Summary
    {
        get
        {
            var loc = Services.LocalizationService.Instance;
            if (SampleRate <= 0)
            {
                return IsExclusive
                    ? loc.GetString("StrAudio_StandbyExclusive")
                    : loc.GetString("StrAudio_StandbyShared");
            }

            string khz = (SampleRate / 1000.0).ToString("0.#");
            string bits = BitsPerSample > 0 ? $"{BitsPerSample}-bit" : loc.GetString("StrAudio_UnknownBits");
            string mode = IsExclusive ? loc.GetString("StrAudio_ModeExclusive") : loc.GetString("StrAudio_ModeShared");
            return $"{Format} · {khz}kHz / {bits} · {mode}";
        }
    }
}
