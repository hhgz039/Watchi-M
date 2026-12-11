namespace WatchiM.Models;

/// <summary>
/// Sort criteria for the local music library song list.
/// </summary>
public enum LibrarySortMode
{
    AddedDate = 0,
    Duration = 1,
    FileSize = 2
}

public sealed record LibrarySortOption(LibrarySortMode Mode, string Label)
{
    public override string ToString() => Label;
}
