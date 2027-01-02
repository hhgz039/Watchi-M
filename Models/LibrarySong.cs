using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using WatchiM.Services;

namespace WatchiM.Models;

/// <summary>
/// Represents a song indexed in the local music library with cached metadata and thumbnail path.
/// </summary>
public partial class LibrarySong : ObservableObject
{
    private string? _normalizedPathCache;

    public string FilePath { get; init; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    public long FileSizeBytes { get; set; }
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
    public int CustomOrder { get; set; }
    public string FormatTag { get; set; } = string.Empty;
    public string? CoverCachePath { get; set; }

    private ImageSource? _coverThumbnail;
    private int _coverLoadState;

    [JsonIgnore]
    public ImageSource? CoverThumbnail
    {
        get => MetadataService.GetOrRequestLazyThumbnail(
            CoverCachePath,
            ref _coverThumbnail,
            ref _coverLoadState,
            loaded =>
            {
                Volatile.Write(ref _coverLoadState, 2);
                if (loaded != null)
                {
                    CoverThumbnail = loaded;
                }
            });
        set
        {
            Volatile.Write(ref _coverLoadState, value != null ? 2 : 0);
            SetProperty(ref _coverThumbnail, value);
        }
    }

    public void ResetCoverThumbnail()
    {
        Volatile.Write(ref _coverThumbnail, null);
        Volatile.Write(ref _coverLoadState, 0);
        OnPropertyChanged(nameof(CoverThumbnail));
    }

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isCurrentPlaying;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isMultiSelected;

    [JsonIgnore]
    public string NormalizedPath
    {
        get
        {
            if (_normalizedPathCache != null)
                return _normalizedPathCache;

            if (string.IsNullOrWhiteSpace(FilePath))
            {
                _normalizedPathCache = string.Empty;
                return _normalizedPathCache;
            }

            try
            {
                _normalizedPathCache = Path.GetFullPath(FilePath);
            }
            catch
            {
                _normalizedPathCache = string.Empty;
            }
            return _normalizedPathCache;
        }
    }

    [JsonIgnore]
    public TimeSpan Duration => TimeSpan.FromSeconds(double.IsFinite(DurationSeconds) ? Math.Max(0, DurationSeconds) : 0);

    [JsonIgnore]
    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(Title)
            ? SafeGetFileNameWithoutExtension(FilePath)
            : Title;

    private static string SafeGetFileNameWithoutExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try { return Path.GetFileNameWithoutExtension(path); }
        catch { return path; }
    }

    [JsonIgnore]
    public string DisplayArtist =>
        string.IsNullOrWhiteSpace(Artist) ? Services.LocalizationService.Instance.GetString("StrCommon_UnknownArtist") : Artist;

    [JsonIgnore]
    public string DisplayAlbum =>
        string.IsNullOrWhiteSpace(Album) ? Services.LocalizationService.Instance.GetString("StrCommon_UnknownAlbum") : Album;

    [JsonIgnore]
    public string DurationText =>
        Duration.TotalHours >= 1
            ? Duration.ToString(@"h\:mm\:ss")
            : Duration.ToString(@"mm\:ss");
}
