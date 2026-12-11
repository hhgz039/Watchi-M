using System.Windows.Media;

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
public sealed class ArtistGroup
{
    public required string Name { get; init; }
    public int SongCount { get; init; }
    public ImageSource? CoverThumbnail { get; init; }
    public required IReadOnlyList<LibrarySong> Songs { get; init; }
    public string Subtitle => $"{SongCount} 首";
}

/// <summary>
/// Grouped album card model for the iOS Liquid Glass Albums grid.
/// </summary>
public sealed class AlbumGroup
{
    public required string AlbumName { get; init; }
    public required string ArtistName { get; init; }
    public int SongCount { get; init; }
    public ImageSource? CoverThumbnail { get; init; }
    public required IReadOnlyList<LibrarySong> Songs { get; init; }
    public string MetaText => $"{ArtistName} · {SongCount} 首";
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
