using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WatchiM.Models;

/// <summary>
/// Represents a local audio track in the playlist.
/// </summary>
public partial class TrackItem : ObservableObject
{
    public string FilePath { get; init; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public TimeSpan Duration { get; set; }
    public string FormatTag { get; set; } = string.Empty;
    public int SampleRate { get; set; }
    public int BitsPerSample { get; set; }

    [ObservableProperty]
    private bool _isPlaying;

    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(Title)
            ? Path.GetFileNameWithoutExtension(FilePath)
            : Title;

    public string DisplayArtist =>
        string.IsNullOrWhiteSpace(Artist) ? Services.LocalizationService.Instance.GetString("StrCommon_UnknownArtist") : Artist;

    public string DurationText =>
        Duration.TotalHours >= 1
            ? Duration.ToString(@"h\:mm\:ss")
            : Duration.ToString(@"mm\:ss");
}
