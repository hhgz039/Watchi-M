namespace WatchiM.Models;

/// <summary>
/// Persistent application settings serialized to JSON.
/// </summary>
public sealed class AppSettings
{
    public List<string> PlaylistPaths { get; set; } = [];
    public string? CurrentTrackPath { get; set; }
    public double Volume { get; set; } = 0.80;
    public bool IsShuffleEnabled { get; set; }
    public PlaybackMode PlaybackMode { get; set; } = PlaybackMode.ListLoop;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? PlayerWindowLeft { get; set; }
    public double? PlayerWindowTop { get; set; }
    public double? LibraryWindowLeft { get; set; }
    public double? LibraryWindowTop { get; set; }
    public double? PanelWindowLeft { get; set; }
    public double? PanelWindowTop { get; set; }
    public bool IsTopmost { get; set; }
    public double VinylSecondsPerRevolution { get; set; } = 8.0;
    public string? AudioDeviceId { get; set; }
    public bool UseExclusiveMode { get; set; }
    public bool IsEqualizerEnabled { get; set; } = true;
    public double[] EqualizerGains { get; set; } = new double[10];
    public List<CustomEqualizerPresetData> CustomEqualizerPresets { get; set; } = [];
    public string? ActiveEqualizerPresetName { get; set; }
    public bool IsSoftLimiterEnabled { get; set; } = true;
    public double CrossfadeSeconds { get; set; }
    public bool IsPanelPinned { get; set; }
    public double PlayerScale { get; set; } = 1.0;
    public double PlayerFontSize { get; set; } = 22.0;
    public double LyricLineSpacing { get; set; } = 5.0;
    public bool Is3DLyricsEnabled { get; set; }
    public LyricDisplayMode LyricDisplayMode { get; set; } = LyricDisplayMode.Classic;
    public double Lyrics3DAngle { get; set; } = 38.0;
    public bool IsLyricContrastBoostEnabled { get; set; } = true;
    public double LyricOutlineStrength { get; set; } = 12.0;
    public VinylSpindleMode VinylSpindleMode { get; set; } = VinylSpindleMode.FrostedCap;
    public bool IsSpindleSmartAvoidanceEnabled { get; set; } = true;
    public bool IsVinyl3DTiltEnabled { get; set; }
    public VinylDisplayMode VinylDisplayMode { get; set; } = VinylDisplayMode.Classic;
    public PlayerModelKind PlayerModelKind { get; set; } = PlayerModelKind.DaFeiYu;
    public bool IsShaderAccelerationEnabled { get; set; } = true;
    public PerformanceMode PerformanceMode { get; set; } = PerformanceMode.Auto;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool AutoDownloadUpdates { get; set; } = true;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public DateTimeOffset? LastUpdateFailureUtc { get; set; }
    public double LibraryWidth { get; set; } = 900;
    public double LibraryHeight { get; set; } = 580;
    public double LibraryFontSize { get; set; } = 13.0;
    public bool IsDarkTheme { get; set; }
    public string Language { get; set; } = AppLanguage.ZhCN;
    public double GlassOpacityPercent { get; set; } = 70.0;
    public bool HasCompletedOnboarding { get; set; }
    public LibrarySortMode LibrarySortMode { get; set; } = LibrarySortMode.AddedDate;
    public bool LibrarySortDescending { get; set; } = true;
    public LibraryLayoutMode LibraryLayoutMode { get; set; } = LibraryLayoutMode.TwoColumn;
    public List<string> LibraryFolders { get; set; } = [];
}
