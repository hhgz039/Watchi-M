using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WatchiM.Audio;
using WatchiM.Models;
using WatchiM.Services;
using Application = System.Windows.Application;

namespace WatchiM.ViewModels;

/// <summary>
/// ViewModel for the main floating desktop player window.
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AudioEngine _audioEngine;
    private readonly PlaylistService _playlistService;
    private readonly MetadataService _metadataService;
    private readonly LrcParserService _lrcParserService;
    private readonly FileDialogService _fileDialogService;
    private readonly TrayIconService _trayIconService;
    private readonly ThemeService _themeService;
    private readonly DispatcherTimer _progressTimer;

    private IReadOnlyList<LyricLine> _lyrics = Array.Empty<LyricLine>();
    private int _activeLyricIndex = -1;
    private bool _lyricsInitializedForTrack;
    private bool _isScrubbing;
    private int _pendingSeekOps;
    private bool _isUpdatingPositionFromEngine;
    private double _preMuteVolume = 0.8;
    private bool _deferLibraryScaleUpdates;
    private bool _hasPendingLibraryScaleUpdate;
    private CancellationTokenSource? _trackSwitchCts;
    private CancellationTokenSource? _prepareNextCts;
    private TrackItem? _preparedNextTrack;
    private long _preparedNextToken;
    private bool _prepareAttemptedForCurrentTrack;
    private long _nextPrepareTokenSeed;
    private long _lastProgressTickStamp;
    private long _playArrivalOrder;
    private long _latestCommittedArrivalOrder;
    private int _activeTrackSwitchCount;
    private volatile bool _disposed;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private TrackItem? _currentTrack;

    [ObservableProperty]
    private ImageSource? _currentCover;

    [ObservableProperty]
    private double _positionSeconds;

    [ObservableProperty]
    private double _durationSeconds = 1;

    [ObservableProperty]
    private TimeSpan _positionTime;

    [ObservableProperty]
    private TimeSpan _durationTime;

    [ObservableProperty]
    private double _volume = 0.8;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShuffleEnabled))]
    [NotifyPropertyChangedFor(nameof(LoopModeTooltip))]
    private PlaybackMode _playbackMode = PlaybackMode.ListLoop;

    public bool IsShuffleEnabled => PlaybackMode == PlaybackMode.Shuffle;

    [ObservableProperty]
    private double _vinylSecondsPerRevolution = 8.0;

    [ObservableProperty]
    private bool _isTopmost;

    [ObservableProperty]
    private bool _isPanelOpen;

    [ObservableProperty]
    private bool _isVolumePopupOpen;

    [ObservableProperty]
    private bool _isLibraryViewOpen;

    [ObservableProperty]
    private double _playerScale = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentLyricFontSize))]
    [NotifyPropertyChangedFor(nameof(SecondaryLyricFontSize))]
    [NotifyPropertyChangedFor(nameof(Mid3DLyricFontSize))]
    [NotifyPropertyChangedFor(nameof(Far3DLyricFontSize))]
    [NotifyPropertyChangedFor(nameof(LyricAreaFixedHeight))]
    private double _playerFontSize = 22.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LyricLineMargin))]
    [NotifyPropertyChangedFor(nameof(LyricAreaFixedHeight))]
    private double _lyricLineSpacing = 5.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryAutoScale))]
    private double _libraryWidth = 900;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryAutoScale))]
    private double _libraryHeight = 580;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryAutoScale))]
    private bool _isLibraryMaximized;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryAutoScale))]
    private double _maximizedLibraryWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryAutoScale))]
    private double _maximizedLibraryHeight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryBodyFontSize))]
    [NotifyPropertyChangedFor(nameof(LibraryTitleFontSize))]
    [NotifyPropertyChangedFor(nameof(LibraryMetaFontSize))]
    private double _libraryFontSize = 13.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClassicLyricsMode))]
    [NotifyPropertyChangedFor(nameof(IsPerspective3DLyricsMode))]
    [NotifyPropertyChangedFor(nameof(IsUltraTilt3DLyricsMode))]
    [NotifyPropertyChangedFor(nameof(IsLyricsHidden))]
    [NotifyPropertyChangedFor(nameof(IsLyricsVisible))]
    [NotifyPropertyChangedFor(nameof(Is3DLyricsEnabled))]
    private LyricDisplayMode _lyricDisplayMode = LyricDisplayMode.Classic;

    [ObservableProperty]
    private double _lyrics3DAngle = 38.0;

    public bool IsClassicLyricsMode => LyricDisplayMode == LyricDisplayMode.Classic;
    public bool IsPerspective3DLyricsMode => LyricDisplayMode == LyricDisplayMode.Perspective3D;
    public bool IsUltraTilt3DLyricsMode => LyricDisplayMode == LyricDisplayMode.UltraTilt3D;
    public bool IsLyricsHidden => LyricDisplayMode == LyricDisplayMode.Hidden;
    public bool IsLyricsVisible => LyricDisplayMode != LyricDisplayMode.Hidden;
    public bool Is3DLyricsEnabled => LyricDisplayMode is LyricDisplayMode.UltraTilt3D or LyricDisplayMode.Perspective3D;

    public double? PlayerWindowLeft { get; private set; }
    public double? PlayerWindowTop { get; private set; }
    public double? LibraryWindowLeft { get; private set; }
    public double? LibraryWindowTop { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LyricFarOpacity))]
    [NotifyPropertyChangedFor(nameof(LyricMidOpacity))]
    private bool _isLyricContrastBoostEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LyricOutlineShadowOpacity))]
    [NotifyPropertyChangedFor(nameof(LyricOutlineBlurRadius))]
    [NotifyPropertyChangedFor(nameof(PreviewLyricGlowOpacity))]
    private double _lyricOutlineStrength = 12.0;

    public double LyricFarOpacity => IsLyricContrastBoostEnabled ? 0.66 : 0.34;
    public double LyricMidOpacity => IsLyricContrastBoostEnabled ? 0.88 : 0.64;
    public double LyricOutlineShadowOpacity
    {
        get
        {
            double effectScale = ShaderAccelerationService.Instance.EffectScale;
            if (LyricOutlineStrength <= 0.5 || effectScale <= 0.05)
                return 0.0;

            double t = Math.Clamp(LyricOutlineStrength / 100.0, 0.0, 1.0);
            return Math.Round((0.18 + 0.72 * t) * effectScale, 3);
        }
    }
    public double PreviewLyricGlowOpacity => IsDarkTheme
        ? Math.Round(LyricOutlineShadowOpacity * 0.85, 3)
        : Math.Round(LyricOutlineShadowOpacity * 0.55, 3);
    public double LyricOutlineBlurRadius
    {
        get
        {
            double effectScale = ShaderAccelerationService.Instance.EffectScale;
            if (LyricOutlineStrength <= 0.5 || effectScale <= 0.05)
                return 0.0;

            double t = Math.Clamp(LyricOutlineStrength / 100.0, 0.0, 1.0);
            return Math.Round((1.1 + 4.4 * t) * effectScale, 2);
        }
    }
    public double UltraTiltMidBlurRadius => 0.0;
    public double UltraTiltFarBlurRadius => Math.Round(0.85 * ShaderAccelerationService.Instance.EffectScale, 2);

    private bool _isSuppressingShaderSync;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShaderAccelerationStatusText))]
    [NotifyPropertyChangedFor(nameof(UseGpuShaderEffects))]
    [NotifyPropertyChangedFor(nameof(UseSoftwareFallbackEffects))]
    private bool _isShaderAccelerationEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShaderAccelerationStatusText))]
    [NotifyPropertyChangedFor(nameof(UseGpuShaderEffects))]
    [NotifyPropertyChangedFor(nameof(UseSoftwareFallbackEffects))]
    private PerformanceMode _performanceMode = PerformanceMode.Auto;

    public IReadOnlyList<LocalizedChoice<PerformanceMode>> PerformanceModeOptions { get; } =
    [
        new(PerformanceMode.PerformanceFirst, "StrPerf_First"),
        new(PerformanceMode.Auto, "StrPerf_Auto"),
        new(PerformanceMode.PowerSaver, "StrPerf_PowerSaver")
    ];

    public int HardwareRenderTier => ShaderAccelerationService.Instance.RenderTier;

    public bool UseGpuShaderEffects => ShaderAccelerationService.Instance.UseGpuShaderEffects;

    public bool UseSoftwareFallbackEffects => IsShaderAccelerationEnabled && !ShaderAccelerationService.Instance.UseGpuShaderEffects;

    public string ShaderAccelerationStatusText => ShaderAccelerationService.Instance.StatusSummary;

    [ObservableProperty]
    private IReadOnlyList<LyricLine> _timedLyrics = Array.Empty<LyricLine>();

    [ObservableProperty]
    private int _activeTimedLyricIndex = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFrostedSpindleMode))]
    [NotifyPropertyChangedFor(nameof(IsSubtleHoleSpindleMode))]
    [NotifyPropertyChangedFor(nameof(IsHiddenSpindleMode))]
    private VinylSpindleMode _vinylSpindleMode = VinylSpindleMode.FrostedCap;

    [ObservableProperty]
    private bool _isSpindleSmartAvoidanceEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClassicVinylMode))]
    [NotifyPropertyChangedFor(nameof(IsTilt3DVinylMode))]
    [NotifyPropertyChangedFor(nameof(IsPulse3DVinylMode))]
    [NotifyPropertyChangedFor(nameof(IsVinylHidden))]
    [NotifyPropertyChangedFor(nameof(IsChibiModelVinylMode))]
    [NotifyPropertyChangedFor(nameof(IsDaFeiYuActive))]
    [NotifyPropertyChangedFor(nameof(IsMikuActive))]
    private VinylDisplayMode _vinylDisplayMode = VinylDisplayMode.Classic;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDaFeiYuModelSelected))]
    [NotifyPropertyChangedFor(nameof(IsMikuModelSelected))]
    [NotifyPropertyChangedFor(nameof(IsDaFeiYuActive))]
    [NotifyPropertyChangedFor(nameof(IsMikuActive))]
    private PlayerModelKind _playerModelKind = PlayerModelKind.DaFeiYu;

    private VinylDisplayMode _lastVisibleVinylMode = VinylDisplayMode.Classic;

    public bool IsClassicVinylMode => VinylDisplayMode == VinylDisplayMode.Classic;
    public bool IsTilt3DVinylMode => VinylDisplayMode == VinylDisplayMode.Tilt3D;
    public bool IsPulse3DVinylMode => VinylDisplayMode == VinylDisplayMode.Pulse3D;
    public bool IsVinylHidden => VinylDisplayMode == VinylDisplayMode.Hidden;
    public bool IsChibiModelVinylMode => VinylDisplayMode == VinylDisplayMode.ChibiModel;
    public bool IsDaFeiYuModelSelected => PlayerModelKind == PlayerModelKind.DaFeiYu;
    public bool IsMikuModelSelected => PlayerModelKind == PlayerModelKind.Miku;
    public bool IsDaFeiYuActive => IsChibiModelVinylMode && IsDaFeiYuModelSelected;
    public bool IsMikuActive => IsChibiModelVinylMode && IsMikuModelSelected;

    public bool IsFrostedSpindleMode => VinylSpindleMode == VinylSpindleMode.FrostedCap;
    public bool IsSubtleHoleSpindleMode => VinylSpindleMode == VinylSpindleMode.SubtleHole;
    public bool IsHiddenSpindleMode => VinylSpindleMode == VinylSpindleMode.Hidden;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeName))]
    [NotifyPropertyChangedFor(nameof(PreviewLyricGlowOpacity))]
    private bool _isDarkTheme;

    [ObservableProperty]
    private double _glassOpacityPercent = 70.0;

    [ObservableProperty]
    private bool _hasCompletedOnboarding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChineseLanguage))]
    [NotifyPropertyChangedFor(nameof(IsEnglishLanguage))]
    [NotifyPropertyChangedFor(nameof(IsJapaneseLanguage))]
    [NotifyPropertyChangedFor(nameof(IsKoreanLanguage))]
    private string _language = AppLanguage.ZhCN;

    public bool IsChineseLanguage => Language == AppLanguage.ZhCN;
    public bool IsEnglishLanguage => Language == AppLanguage.EnUS;
    public bool IsJapaneseLanguage => Language == AppLanguage.JaJP;
    public bool IsKoreanLanguage => Language == AppLanguage.KoKR;

    public IReadOnlyList<LocalizedChoice<string>> LanguageOptions { get; } =
    [
        new(AppLanguage.ZhCN, "简体中文", isLiteral: true),
        new(AppLanguage.EnUS, "English", isLiteral: true),
        new(AppLanguage.JaJP, "日本語", isLiteral: true),
        new(AppLanguage.KoKR, "한국어", isLiteral: true)
    ];

    public IReadOnlyList<LocalizedChoice<LyricDisplayMode>> LyricDisplayModeOptions { get; } =
    [
        new(LyricDisplayMode.Classic, "StrSet_ModeClassic"),
        new(LyricDisplayMode.UltraTilt3D, "StrSet_ModeUltraTilt"),
        new(LyricDisplayMode.Perspective3D, "StrSet_Mode3D"),
        new(LyricDisplayMode.Hidden, "StrSet_ModeHidden")
    ];

    public IReadOnlyList<LocalizedChoice<VinylDisplayMode>> VinylDisplayModeOptions { get; } =
    [
        new(VinylDisplayMode.Classic, "StrSet_ModeClassic"),
        new(VinylDisplayMode.Tilt3D, "StrSet_Mode3D"),
        new(VinylDisplayMode.Pulse3D, "StrSet_VinylPulse"),
        new(VinylDisplayMode.ChibiModel, "StrSet_VinylModel"),
        new(VinylDisplayMode.Hidden, "StrSet_ModeHidden")
    ];

    public IReadOnlyList<LocalizedChoice<PlayerModelKind>> PlayerModelOptions { get; } =
    [
        new(PlayerModelKind.DaFeiYu, "StrSet_ModelDaFeiYu"),
        new(PlayerModelKind.Miku, "miku", isLiteral: true)
    ];

    public IReadOnlyList<LocalizedChoice<VinylSpindleMode>> VinylSpindleModeOptions { get; } =
    [
        new(VinylSpindleMode.FrostedCap, "StrSet_SpindleCap"),
        new(VinylSpindleMode.SubtleHole, "StrSet_SpindleHole"),
        new(VinylSpindleMode.Hidden, "StrSet_SpindleHidden")
    ];

    public string ThemeName => LocalizationService.Instance.GetString(IsDarkTheme ? "StrTheme_Dark" : "StrTheme_Light");
    public string ThemeLabelText => LocalizationService.Instance.Format("StrTheme_LabelFmt", ThemeName);
    public string LibraryAutoScaleText => LocalizationService.Instance.Format("StrSet_AutoScaleFmt", LibraryAutoScale);

    public double CurrentLyricFontSize
    {
        get
        {
            double baseSize = Math.Clamp(PlayerFontSize, 16.0, 32.0);
            int len = CurrentLyricText?.Length ?? 0;
            if (len <= 24) return baseSize;
            if (len <= 40) return Math.Round(baseSize * 0.84, 1);
            if (len <= 60) return Math.Round(baseSize * 0.75, 1);
            return Math.Round(baseSize * 0.68, 1);
        }
    }

    public double SecondaryLyricFontSize => Math.Round(Math.Clamp(PlayerFontSize * 0.62, 11.0, 20.0), 1);
    public double Mid3DLyricFontSize => Math.Round(Math.Clamp(PlayerFontSize * 0.76, 12.0, 24.0), 1);
    public double Far3DLyricFontSize => Math.Round(Math.Clamp(PlayerFontSize * 0.64, 11.0, 20.0), 1);

    /// <summary>
    /// Constant height for the lyric display container (scales only with settings, never per-line text length)
    /// so player transport buttons never jump up and down on long wrapped lyrics.
    /// </summary>
    public double LyricAreaFixedHeight
    {
        get
        {
            double font = Math.Clamp(PlayerFontSize, 16.0, 32.0);
            double gap = Math.Clamp(LyricLineSpacing, 0.0, 18.0);
            return Math.Round(144.0 + font * 2.8 + gap * 4.0);
        }
    }

    public System.Windows.Thickness LyricLineMargin => new(0, 0, 0, Math.Clamp(LyricLineSpacing, 0.0, 18.0));

    public double LibraryBodyFontSize => Math.Round(Math.Clamp(LibraryFontSize, 11.0, 18.0), 1);
    public double LibraryTitleFontSize => Math.Round(LibraryBodyFontSize + 2.0, 1);
    public double LibraryMetaFontSize => Math.Round(Math.Max(10.0, LibraryBodyFontSize - 2.0), 1);

    public double LibraryAutoScale
    {
        get
        {
            double w = IsLibraryMaximized && MaximizedLibraryWidth > 0 ? MaximizedLibraryWidth : LibraryWidth;
            double h = IsLibraryMaximized && MaximizedLibraryHeight > 0 ? MaximizedLibraryHeight : LibraryHeight;
            double ratio = Math.Min(w / 900.0, h / 580.0);
            return Math.Round(Math.Clamp(ratio, 0.88, 1.75), 3);
        }
    }

    public LibrarySortMode LibrarySortMode { get; set; } = LibrarySortMode.AddedDate;
    public bool LibrarySortDescending { get; set; } = true;
    public LibraryLayoutMode LibraryLayoutMode { get; set; } = LibraryLayoutMode.TwoColumn;

    [ObservableProperty]
    private LyricLine? _prev2Lyric;

    [ObservableProperty]
    private LyricLine? _previousLyric;

    [ObservableProperty]
    private LyricLine? _currentLyric;

    [ObservableProperty]
    private LyricLine? _nextLyric;

    [ObservableProperty]
    private LyricLine? _next2Lyric;

    [ObservableProperty]
    private string _prev2LyricText = string.Empty;

    [ObservableProperty]
    private string _previousLyricText = "Watchi M";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentLyricFontSize))]
    private string _currentLyricText = LocalizationService.Instance.GetString("StrPlayer_DefaultLyric");

    [ObservableProperty]
    private string _nextLyricText = string.Empty;

    [ObservableProperty]
    private string _next2LyricText = string.Empty;

    [ObservableProperty]
    private bool _hasTimedLyrics;

    [ObservableProperty]
    private int _lyricChangeToken;

    [ObservableProperty]
    private string? _statusNotification;

    public event EventHandler? TogglePanelRequested;
    public event EventHandler? OpenOnboardingGuideRequested;
    public event EventHandler? MinimizeWindowRequested;
    public event EventHandler? ToggleMaximizeRequested;
    public event EventHandler? MinimizeToTrayRequested;
    public event EventHandler? ExitApplicationRequested;
    public event EventHandler? PersistStateRequested;

    public string LoopModeTooltip => PlaybackMode switch
    {
        PlaybackMode.ListLoop => LocalizationService.Instance.GetString("StrMode_ListLoop"),
        PlaybackMode.SingleLoop => LocalizationService.Instance.GetString("StrMode_SingleLoop"),
        PlaybackMode.Sequential => LocalizationService.Instance.GetString("StrMode_Sequential"),
        PlaybackMode.Shuffle => LocalizationService.Instance.GetString("StrMode_Shuffle"),
        _ => LocalizationService.Instance.GetString("StrMode_ListLoop")
    };

    public MainViewModel(
        AudioEngine audioEngine,
        PlaylistService playlistService,
        MetadataService metadataService,
        LrcParserService lrcParserService,
        FileDialogService fileDialogService,
        TrayIconService trayIconService,
        ThemeService themeService)
    {
        _audioEngine = audioEngine;
        _playlistService = playlistService;
        _metadataService = metadataService;
        _lrcParserService = lrcParserService;
        _fileDialogService = fileDialogService;
        _trayIconService = trayIconService;
        _themeService = themeService;

        _audioEngine.PlaybackStateChanged += OnAudioPlaybackStateChanged;
        _audioEngine.TrackEnded += OnAudioTrackEnded;
        _audioEngine.PreparedTrackActivated += OnAudioPreparedTrackActivated;
        _audioEngine.StatusMessageRaised += OnAudioStatusMessageRaised;
        _playlistService.NextTrackInvalidated += OnPlaylistNextTrackInvalidated;
        ShaderAccelerationService.Instance.TelemetryUpdated += OnShaderTelemetryUpdated;
        ShaderAccelerationService.Instance.SchedulingChanged += OnShaderSchedulingChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;

        _progressTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(ShaderAccelerationService.Instance.ProgressTimerIntervalMs)
        };
        _progressTimer.Tick += OnProgressTick;
    }

    partial void OnIsPlayingChanged(bool value)
    {
        if (value)
        {
            if (!_isScrubbing && _pendingSeekOps == 0)
            {
                ApplyPositionAndLyricsFromEngine();
            }
            _lastProgressTickStamp = Stopwatch.GetTimestamp();
            _progressTimer.Interval = TimeSpan.FromMilliseconds(ShaderAccelerationService.Instance.ProgressTimerIntervalMs);
            if (!_progressTimer.IsEnabled)
            {
                _progressTimer.Start();
            }
        }
        else
        {
            if (_progressTimer.IsEnabled)
            {
                _progressTimer.Stop();
            }
            if (!_isScrubbing && _pendingSeekOps == 0)
            {
                ApplyPositionAndLyricsFromEngine();
            }
        }
    }

    public void InitializeFromSettings(AppSettings settings)
    {
        Volume = settings.Volume;
        PlaybackMode mode = Enum.IsDefined(settings.PlaybackMode)
            ? settings.PlaybackMode
            : PlaybackMode.ListLoop;
        if (settings.IsShuffleEnabled && mode != PlaybackMode.Shuffle)
        {
            mode = PlaybackMode.Shuffle;
        }
        PlaybackMode = mode;
        VinylSecondsPerRevolution = settings.VinylSecondsPerRevolution;
        PlayerScale = Math.Clamp(settings.PlayerScale <= 0 ? 1.0 : settings.PlayerScale, 0.65, 1.60);
        PlayerFontSize = Math.Clamp(settings.PlayerFontSize <= 0 ? 22.0 : settings.PlayerFontSize, 16.0, 32.0);
        LyricLineSpacing = Math.Clamp(settings.LyricLineSpacing < 0 ? 5.0 : settings.LyricLineSpacing, 0.0, 18.0);
        LibraryWidth = Math.Clamp(settings.LibraryWidth <= 0 ? 900 : settings.LibraryWidth, 780, 1800);
        LibraryHeight = Math.Clamp(settings.LibraryHeight <= 0 ? 580 : settings.LibraryHeight, 520, 1200);
        LibraryFontSize = Math.Clamp(settings.LibraryFontSize <= 0 ? 13.0 : settings.LibraryFontSize, 11.0, 18.0);
        LyricDisplayMode mode3d = Enum.IsDefined(settings.LyricDisplayMode) ? settings.LyricDisplayMode : LyricDisplayMode.Classic;
        if (settings.Is3DLyricsEnabled && mode3d == LyricDisplayMode.Classic)
        {
            mode3d = LyricDisplayMode.UltraTilt3D;
        }
        LyricDisplayMode = mode3d;
        Lyrics3DAngle = Math.Clamp(settings.Lyrics3DAngle, -45.0, 65.0);
        VinylSpindleMode = Enum.IsDefined(settings.VinylSpindleMode) ? settings.VinylSpindleMode : VinylSpindleMode.FrostedCap;
        IsSpindleSmartAvoidanceEnabled = settings.IsSpindleSmartAvoidanceEnabled;
        VinylDisplayMode vinylMode = Enum.IsDefined(settings.VinylDisplayMode)
            ? settings.VinylDisplayMode
            : VinylDisplayMode.Classic;
        if (settings.IsVinyl3DTiltEnabled && vinylMode == VinylDisplayMode.Classic)
        {
            vinylMode = VinylDisplayMode.Tilt3D;
        }
        VinylDisplayMode = vinylMode;
        PlayerModelKind = Enum.IsDefined(settings.PlayerModelKind)
            ? settings.PlayerModelKind
            : PlayerModelKind.DaFeiYu;
        IsLyricContrastBoostEnabled = settings.IsLyricContrastBoostEnabled;
        LyricOutlineStrength = Math.Clamp(settings.LyricOutlineStrength, 0.0, 100.0);
        _isSuppressingShaderSync = true;
        try
        {
            IsShaderAccelerationEnabled = settings.IsShaderAccelerationEnabled;
            PerformanceMode = Enum.IsDefined(settings.PerformanceMode) ? settings.PerformanceMode : PerformanceMode.Auto;
        }
        finally
        {
            _isSuppressingShaderSync = false;
        }
        ShaderAccelerationService.Instance.Configure(IsShaderAccelerationEnabled, PerformanceMode);
        RefreshShaderDerivedProperties();
        _themeService.ApplyLibraryTypographyAndScale(LibraryFontSize, LibraryAutoScale);
        GlassOpacityPercent = Math.Clamp(settings.GlassOpacityPercent, 35.0, 100.0);
        _themeService.SetGlassOpacity(GlassOpacityPercent);
        HasCompletedOnboarding = settings.HasCompletedOnboarding;
        Language = AppLanguage.Normalize(settings.Language);
        IsDarkTheme = settings.IsDarkTheme;
        _themeService.ApplyTheme(IsDarkTheme, animate: false);
        _trayIconService.ApplyTheme(IsDarkTheme);
        LibrarySortMode = Enum.IsDefined(settings.LibrarySortMode)
            ? settings.LibrarySortMode
            : LibrarySortMode.AddedDate;
        LibrarySortDescending = settings.LibrarySortDescending;
        LibraryLayoutMode = Enum.IsDefined(typeof(LibraryLayoutMode), settings.LibraryLayoutMode)
            ? settings.LibraryLayoutMode
            : LibraryLayoutMode.TwoColumn;
        IsTopmost = settings.IsTopmost;
        _trayIconService.UpdateTopmostState(IsTopmost);

        PlayerWindowLeft = settings.PlayerWindowLeft ?? settings.WindowLeft;
        PlayerWindowTop = settings.PlayerWindowTop ?? settings.WindowTop;
        LibraryWindowLeft = settings.LibraryWindowLeft;
        LibraryWindowTop = settings.LibraryWindowTop;

        _audioEngine.ConfigureAudioSettings(
            settings.AudioDeviceId,
            settings.UseExclusiveMode,
            settings.IsEqualizerEnabled,
            settings.EqualizerGains,
            settings.IsSoftLimiterEnabled,
            settings.Volume,
            settings.CrossfadeSeconds);

        RefreshEmptyLyrics();
        _ = RestoreSavedPlaylistSafeAsync(settings.PlaylistPaths ?? [], settings.CurrentTrackPath);
    }

    private async Task RestoreSavedPlaylistSafeAsync(List<string> savedPaths, string? currentTrackPath)
    {
        try
        {
            await RestoreSavedPlaylistAsync(savedPaths, currentTrackPath).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
                ShowNotification(LocalizationService.Instance.Format("StrMsg_RestorePlaylistFailed", ex.Message)));
        }
    }

    private async Task RestoreSavedPlaylistAsync(List<string> savedPaths, string? currentTrackPath)
    {
        var candidatePaths = new List<string>(savedPaths.Count + 1);
        candidatePaths.AddRange(savedPaths);
        if (!string.IsNullOrWhiteSpace(currentTrackPath))
        {
            candidatePaths.Add(currentTrackPath);
        }

        if (candidatePaths.Count > 0)
        {
            await _playlistService.ImportPathsAsync(candidatePaths);
        }

        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        await dispatcher.InvokeAsync(() =>
        {
            TrackItem? restored = _playlistService.SelectByPath(currentTrackPath)
                                  ?? _playlistService.Tracks.FirstOrDefault();

            if (restored != null)
            {
                _ = PrepareTrackPresentationAsync(restored, CancellationToken.None);
            }
        }, DispatcherPriority.Background);
    }

    public (double Left, double Top) GetPreferredWindowPosition(bool forLibrary, double width, double height)
    {
        double? savedLeft = forLibrary ? LibraryWindowLeft : PlayerWindowLeft;
        double? savedTop = forLibrary ? LibraryWindowTop : PlayerWindowTop;
        return SettingsService.EnsureWithinWorkArea(savedLeft, savedTop, width, height);
    }

    public void UpdateWindowPosition(bool forLibrary, double left, double top)
    {
        if (forLibrary)
        {
            LibraryWindowLeft = left;
            LibraryWindowTop = top;
        }
        else
        {
            PlayerWindowLeft = left;
            PlayerWindowTop = top;
        }
    }

    public AppSettings ExportSettings(
        bool isPanelPinned,
        double[] eqGains,
        List<CustomEqualizerPresetData> customEqPresets,
        double? panelLeft,
        double? panelTop,
        string? activeEqualizerPresetName = null,
        double crossfadeSeconds = 0.0)
    {
        return new AppSettings
        {
            PlaylistPaths = _playlistService.Tracks.Select(t => t.FilePath).ToList(),
            CurrentTrackPath = CurrentTrack?.FilePath,
            Volume = Volume,
            IsShuffleEnabled = IsShuffleEnabled,
            PlaybackMode = PlaybackMode,
            WindowLeft = PlayerWindowLeft,
            WindowTop = PlayerWindowTop,
            PlayerWindowLeft = PlayerWindowLeft,
            PlayerWindowTop = PlayerWindowTop,
            LibraryWindowLeft = LibraryWindowLeft,
            LibraryWindowTop = LibraryWindowTop,
            PanelWindowLeft = panelLeft,
            PanelWindowTop = panelTop,
            IsTopmost = IsTopmost,
            VinylSecondsPerRevolution = VinylSecondsPerRevolution,
            AudioDeviceId = _audioEngine.SelectedDeviceId,
            UseExclusiveMode = _audioEngine.UseExclusiveMode,
            IsEqualizerEnabled = _audioEngine.IsEqualizerEnabled,
            EqualizerGains = eqGains,
            CustomEqualizerPresets = customEqPresets,
            ActiveEqualizerPresetName = activeEqualizerPresetName,
            IsSoftLimiterEnabled = _audioEngine.IsSoftLimiterEnabled,
            CrossfadeSeconds = crossfadeSeconds,
            IsPanelPinned = isPanelPinned,
            PlayerScale = PlayerScale,
            PlayerFontSize = PlayerFontSize,
            LyricLineSpacing = LyricLineSpacing,
            Is3DLyricsEnabled = Is3DLyricsEnabled,
            LyricDisplayMode = LyricDisplayMode,
            Lyrics3DAngle = Lyrics3DAngle,
            VinylSpindleMode = VinylSpindleMode,
            IsSpindleSmartAvoidanceEnabled = IsSpindleSmartAvoidanceEnabled,
            IsVinyl3DTiltEnabled = VinylDisplayMode is VinylDisplayMode.Tilt3D or VinylDisplayMode.Pulse3D,
            VinylDisplayMode = VinylDisplayMode,
            PlayerModelKind = PlayerModelKind,
            IsShaderAccelerationEnabled = IsShaderAccelerationEnabled,
            PerformanceMode = PerformanceMode,
            IsLyricContrastBoostEnabled = IsLyricContrastBoostEnabled,
            LyricOutlineStrength = LyricOutlineStrength,
            LibraryWidth = LibraryWidth,
            LibraryHeight = LibraryHeight,
            LibraryFontSize = LibraryFontSize,
            GlassOpacityPercent = GlassOpacityPercent,
            HasCompletedOnboarding = HasCompletedOnboarding,
            Language = Language,
            IsDarkTheme = IsDarkTheme,
            LibrarySortMode = LibrarySortMode,
            LibrarySortDescending = LibrarySortDescending,
            LibraryLayoutMode = LibraryLayoutMode
        };
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
    }

    [RelayCommand]
    private void SelectLanguage(string? languageCode)
    {
        Language = AppLanguage.Normalize(languageCode);
    }

    partial void OnLanguageChanged(string value)
    {
        string normalized = AppLanguage.Normalize(value);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            Language = normalized;
            return;
        }
        LocalizationService.Instance.SetLanguage(normalized);
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var opt in PerformanceModeOptions) opt.RefreshLabel();
        foreach (var opt in LyricDisplayModeOptions) opt.RefreshLabel();
        foreach (var opt in VinylDisplayModeOptions) opt.RefreshLabel();
        foreach (var opt in PlayerModelOptions) opt.RefreshLabel();
        foreach (var opt in VinylSpindleModeOptions) opt.RefreshLabel();
        OnPropertyChanged(nameof(ThemeName));
        OnPropertyChanged(nameof(ThemeLabelText));
        OnPropertyChanged(nameof(LibraryAutoScaleText));
        OnPropertyChanged(nameof(LoopModeTooltip));
        OnPropertyChanged(nameof(ShaderAccelerationStatusText));
        if (CurrentTrack == null)
        {
            CurrentLyricText = LocalizationService.Instance.GetString("StrPlayer_DefaultLyric");
            _trayIconService.UpdateTooltip(LocalizationService.Instance.GetString("StrApp_Tooltip"));
        }
        else if (!HasTimedLyrics)
        {
            NextLyricText = LocalizationService.Instance.GetString("StrPlayer_NoLyric");
        }
    }

    partial void OnIsTopmostChanged(bool value)
    {
        _trayIconService.UpdateTopmostState(value);
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        _themeService.ApplyTheme(value, animate: true);
        _trayIconService.ApplyTheme(value);
        OnPropertyChanged(nameof(ThemeLabelText));
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsShaderAccelerationEnabledChanged(bool value)
    {
        if (_isSuppressingShaderSync)
            return;

        ShaderAccelerationService.Instance.Configure(value, PerformanceMode);
        RefreshShaderDerivedProperties();
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnPerformanceModeChanged(PerformanceMode value)
    {
        if (_isSuppressingShaderSync)
            return;

        ShaderAccelerationService.Instance.Configure(IsShaderAccelerationEnabled, value);
        RefreshShaderDerivedProperties();
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    public void SetUiIdle(bool isIdle)
    {
        if (_disposed)
            return;

        int targetMs = isIdle ? 900 : ShaderAccelerationService.Instance.ProgressTimerIntervalMs;
        if ((int)_progressTimer.Interval.TotalMilliseconds != targetMs)
        {
            _progressTimer.Interval = TimeSpan.FromMilliseconds(targetMs);
        }

        if (!isIdle && IsPlaying && _audioEngine.IsLoaded && !_isScrubbing && _pendingSeekOps == 0)
        {
            ApplyPositionAndLyricsFromEngine(forceNotifyLyrics: true);
        }
    }

    private void OnShaderTelemetryUpdated(object? sender, bool effectChanged)
    {
        if (_disposed)
            return;

        OnPropertyChanged(nameof(ShaderAccelerationStatusText));
        if (effectChanged)
        {
            RefreshShaderDerivedProperties();
        }
    }

    private void OnShaderSchedulingChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        int targetMs = ShaderAccelerationService.Instance.IsUiIdle
            ? 900
            : ShaderAccelerationService.Instance.ProgressTimerIntervalMs;
        if ((int)_progressTimer.Interval.TotalMilliseconds != targetMs)
        {
            _progressTimer.Interval = TimeSpan.FromMilliseconds(targetMs);
        }
    }

    private void RefreshShaderDerivedProperties()
    {
        OnPropertyChanged(nameof(ShaderAccelerationStatusText));
        OnPropertyChanged(nameof(UseGpuShaderEffects));
        OnPropertyChanged(nameof(UseSoftwareFallbackEffects));
        OnPropertyChanged(nameof(LyricOutlineShadowOpacity));
        OnPropertyChanged(nameof(PreviewLyricGlowOpacity));
        OnPropertyChanged(nameof(LyricOutlineBlurRadius));
        OnPropertyChanged(nameof(UltraTiltMidBlurRadius));
        OnPropertyChanged(nameof(UltraTiltFarBlurRadius));
    }

    public void RequestPersistState()
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Defers DynamicResource font/card scale recalculations during active window resize drags,
    /// then flushes a single exact update on mouse release so final static appearance is 100% identical.
    /// </summary>
    public void SetTypographyScaleDeferred(bool defer)
    {
        if (_deferLibraryScaleUpdates == defer)
            return;

        _deferLibraryScaleUpdates = defer;
        if (!defer && _hasPendingLibraryScaleUpdate)
        {
            _hasPendingLibraryScaleUpdate = false;
            _themeService.ApplyLibraryTypographyAndScale(LibraryFontSize, LibraryAutoScale);
        }
    }

    private void RequestLibraryScaleUpdate()
    {
        if (_deferLibraryScaleUpdates)
        {
            _hasPendingLibraryScaleUpdate = true;
            return;
        }
        _themeService.ApplyLibraryTypographyAndScale(LibraryFontSize, LibraryAutoScale);
    }

    partial void OnLibraryFontSizeChanged(double value)
    {
        _themeService.ApplyLibraryTypographyAndScale(value, LibraryAutoScale);
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnLibraryWidthChanged(double value) => RequestLibraryScaleUpdate();

    partial void OnLibraryHeightChanged(double value) => RequestLibraryScaleUpdate();

    partial void OnIsLibraryMaximizedChanged(bool value) => RequestLibraryScaleUpdate();

    partial void OnMaximizedLibraryWidthChanged(double value)
    {
        if (IsLibraryMaximized)
        {
            RequestLibraryScaleUpdate();
        }
    }

    partial void OnMaximizedLibraryHeightChanged(double value)
    {
        if (IsLibraryMaximized)
        {
            RequestLibraryScaleUpdate();
        }
    }

    partial void OnLyricDisplayModeChanged(LyricDisplayMode value)
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnLyrics3DAngleChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value, 1), -45.0, 65.0);
        if (Math.Abs(clamped - value) > 0.001)
        {
            Lyrics3DAngle = clamped;
            return;
        }
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ResetLyrics3DAngle()
    {
        Lyrics3DAngle = 38.0;
    }

    [RelayCommand]
    private void SelectLyricDisplayMode(string modeStr)
    {
        if (int.TryParse(modeStr, out int m) && Enum.IsDefined((LyricDisplayMode)m))
        {
            LyricDisplayMode = (LyricDisplayMode)m;
        }
    }

    [RelayCommand]
    private void ToggleHideLyrics()
    {
        LyricDisplayMode = IsLyricsHidden ? LyricDisplayMode.Classic : LyricDisplayMode.Hidden;
    }

    partial void OnIsLyricContrastBoostEnabledChanged(bool value)
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnLyricOutlineStrengthChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value), 0.0, 100.0);
        if (Math.Abs(clamped - value) > 0.001)
        {
            LyricOutlineStrength = clamped;
            return;
        }
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnVinylSpindleModeChanged(VinylSpindleMode value)
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsSpindleSmartAvoidanceEnabledChanged(bool value)
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnVinylDisplayModeChanged(VinylDisplayMode value)
    {
        if (value != VinylDisplayMode.Hidden)
        {
            _lastVisibleVinylMode = value;
        }
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnPlayerModelKindChanged(PlayerModelKind value)
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void SelectPlayerModel(string kindStr)
    {
        if (int.TryParse(kindStr, out int k) && Enum.IsDefined((PlayerModelKind)k))
        {
            PlayerModelKind = (PlayerModelKind)k;
            VinylDisplayMode = VinylDisplayMode.ChibiModel;
        }
    }

    [RelayCommand]
    private void ToggleHideVinyl()
    {
        VinylDisplayMode = IsVinylHidden
            ? (_lastVisibleVinylMode == VinylDisplayMode.Hidden ? VinylDisplayMode.Classic : _lastVisibleVinylMode)
            : VinylDisplayMode.Hidden;
    }

    [RelayCommand]
    private void ToggleChibiModel()
    {
        if (IsChibiModelVinylMode)
        {
            VinylDisplayMode = VinylDisplayMode.Classic;
        }
        else
        {
            VinylDisplayMode = VinylDisplayMode.ChibiModel;
        }
    }

    [RelayCommand]
    private void SelectVinylDisplayMode(string modeStr)
    {
        if (int.TryParse(modeStr, out int m) && Enum.IsDefined((VinylDisplayMode)m))
        {
            VinylDisplayMode = (VinylDisplayMode)m;
        }
    }

    [RelayCommand]
    private void SelectSpindleMode(string modeStr)
    {
        if (int.TryParse(modeStr, out int m) && Enum.IsDefined((VinylSpindleMode)m))
        {
            VinylSpindleMode = (VinylSpindleMode)m;
        }
    }

    partial void OnPlayerFontSizeChanged(double value)
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnLyricLineSpacingChanged(double value)
    {
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ResetPlayerTypography()
    {
        PlayerFontSize = 22.0;
        LyricLineSpacing = 5.0;
        LyricOutlineStrength = 12.0;
        Lyrics3DAngle = 38.0;
        IsLyricContrastBoostEnabled = true;
    }

    partial void OnGlassOpacityPercentChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value), 35.0, 100.0);
        if (Math.Abs(clamped - value) > 0.001)
        {
            GlassOpacityPercent = clamped;
            return;
        }
        _themeService.SetGlassOpacity(clamped);
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ResetLibraryTypography()
    {
        LibraryFontSize = 13.0;
    }

    [RelayCommand]
    private void ResetGlassOpacity()
    {
        GlassOpacityPercent = 70.0;
    }

    public void AdjustPlayerScale(double delta)
    {
        PlayerScale = Math.Round(Math.Clamp(PlayerScale + delta, 0.65, 1.60), 2);
    }

    public void ImportAndPlayPaths(IEnumerable<string> paths, bool autoPlay = true)
    {
        RunFireAndForgetSafe(ImportAndPlayPathsAsync(paths.ToList(), autoPlay), LocalizationService.Instance.GetString("StrMsg_OpImportAudio"));
    }

    public async Task ImportAndPlayPathsAsync(IReadOnlyList<string> pathList, bool autoPlay = true)
    {
        string? droppedLrc = await Task.Run(() => pathList.FirstOrDefault(
            p => Path.GetExtension(p).Equals(".lrc", StringComparison.OrdinalIgnoreCase) && File.Exists(p)));
        if (droppedLrc != null)
        {
            await LoadLrcFromFileAsync(droppedLrc);
        }

        IReadOnlyList<TrackItem> added = await _playlistService.ImportPathsAsync(pathList);
        if (added.Count > 0 && autoPlay)
        {
            PlayTrack(added[0]);
        }
    }

    public void LoadLrcFromFile(string lrcPath)
    {
        RunFireAndForgetSafe(LoadLrcFromFileAsync(lrcPath), LocalizationService.Instance.GetString("StrMsg_OpLoadLrc"));
    }

    private void RunFireAndForgetSafe(Task task, string operationName)
    {
        _ = task.ContinueWith(
            t =>
            {
                if (_disposed)
                    return;
                string msg = t.Exception?.GetBaseException().Message ?? LocalizationService.Instance.GetString("StrCommon_UnknownError");
                Application.Current?.Dispatcher.BeginInvoke(() => ShowNotification(LocalizationService.Instance.Format("StrMsg_OpFailed", operationName, msg)));
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    public async Task LoadLrcFromFileAsync(string lrcPath)
    {
        TimeSpan effectiveDuration = _audioEngine.TotalTime > TimeSpan.Zero ? _audioEngine.TotalTime : DurationTime;
        IReadOnlyList<LyricLine> loaded = await Task.Run(() => LrcParserService.LoadFromLrcFile(lrcPath, effectiveDuration));
        if (loaded.Count > 0)
        {
            _lyrics = loaded;
            TimedLyrics = loaded;
            _activeLyricIndex = -1;
            ActiveTimedLyricIndex = -1;
            _lyricsInitializedForTrack = false;
            HasTimedLyrics = true;
            TimeSpan syncPos = _audioEngine.IsLoaded && !_isScrubbing
                ? _audioEngine.CurrentTime
                : PositionTime;
            UpdateLyricsForPosition(syncPos, forceNotify: true);
        }
    }

    public void PlayTrack(TrackItem track)
    {
        _ = PlayTrackAsync(track);
    }

    private CancellationToken ReplaceTrackSwitchCts()
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource? previous = Interlocked.Exchange(ref _trackSwitchCts, next);
        DisposeCtsSafely(previous);
        return next.Token;
    }

    private void CancelAndDisposeTrackSwitchCts()
    {
        CancellationTokenSource? current = Interlocked.Exchange(ref _trackSwitchCts, null);
        DisposeCtsSafely(current);
    }

    private CancellationToken ReplacePrepareNextCts()
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource? previous = Interlocked.Exchange(ref _prepareNextCts, next);
        DisposeCtsSafely(previous);
        return next.Token;
    }

    private void CancelAndDisposePrepareNextCts()
    {
        CancellationTokenSource? current = Interlocked.Exchange(ref _prepareNextCts, null);
        DisposeCtsSafely(current);
    }

    private void InvalidateNextTrackPreparation()
    {
        CancelAndDisposePrepareNextCts();
        _preparedNextTrack = null;
        _preparedNextToken = 0;
        _prepareAttemptedForCurrentTrack = false;
        _audioEngine.InvalidatePreparedTrack();
    }

    private static void DisposeCtsSafely(CancellationTokenSource? cts)
    {
        if (cts == null)
            return;

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }

    private async Task PlayTrackAsync(TrackItem track)
    {
        if (_disposed)
            return;

        long arrivalOrder = Interlocked.Increment(ref _playArrivalOrder);
        Dispatcher uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        try
        {
            bool exists = await Task.Run(
                () => !string.IsNullOrWhiteSpace(track.FilePath) && File.Exists(track.FilePath))
                .ConfigureAwait(false);
            if (_disposed)
                return;

            await uiDispatcher.InvokeAsync(async () =>
            {
                if (_disposed)
                    return;

                if (!exists)
                {
                    ShowNotification(LocalizationService.Instance.Format("StrMsg_FileMissing", Path.GetFileName(track.FilePath)));
                    return;
                }

                // Ignore stale existence checks that were superseded by a newer valid switch request.
                if (arrivalOrder < Volatile.Read(ref _latestCommittedArrivalOrder))
                    return;

                Volatile.Write(ref _latestCommittedArrivalOrder, arrivalOrder);
                CancellationToken ct = ReplaceTrackSwitchCts();
                InvalidateNextTrackPreparation();

                _activeTrackSwitchCount++;
                Task<(ImageSource? Cover, IReadOnlyList<LyricLine> Lyrics)>? assetsTask = null;
                try
                {
                    assetsTask = LoadTrackPresentationAssetsAsync(track, ct);

                    // Execute MediaFoundation & WasapiOut init on MTA ThreadPool thread so UI stays non-blocking and COM never deadlocks.
                    bool loaded = await Task.Run(
                        () => _audioEngine.LoadAndPlay(track.FilePath, autoPlay: true, track.SampleRate, track.BitsPerSample, ct),
                        ct);

                    if (ct.IsCancellationRequested || _disposed || arrivalOrder != Volatile.Read(ref _latestCommittedArrivalOrder))
                    {
                        ObserveTaskFaults(assetsTask);
                        return;
                    }

                    if (!loaded)
                    {
                        ObserveTaskFaults(assetsTask);
                        SyncUiWithActualAudioStateAfterFailedLoad();
                        return;
                    }

                    _playlistService.SetCurrentTrack(track);
                    CurrentTrack = track;

                    TimeSpan effectiveTotal = _audioEngine.TotalTime > TimeSpan.Zero ? _audioEngine.TotalTime : track.Duration;
                    DurationTime = effectiveTotal;
                    DurationSeconds = Math.Max(1.0, effectiveTotal.TotalSeconds);
                    SetDisplayedPosition(TimeSpan.Zero, 0, updateTime: true, updateSlider: true);

                    // Reset stale lyrics from any previous track while cover/lyrics finish loading.
                    _lyrics = Array.Empty<LyricLine>();
                    TimedLyrics = _lyrics;
                    _activeLyricIndex = -1;
                    ActiveTimedLyricIndex = -1;
                    _lyricsInitializedForTrack = false;
                    HasTimedLyrics = false;
                    UpdateLyricsForPosition(TimeSpan.Zero, forceNotify: false);

                    (ImageSource? cover, IReadOnlyList<LyricLine> lyrics) = await assetsTask;
                    if (ct.IsCancellationRequested || _disposed || !ReferenceEquals(CurrentTrack, track))
                        return;

                    ApplyLoadedPresentationAssets(track, cover, lyrics);
                    ApplyPositionAndLyricsFromEngine(forceNotifyLyrics: false);
                    MaybeScheduleNextTrackPreparation();
                    PersistStateRequested?.Invoke(this, EventArgs.Empty);
                }
                catch (OperationCanceledException)
                {
                    ObserveTaskFaults(assetsTask);
                    throw;
                }
                catch (Exception ex)
                {
                    ObserveTaskFaults(assetsTask);
                    if (!ct.IsCancellationRequested && !_disposed && arrivalOrder == Volatile.Read(ref _latestCommittedArrivalOrder))
                    {
                        SyncUiWithActualAudioStateAfterFailedLoad();
                        ShowNotification(LocalizationService.Instance.Format("StrMsg_PlayFailed", ex.Message));
                    }
                }
                finally
                {
                    _activeTrackSwitchCount = Math.Max(0, _activeTrackSwitchCount - 1);
                }
            }).Task.Unwrap();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer rapid track switch.
        }
        catch (ObjectDisposedException)
        {
            // Ignored during application teardown.
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ShowNotification(LocalizationService.Instance.Format("StrMsg_SwitchTrackFailed", ex.Message));
            }
        }
    }

    private void SyncUiWithActualAudioStateAfterFailedLoad()
    {
        if (!_audioEngine.IsLoaded)
        {
            _playlistService.SetCurrentTrack(null);
            IsPlaying = false;
            CurrentTrack = null;
            CurrentCover = null;
            DurationTime = TimeSpan.Zero;
            DurationSeconds = 1;
            SetDisplayedPosition(TimeSpan.Zero, 0, updateTime: true, updateSlider: true);
            RefreshEmptyLyrics();
            PersistStateRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        IsPlaying = _audioEngine.IsPlaying;
        string? activePath = _audioEngine.CurrentFilePath;
        if (!string.IsNullOrWhiteSpace(activePath) &&
            !string.Equals(CurrentTrack?.FilePath, activePath, StringComparison.OrdinalIgnoreCase))
        {
            TrackItem? matched = _playlistService.SelectByPath(activePath);
            if (matched != null)
            {
                CurrentTrack = matched;
            }
        }
    }

    private static void ObserveTaskFaults(Task? task)
    {
        if (task == null)
            return;

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    public async Task<bool> QueueTrackNextAsync(string filePath, LibrarySong? metadataHint = null)
    {
        TrackItem? prepared = await Task.Run(() => _playlistService.CreateTrackFromFileOrHint(filePath, metadataHint));
        if (prepared == null)
        {
            ShowNotification(LocalizationService.Instance.Format("StrMsg_FileMissingOrUnsupported", Path.GetFileName(filePath)));
            return false;
        }

        Dispatcher uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        bool queued = false;
        await uiDispatcher.InvokeAsync(async () =>
        {
            (TrackItem? track, bool isAlreadyPlaying) = _playlistService.QueueAsNextTrack(prepared);
            if (track == null)
                return;

            queued = true;
            if (isAlreadyPlaying)
            {
                ShowNotification(LocalizationService.Instance.Format("StrMsg_NowPlaying", track.DisplayTitle));
                return;
            }

            if (CurrentTrack == null)
            {
                _playlistService.SetCurrentTrack(track);
                await PrepareTrackPresentationAsync(track, CancellationToken.None);
            }

            PersistStateRequested?.Invoke(this, EventArgs.Empty);
            ShowNotification(LocalizationService.Instance.Format("StrMsg_NextWillPlay", track.DisplayTitle));
        }).Task.Unwrap();

        return queued;
    }

    public bool EnqueueTrack(string filePath)
    {
        _ = EnqueueTrackAsync(filePath);
        return true;
    }

    public async Task<bool> EnqueueTrackAsync(string filePath)
    {
        return await QueueTrackNextAsync(filePath);
    }

    public void BeginScrub()
    {
        _isScrubbing = true;
        InvalidateNextTrackPreparation();
        ShaderAccelerationService.Instance.NotifyUserInteraction(1000);
    }

    public void UpdateScrubPreview(double seconds)
    {
        ShaderAccelerationService.Instance.NotifyUserInteraction(900);
        double safeSeconds = double.IsFinite(seconds) ? seconds : 0;
        double clamped = Math.Clamp(safeSeconds, 0, Math.Max(1, DurationSeconds));
        var previewTime = TimeSpan.FromSeconds(clamped);
        SetDisplayedPosition(previewTime, clamped, updateTime: true, updateSlider: true);
        UpdateLyricsForPosition(previewTime, forceNotify: false);
    }

    public void EndScrub(double seconds)
    {
        _ = EndScrubAsync(seconds);
    }

    private async Task EndScrubAsync(double seconds)
    {
        _isScrubbing = false;
        double safeSeconds = double.IsFinite(seconds) ? Math.Max(0, seconds) : 0;
        await SeekToPositionAsync(TimeSpan.FromSeconds(safeSeconds), startPlaybackIfUnloaded: false);
    }

    private async Task SeekToPositionAsync(TimeSpan requestedPosition, bool startPlaybackIfUnloaded)
    {
        if (CurrentTrack == null || _disposed)
            return;

        TrackItem track = CurrentTrack;
        _pendingSeekOps++;
        InvalidateNextTrackPreparation();
        try
        {
            bool wasUnloaded = !_audioEngine.IsLoaded;
            if (wasUnloaded)
            {
                await Task.Run(() => _audioEngine.LoadAndPlay(track.FilePath, autoPlay: false, track.SampleRate, track.BitsPerSample));
                if (!ReferenceEquals(CurrentTrack, track) || _disposed)
                    return;
            }

            TimeSpan effectiveTotal = _audioEngine.TotalTime > TimeSpan.Zero ? _audioEngine.TotalTime : DurationTime;
            if (effectiveTotal > TimeSpan.Zero)
            {
                DurationTime = effectiveTotal;
                DurationSeconds = Math.Max(1.0, effectiveTotal.TotalSeconds);
            }

            double maxSec = effectiveTotal.TotalSeconds > 0.3
                ? effectiveTotal.TotalSeconds - 0.25
                : Math.Max(0.0, effectiveTotal.TotalSeconds);
            TimeSpan target = requestedPosition < TimeSpan.Zero
                ? TimeSpan.Zero
                : (effectiveTotal > TimeSpan.Zero && requestedPosition.TotalSeconds > maxSec
                    ? TimeSpan.FromSeconds(maxSec)
                    : requestedPosition);

            SetDisplayedPosition(target, target.TotalSeconds, updateTime: true, updateSlider: true);
            UpdateLyricsForPosition(target, forceNotify: true);

            await _audioEngine.SeekAsync(target);
            if (!ReferenceEquals(CurrentTrack, track) || _disposed)
                return;

            if (wasUnloaded && startPlaybackIfUnloaded)
            {
                await Task.Run(() => _audioEngine.Play());
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ShowNotification(LocalizationService.Instance.Format("StrMsg_SeekFailed", ex.Message));
            }
        }
        finally
        {
            _pendingSeekOps = Math.Max(0, _pendingSeekOps - 1);
            if (_pendingSeekOps == 0 && !_isScrubbing && !_disposed && ReferenceEquals(CurrentTrack, track) && _audioEngine.IsLoaded)
            {
                ApplyPositionAndLyricsFromEngine(forceNotifyLyrics: true);
                MaybeScheduleNextTrackPreparation();
            }
        }
    }

    partial void OnPositionSecondsChanged(double value)
    {
        if (_isUpdatingPositionFromEngine)
            return;

        if (_isScrubbing)
        {
            double safe = double.IsFinite(value) ? value : 0.0;
            PositionTime = TimeSpan.FromSeconds(Math.Clamp(safe, 0, Math.Max(1.0, DurationSeconds)));
        }
    }

    [RelayCommand]
    private async Task TogglePlayPauseAsync()
    {
        if (_disposed)
            return;

        if (CurrentTrack == null)
        {
            if (_playlistService.Tracks.Count > 0)
            {
                PlayTrack(_playlistService.Tracks[0]);
            }
            else
            {
                OpenFiles();
            }
            return;
        }

        TrackItem track = CurrentTrack;
        try
        {
            if (!_audioEngine.IsLoaded)
            {
                bool loaded = await Task.Run(() => _audioEngine.LoadAndPlay(track.FilePath, autoPlay: true, track.SampleRate, track.BitsPerSample));
                if (!loaded)
                {
                    SyncUiWithActualAudioStateAfterFailedLoad();
                }
                return;
            }

            await Task.Run(() => _audioEngine.TogglePlayPause());
        }
        catch (Exception ex)
        {
            ShowNotification(LocalizationService.Instance.Format("StrMsg_ControlFailed", ex.Message));
        }
    }

    [RelayCommand]
    private void NextTrack()
    {
        TrackItem? next = _playlistService.GetNextTrack(PlaybackMode, IsShuffleEnabled, isAutoAdvance: false);
        if (next != null)
        {
            PlayTrack(next);
        }
    }

    [RelayCommand]
    private void PreviousTrack()
    {
        TrackItem? prev = _playlistService.GetPreviousTrack(IsShuffleEnabled);
        if (prev != null)
        {
            PlayTrack(prev);
        }
    }

    [RelayCommand]
    private void CyclePlaybackMode()
    {
        PlaybackMode = PlaybackMode switch
        {
            PlaybackMode.ListLoop => PlaybackMode.SingleLoop,
            PlaybackMode.SingleLoop => PlaybackMode.Sequential,
            PlaybackMode.Sequential => PlaybackMode.Shuffle,
            _ => PlaybackMode.ListLoop
        };
        OnPropertyChanged(nameof(LoopModeTooltip));
        OnPropertyChanged(nameof(IsShuffleEnabled));
        PersistStateRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void TogglePanel()
    {
        TogglePanelRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenOnboardingGuide()
    {
        OpenOnboardingGuideRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenMusicLibrary()
    {
        IsLibraryViewOpen = true;
    }

    [RelayCommand]
    private void MinimizeWindow()
    {
        MinimizeWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleMaximizeWindow()
    {
        ToggleMaximizeRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void LoadLrcFile()
    {
        string? lrcPath = _fileDialogService.PickLrcFile();
        if (!string.IsNullOrWhiteSpace(lrcPath))
        {
            LoadLrcFromFile(lrcPath);
        }
    }

    [RelayCommand]
    private void ToggleVolumePopup()
    {
        IsVolumePopupOpen = !IsVolumePopupOpen;
    }

    [RelayCommand]
    private void ToggleMute()
    {
        if (IsMuted)
        {
            IsMuted = false;
            Volume = _preMuteVolume > 0.01 ? _preMuteVolume : 0.6;
        }
        else
        {
            _preMuteVolume = Volume;
            IsMuted = true;
            Volume = 0;
        }
    }

    [RelayCommand]
    public void ToggleTopmost()
    {
        IsTopmost = !IsTopmost;
        _trayIconService.UpdateTopmostState(IsTopmost);
    }

    [RelayCommand]
    public void OpenFiles()
    {
        string[]? files = _fileDialogService.PickAudioFiles();
        if (files != null && files.Length > 0)
        {
            ImportAndPlayPaths(files, autoPlay: true);
        }
    }

    [RelayCommand]
    public void OpenFolder()
    {
        string? folder = _fileDialogService.PickFolder();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ImportAndPlayPaths([folder], autoPlay: true);
        }
    }

    [RelayCommand]
    private async Task JumpToLyricAsync(LyricLine? line)
    {
        if (line == null || CurrentTrack == null)
            return;

        await SeekToPositionAsync(line.Time, startPlaybackIfUnloaded: true);
    }

    [RelayCommand]
    private void MinimizeToTray()
    {
        MinimizeToTrayRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ExitApplication()
    {
        ExitApplicationRequested?.Invoke(this, EventArgs.Empty);
    }

    public void OnTrackRemoved(TrackItem removed)
    {
        InvalidateNextTrackPreparation();
        if (ReferenceEquals(CurrentTrack, removed))
        {
            Volatile.Write(ref _latestCommittedArrivalOrder, Interlocked.Increment(ref _playArrivalOrder));
            CancelAndDisposeTrackSwitchCts();
            _ = _audioEngine.StopAndUnloadAsync();
            CurrentTrack = null;
            CurrentCover = null;
            PositionSeconds = 0;
            DurationSeconds = 1;
            PositionTime = TimeSpan.Zero;
            DurationTime = TimeSpan.Zero;
            RefreshEmptyLyrics();
        }
    }

    public void OnPlaylistCleared()
    {
        Volatile.Write(ref _latestCommittedArrivalOrder, Interlocked.Increment(ref _playArrivalOrder));
        CancelAndDisposeTrackSwitchCts();
        InvalidateNextTrackPreparation();
        _ = _audioEngine.StopAndUnloadAsync();
        CurrentTrack = null;
        CurrentCover = null;
        PositionSeconds = 0;
        DurationSeconds = 1;
        PositionTime = TimeSpan.Zero;
        DurationTime = TimeSpan.Zero;
        RefreshEmptyLyrics();
    }

    partial void OnVolumeChanged(double value)
    {
        if (!double.IsFinite(value))
        {
            Volume = 0.8;
            return;
        }

        double clamped = Math.Clamp(value, 0.0, 1.0);
        if (Math.Abs(clamped - value) > 0.0001)
        {
            Volume = clamped;
            return;
        }

        _audioEngine.Volume = clamped;
        if (clamped > 0.005 && IsMuted)
        {
            IsMuted = false;
        }
    }

    partial void OnPlaybackModeChanged(PlaybackMode value)
    {
        OnPropertyChanged(nameof(LoopModeTooltip));
        _playlistService.InvalidatePeekedNextTrack(notify: false);
        InvalidateNextTrackPreparation();
        MaybeScheduleNextTrackPreparation();
    }

    private async Task PrepareTrackPresentationAsync(
        TrackItem track,
        CancellationToken cancellationToken,
        bool resetPosition = true)
    {
        CurrentTrack = track;
        DurationTime = track.Duration;
        DurationSeconds = Math.Max(1.0, track.Duration.TotalSeconds);
        if (resetPosition)
        {
            SetDisplayedPosition(TimeSpan.Zero, 0, updateTime: true, updateSlider: true);
        }

        // Reset stale lyrics from any previous track before background metadata/LRC loading runs.
        _lyrics = Array.Empty<LyricLine>();
        TimedLyrics = _lyrics;
        _activeLyricIndex = -1;
        ActiveTimedLyricIndex = -1;
        _lyricsInitializedForTrack = false;
        HasTimedLyrics = false;
        UpdateLyricsForPosition(TimeSpan.Zero, forceNotify: false);

        (ImageSource? cover, IReadOnlyList<LyricLine> lyrics) =
            await LoadTrackPresentationAssetsAsync(track, cancellationToken);

        if (cancellationToken.IsCancellationRequested || !ReferenceEquals(CurrentTrack, track))
            return;

        ApplyLoadedPresentationAssets(track, cover, lyrics);
    }

    private Task<(ImageSource? Cover, IReadOnlyList<LyricLine> Lyrics)> LoadTrackPresentationAssetsAsync(
        TrackItem track,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ImageSource? loadedCover = _metadataService.ReadAlbumCover(track.FilePath);
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<LyricLine> loadedLyrics = _lrcParserService.LoadLyricsForTrack(
                track.FilePath,
                track.Title,
                track.Artist,
                track.Duration);
            return (loadedCover, loadedLyrics);
        }, cancellationToken);
    }

    private void ApplyLoadedPresentationAssets(
        TrackItem track,
        ImageSource? cover,
        IReadOnlyList<LyricLine> lyrics)
    {
        CurrentCover = cover;
        _lyrics = lyrics;
        TimedLyrics = _lyrics;
        _activeLyricIndex = -1;
        ActiveTimedLyricIndex = -1;
        _lyricsInitializedForTrack = false;
        HasTimedLyrics = _lyrics.Count > 0;
        TimeSpan syncPos = _audioEngine.IsLoaded && !_isScrubbing ? _audioEngine.CurrentTime : TimeSpan.Zero;
        UpdateLyricsForPosition(syncPos, forceNotify: true);

        _trayIconService.UpdateTooltip($"Watchi M - {track.DisplayTitle}");
    }

    private void OnProgressTick(object? sender, EventArgs e)
    {
        bool isUiIdle = ShaderAccelerationService.Instance.IsUiIdle;
        long now = Stopwatch.GetTimestamp();
        if (!isUiIdle && _lastProgressTickStamp > 0)
        {
            double elapsedMs = (now - _lastProgressTickStamp) * 1000.0 / Stopwatch.Frequency;
            double lagMs = elapsedMs - _progressTimer.Interval.TotalMilliseconds;
            if (lagMs > 0)
            {
                ShaderAccelerationService.Instance.ReportUiDispatchLag(lagMs);
            }
        }
        _lastProgressTickStamp = isUiIdle ? 0 : now;

        int desiredMs = isUiIdle ? 900 : ShaderAccelerationService.Instance.ProgressTimerIntervalMs;
        if ((int)_progressTimer.Interval.TotalMilliseconds != desiredMs)
        {
            _progressTimer.Interval = TimeSpan.FromMilliseconds(desiredMs);
        }

        if (!_audioEngine.IsLoaded || _activeTrackSwitchCount > 0)
            return;

        if (!_audioEngine.IsPlaying || _isScrubbing || _pendingSeekOps > 0)
            return;

        if (!isUiIdle)
        {
            ApplyPositionAndLyricsFromEngine(forceNotifyLyrics: false);
        }
        MaybeScheduleNextTrackPreparation();
    }

    private const double GaplessPrepareLeadSeconds = 6.0;

    private void OnPlaylistNextTrackInvalidated(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    InvalidateNextTrackPreparation();
                    MaybeScheduleNextTrackPreparation();
                }
            });
            return;
        }

        InvalidateNextTrackPreparation();
        MaybeScheduleNextTrackPreparation();
    }

    public void NotifyCrossfadeSettingChanged()
    {
        if (!_disposed)
        {
            MaybeScheduleNextTrackPreparation();
        }
    }

    private void MaybeScheduleNextTrackPreparation()
    {
        if (_disposed || !_audioEngine.IsLoaded || !_audioEngine.IsPlaying || _isScrubbing || _pendingSeekOps > 0)
            return;

        TrackItem? active = CurrentTrack;
        if (active == null || _prepareAttemptedForCurrentTrack || _preparedNextToken != 0)
            return;

        TimeSpan total = _audioEngine.TotalTime;
        if (total <= TimeSpan.Zero)
            return;

        double prepareLeadSeconds = Math.Max(GaplessPrepareLeadSeconds, _audioEngine.CrossfadeSeconds + 4.0);
        double remainingSec = (total - _audioEngine.CurrentTime).TotalSeconds;
        if (remainingSec > prepareLeadSeconds)
            return;

        _prepareAttemptedForCurrentTrack = true;
        TrackItem? next = _playlistService.PeekNextTrack(PlaybackMode, IsShuffleEnabled, isAutoAdvance: true);
        if (next == null)
            return;

        long token = Interlocked.Increment(ref _nextPrepareTokenSeed);
        _preparedNextTrack = next;
        _preparedNextToken = token;
        CancellationToken ct = ReplacePrepareNextCts();
        _ = PrepareNextTrackSafeAsync(next, token, ct);
    }

    private async Task PrepareNextTrackSafeAsync(TrackItem next, long token, CancellationToken ct)
    {
        try
        {
            bool exists = await Task.Run(() => File.Exists(next.FilePath), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed || !exists)
            {
                if (!exists)
                {
                    ClearPreparedTrackOnUiIfTokenMatches(token);
                }
                return;
            }

            bool prepared = await _audioEngine.PrepareNextTrackAsync(
                next.FilePath,
                token,
                next.SampleRate,
                next.BitsPerSample,
                ct).ConfigureAwait(false);

            if (!prepared && !ct.IsCancellationRequested && !_disposed)
            {
                ClearPreparedTrackOnUiIfTokenMatches(token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MainViewModel] PrepareNextTrackSafeAsync failed: {ex.Message}");
            ClearPreparedTrackOnUiIfTokenMatches(token);
        }
    }

    private void ClearPreparedTrackOnUiIfTokenMatches(long token)
    {
        void ClearAction()
        {
            if (!_disposed && _preparedNextToken == token)
            {
                _preparedNextTrack = null;
                _preparedNextToken = 0;
            }
        }

        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke((Action)ClearAction);
        }
        else
        {
            ClearAction();
        }
    }

    private void ApplyPositionAndLyricsFromEngine(bool forceNotifyLyrics = false)
    {
        if (!_audioEngine.IsLoaded || CurrentTrack == null)
            return;

        TimeSpan total = _audioEngine.TotalTime;
        if (total > TimeSpan.Zero && Math.Abs(total.TotalSeconds - DurationSeconds) > 0.25)
        {
            DurationTime = total;
            DurationSeconds = Math.Max(1.0, total.TotalSeconds);
        }

        TimeSpan pos = _audioEngine.CurrentTime;
        double posSec = Math.Clamp(pos.TotalSeconds, 0, Math.Max(1.0, DurationSeconds));
        bool secondChanged = (long)pos.TotalSeconds != (long)PositionTime.TotalSeconds;
        bool sliderMoved = Math.Abs(posSec - PositionSeconds) >= 0.04;

        if (forceNotifyLyrics || secondChanged || sliderMoved)
        {
            SetDisplayedPosition(
                pos,
                posSec,
                updateTime: forceNotifyLyrics || secondChanged,
                updateSlider: forceNotifyLyrics || sliderMoved);
        }
        UpdateLyricsForPosition(pos, forceNotify: forceNotifyLyrics);
    }

    private void SetDisplayedPosition(TimeSpan pos, double posSec, bool updateTime, bool updateSlider)
    {
        _isUpdatingPositionFromEngine = true;
        try
        {
            if (updateTime)
            {
                PositionTime = pos;
            }
            if (updateSlider)
            {
                PositionSeconds = posSec;
            }
        }
        finally
        {
            _isUpdatingPositionFromEngine = false;
        }
    }

    private void UpdateLyricsForPosition(TimeSpan position, bool forceNotify = false)
    {
        if (_lyrics.Count == 0)
        {
            if (_lyricsInitializedForTrack && !forceNotify)
                return;

            _lyricsInitializedForTrack = true;
            if (CurrentTrack != null)
            {
                Prev2Lyric = null;
                PreviousLyric = null;
                CurrentLyric = null;
                NextLyric = null;
                Next2Lyric = null;
                Prev2LyricText = string.Empty;
                PreviousLyricText = CurrentTrack.DisplayArtist;
                CurrentLyricText = CurrentTrack.DisplayTitle;
                NextLyricText = LocalizationService.Instance.GetString("StrPlayer_NoLyric");
                Next2LyricText = string.Empty;
            }
            else
            {
                RefreshEmptyLyrics();
            }
            return;
        }

        int idx = LrcParserService.FindActiveLineIndex(_lyrics, position);
        if (_lyricsInitializedForTrack && idx == _activeLyricIndex && !forceNotify)
            return;

        bool lineChanged = _lyricsInitializedForTrack && idx != _activeLyricIndex;
        _activeLyricIndex = idx;
        ActiveTimedLyricIndex = idx;
        _lyricsInitializedForTrack = true;

        if (idx < 0)
        {
            Prev2Lyric = null;
            PreviousLyric = null;
            CurrentLyric = null;
            NextLyric = _lyrics[0];
            Next2Lyric = _lyrics.Count > 1 ? _lyrics[1] : null;
            Prev2LyricText = string.Empty;
            PreviousLyricText = CurrentTrack?.DisplayArtist ?? string.Empty;
            CurrentLyricText = CurrentTrack?.DisplayTitle ?? string.Empty;
            NextLyricText = _lyrics[0].Text;
            Next2LyricText = Next2Lyric?.Text ?? string.Empty;
        }
        else
        {
            Prev2Lyric = idx > 1 ? _lyrics[idx - 2] : null;
            PreviousLyric = idx > 0 ? _lyrics[idx - 1] : null;
            CurrentLyric = _lyrics[idx];
            NextLyric = idx + 1 < _lyrics.Count ? _lyrics[idx + 1] : null;
            Next2Lyric = idx + 2 < _lyrics.Count ? _lyrics[idx + 2] : null;

            Prev2LyricText = Prev2Lyric?.Text ?? string.Empty;
            PreviousLyricText = PreviousLyric?.Text ?? string.Empty;
            CurrentLyricText = CurrentLyric.Text;
            NextLyricText = NextLyric?.Text ?? string.Empty;
            Next2LyricText = Next2Lyric?.Text ?? string.Empty;
        }

        if (lineChanged || forceNotify)
        {
            LyricChangeToken++;
        }
    }

    private void RefreshEmptyLyrics()
    {
        _lyrics = Array.Empty<LyricLine>();
        TimedLyrics = _lyrics;
        _activeLyricIndex = -1;
        ActiveTimedLyricIndex = -1;
        HasTimedLyrics = false;
        Prev2Lyric = null;
        PreviousLyric = null;
        CurrentLyric = null;
        NextLyric = null;
        Next2Lyric = null;
        Prev2LyricText = string.Empty;
        PreviousLyricText = "Watchi M";
        CurrentLyricText = LocalizationService.Instance.GetString("StrPlayer_DefaultLyric");
        NextLyricText = string.Empty;
        Next2LyricText = string.Empty;
        _trayIconService.UpdateTooltip(LocalizationService.Instance.GetString("StrApp_Tooltip"));
    }

    private void OnAudioPlaybackStateChanged(object? sender, bool playing)
    {
        if (_disposed)
            return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
            {
                IsPlaying = playing;
            }
        });
    }

    private void OnAudioPreparedTrackActivated(object? sender, TrackTransitionEventArgs e)
    {
        if (_disposed)
            return;

        void HandleTransition()
        {
            _ = HandlePreparedTrackActivatedAsync(e);
        }

        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke((Action)HandleTransition);
        }
        else
        {
            HandleTransition();
        }
    }

    private async Task HandlePreparedTrackActivatedAsync(TrackTransitionEventArgs e)
    {
        if (_disposed || e.PrepareToken != _preparedNextToken || _preparedNextTrack == null)
            return;

        TrackItem next = _preparedNextTrack;
        bool isSameTrackLoop = ReferenceEquals(CurrentTrack, next);
        _preparedNextTrack = null;
        _preparedNextToken = 0;
        _prepareAttemptedForCurrentTrack = false;

        if (!_playlistService.Tracks.Contains(next))
            return;

        _playlistService.SetCurrentTrack(next);
        CurrentTrack = next;

        TimeSpan effectiveTotal = e.TotalTime > TimeSpan.Zero ? e.TotalTime : next.Duration;
        DurationTime = effectiveTotal;
        DurationSeconds = Math.Max(1.0, effectiveTotal.TotalSeconds);

        TimeSpan actualPos = _audioEngine.IsLoaded ? _audioEngine.CurrentTime : TimeSpan.Zero;
        double posSec = Math.Clamp(actualPos.TotalSeconds, 0, Math.Max(1.0, DurationSeconds));
        SetDisplayedPosition(actualPos, posSec, updateTime: true, updateSlider: true);

        if (isSameTrackLoop)
        {
            _activeLyricIndex = -1;
            ActiveTimedLyricIndex = -1;
            _lyricsInitializedForTrack = false;
            UpdateLyricsForPosition(actualPos, forceNotify: true);
            PersistStateRequested?.Invoke(this, EventArgs.Empty);
            MaybeScheduleNextTrackPreparation();
            return;
        }

        CancellationToken ct = ReplaceTrackSwitchCts();
        try
        {
            await PrepareTrackPresentationAsync(next, ct, resetPosition: false);
            if (!ct.IsCancellationRequested && !_disposed)
            {
                ApplyPositionAndLyricsFromEngine(forceNotifyLyrics: false);
                PersistStateRequested?.Invoke(this, EventArgs.Empty);
                MaybeScheduleNextTrackPreparation();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ShowNotification(LocalizationService.Instance.Format("StrMsg_TrackStateFailed", ex.Message));
            }
        }
    }

    private void OnAudioTrackEnded(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;

            InvalidateNextTrackPreparation();
            TrackItem? next = _playlistService.GetNextTrack(PlaybackMode, IsShuffleEnabled, isAutoAdvance: true);
            if (next != null)
            {
                PlayTrack(next);
            }
            else
            {
                IsPlaying = false;
                PositionTime = TimeSpan.Zero;
                PositionSeconds = 0;
            }
        });
    }

    private void OnAudioStatusMessageRaised(object? sender, string message)
    {
        if (_disposed)
            return;

        Application.Current?.Dispatcher.BeginInvoke(() => ShowNotification(message));
    }

    private void ShowNotification(string message)
    {
        if (_disposed)
            return;

        StatusNotification = message;
        _trayIconService.ShowBalloon(LocalizationService.Instance.GetString("StrApp_AudioAlertTitle"), message);
    }

    public void ShowTransientNotification(string message) => ShowNotification(message);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelAndDisposeTrackSwitchCts();
        CancelAndDisposePrepareNextCts();
        _progressTimer.Stop();
        _progressTimer.Tick -= OnProgressTick;
        _audioEngine.PlaybackStateChanged -= OnAudioPlaybackStateChanged;
        _audioEngine.TrackEnded -= OnAudioTrackEnded;
        _audioEngine.PreparedTrackActivated -= OnAudioPreparedTrackActivated;
        _audioEngine.StatusMessageRaised -= OnAudioStatusMessageRaised;
        _playlistService.NextTrackInvalidated -= OnPlaylistNextTrackInvalidated;
        ShaderAccelerationService.Instance.TelemetryUpdated -= OnShaderTelemetryUpdated;
        ShaderAccelerationService.Instance.SchedulingChanged -= OnShaderSchedulingChanged;
    }
}
