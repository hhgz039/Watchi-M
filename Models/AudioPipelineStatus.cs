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
            if (SampleRate <= 0)
            {
                return IsExclusive ? "待机 · WASAPI 独占" : "待机 · WASAPI 共享";
            }

            string khz = (SampleRate / 1000.0).ToString("0.#");
            string bits = BitsPerSample > 0 ? $"{BitsPerSample}-bit" : "未知位深";
            string mode = IsExclusive ? "WASAPI 独占" : "WASAPI 共享";
            return $"{Format} · {khz}kHz / {bits} · {mode}";
        }
    }
}
