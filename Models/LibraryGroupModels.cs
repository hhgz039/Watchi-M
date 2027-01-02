using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using WatchiM.Services;

namespace WatchiM.Models;

/// <summary>
/// Top-level iOS segmented control modes in the Music Library.
/// </summary>
public enum LibrarySegment
{
    All = 0,
    Playlists = 1,
    Artists = 2,
    Albums = 3
}

/// <summary>
/// Song list display layout modes in the Music Library.
/// </summary>
public enum LibraryLayoutMode
{
    SingleColumn = 0,
    TwoColumn = 1
}

/// <summary>
/// Grouped artist summary for the Artists view.
/// </summary>
public sealed class ArtistGroup : ObservableObject
{
    private ImageSource? _coverThumbnail;
    private int _coverLoadState;

    public required string Name { get; init; }
    public int SongCount { get; init; }
    public string? CoverCachePath { get; init; }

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
        private set
        {
            Volatile.Write(ref _coverLoadState, value != null ? 2 : 0);
            SetProperty(ref _coverThumbnail, value);
        }
    }

    public required IReadOnlyList<LibrarySong> Songs { get; init; }
    public string Subtitle => Services.LocalizationService.Instance.Format("StrCommon_SongCountShort", SongCount);
}

/// <summary>
/// Grouped album card model for the iOS Liquid Glass Albums grid.
/// </summary>
public sealed class AlbumGroup : ObservableObject
{
    private ImageSource? _coverThumbnail;
    private int _coverLoadState;

    public required string AlbumName { get; init; }
    public required string ArtistName { get; init; }
    public int SongCount { get; init; }
    public string? CoverCachePath { get; init; }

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
        private set
        {
            Volatile.Write(ref _coverLoadState, value != null ? 2 : 0);
            SetProperty(ref _coverThumbnail, value);
        }
    }

    public required IReadOnlyList<LibrarySong> Songs { get; init; }
    public string MetaText => Services.LocalizationService.Instance.Format("StrCommon_ArtistSongCount", ArtistName, SongCount);
}

/// <summary>
/// Row container for virtualized album grid rendering.
/// </summary>
public sealed class AlbumRowGroup
{
    public required IReadOnlyList<AlbumGroup> Items { get; init; }
}

/// <summary>
/// Two-column song row container for virtualized library song grid rendering.
/// </summary>
public sealed class SongRowPair
{
    public required LibrarySong Left { get; init; }
    public LibrarySong? Right { get; init; }
}

/// <summary>
/// Lightweight selectable wrapper for quickly picking music library songs to add into a playlist.
/// </summary>
public sealed partial class PlaylistPickerItem : ObservableObject
{
    public required LibrarySong Song { get; init; }
    public bool IsAlreadyInPlaylist { get; init; }
    public bool CanSelect => !IsAlreadyInPlaylist;

    [ObservableProperty]
    private bool _isSelected;

    public string DisplayTitle => Song.DisplayTitle;
    public string DisplayArtist => Song.DisplayArtist;
    public string DisplayAlbum => Song.DisplayAlbum;
    public string DurationText => Song.DurationText;
    public ImageSource? CoverThumbnail => Song.CoverThumbnail;
}
