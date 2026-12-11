namespace WatchiM.Models;

/// <summary>
/// Represents a single timed lyric line.
/// </summary>
public sealed class LyricLine
{
    public TimeSpan Time { get; init; }
    public string Text { get; init; } = string.Empty;
}
