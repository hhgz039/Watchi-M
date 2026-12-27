using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WatchiM.Models;

/// <summary>
/// Represents a user-created playlist referencing songs from the local music library.
/// </summary>
public partial class CustomPlaylist : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isSelected;

    public List<string> SongPaths { get; set; } = [];
}
