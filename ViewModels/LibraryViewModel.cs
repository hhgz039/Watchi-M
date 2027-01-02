using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WatchiM.Models;
using WatchiM.Services;

namespace WatchiM.ViewModels;

/// <summary>
/// ViewModel for the iOS Liquid Glass Music Library & Settings workspace.
/// </summary>
public partial class LibraryViewModel : ObservableObject, IDisposable
{
    private readonly MusicLibraryService _libraryService;
    private readonly FileDialogService _fileDialogService;
    private readonly PlaylistService _playlistService;
    private readonly MainViewModel _mainViewModel;
    private readonly DispatcherTimer _searchDebounceTimer;
    private int _lastAlbumColumns = 4;
    private bool _disposed;

    public PanelViewModel SettingsPanel { get; }
    public MainViewModel Player => _mainViewModel;

    public event EventHandler<LibrarySong>? ScrollToSongRequested;
    public event EventHandler? PlaylistSongsAddedRequested;
    public bool HasCurrentPlayingSong => ResolveCurrentPlayingSong() != null;

    public BatchObservableCollection<LibrarySong> DisplayedSongs { get; } = [];
    public BatchObservableCollection<SongRowPair> DisplayedSongRows { get; } = [];
    public ObservableCollection<CustomPlaylist> Playlists { get; } = [];
    public BatchObservableCollection<ArtistGroup> ArtistGroups { get; } = [];
    public BatchObservableCollection<AlbumGroup> AlbumGroups { get; } = [];
    public BatchObservableCollection<AlbumRowGroup> AlbumRows { get; } = [];
    public BatchObservableCollection<PlaylistPickerItem> PickerSongs { get; } = [];

    private List<PlaylistPickerItem> _allPickerItems = [];

    public IReadOnlyList<LibrarySortOption> SortOptions { get; private set; } = BuildSortOptions();

    private static IReadOnlyList<LibrarySortOption> BuildSortOptions() =>
    [
        new(LibrarySortMode.AddedDate, LocalizationService.Instance.GetString("StrSort_AddedDate")),
        new(LibrarySortMode.Duration, LocalizationService.Instance.GetString("StrSort_Duration")),
        new(LibrarySortMode.FileSize, LocalizationService.Instance.GetString("StrSort_FileSize"))
    ];

    [ObservableProperty]
    private LibrarySortOption _selectedSortOption = null!;

    [ObservableProperty]
    private bool _isSortDescending = true;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    [NotifyPropertyChangedFor(nameof(SongCountText))]
    [NotifyPropertyChangedFor(nameof(IsSongListVisible))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistsSubBarVisible))]
    [NotifyPropertyChangedFor(nameof(IsArtistsViewVisible))]
    [NotifyPropertyChangedFor(nameof(IsAlbumsGridVisible))]
    [NotifyPropertyChangedFor(nameof(IsAlbumDetailVisible))]
    [NotifyPropertyChangedFor(nameof(ShowSearchAndSort))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistEmpty))]
    [NotifyPropertyChangedFor(nameof(IsLibraryEmpty))]
    [NotifyPropertyChangedFor(nameof(CanEnterMultiSelect))]
    [NotifyPropertyChangedFor(nameof(ShowMultiSelectBar))]
    [NotifyPropertyChangedFor(nameof(IsInPlaylistView))]
    [NotifyPropertyChangedFor(nameof(MultiSelectDeleteButtonText))]
    [NotifyPropertyChangedFor(nameof(MultiSelectDeleteTooltip))]
    private LibrarySegment _activeSegment = LibrarySegment.All;

    [ObservableProperty]
    private bool _isSettingsSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibrarySettingsTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsPlayerSettingsTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsSoftwareSettingsTabSelected))]
    private int _activeSettingsTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSingleColumnLayout))]
    [NotifyPropertyChangedFor(nameof(IsTwoColumnLayout))]
    private LibraryLayoutMode _layoutMode = LibraryLayoutMode.TwoColumn;

    public bool IsSingleColumnLayout => LayoutMode == LibraryLayoutMode.SingleColumn;
    public bool IsTwoColumnLayout => LayoutMode == LibraryLayoutMode.TwoColumn;

    public IReadOnlyList<LocalizedChoice<LibraryLayoutMode>> LayoutModeOptions { get; } =
    [
        new(LibraryLayoutMode.SingleColumn, "StrSet_LayoutSingle"),
        new(LibraryLayoutMode.TwoColumn, "StrSet_LayoutTwo")
    ];

    public bool IsLibrarySettingsTabSelected => ActiveSettingsTab == 0;
    public bool IsPlayerSettingsTabSelected => ActiveSettingsTab == 1;
    public bool IsSoftwareSettingsTabSelected => ActiveSettingsTab == 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    [NotifyPropertyChangedFor(nameof(HasSelectedPlaylist))]
    [NotifyPropertyChangedFor(nameof(PlaylistEmptyTitle))]
    [NotifyPropertyChangedFor(nameof(PlaylistEmptySubtitle))]
    [NotifyPropertyChangedFor(nameof(PlaylistEmptyActionText))]
    [NotifyPropertyChangedFor(nameof(PickerTitle))]
    [NotifyPropertyChangedFor(nameof(IsInPlaylistView))]
    [NotifyPropertyChangedFor(nameof(MultiSelectDeleteButtonText))]
    [NotifyPropertyChangedFor(nameof(MultiSelectDeleteTooltip))]
    private CustomPlaylist? _selectedPlaylist;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    private ArtistGroup? _selectedArtist;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    [NotifyPropertyChangedFor(nameof(IsAlbumsGridVisible))]
    [NotifyPropertyChangedFor(nameof(IsAlbumDetailVisible))]
    [NotifyPropertyChangedFor(nameof(IsSongListVisible))]
    [NotifyPropertyChangedFor(nameof(CanEnterMultiSelect))]
    [NotifyPropertyChangedFor(nameof(ShowMultiSelectBar))]
    private AlbumGroup? _selectedAlbum;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistEmpty))]
    [NotifyPropertyChangedFor(nameof(IsLibraryEmpty))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMultiSelectBar))]
    private bool _isMultiSelectMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MultiSelectCountText))]
    [NotifyPropertyChangedFor(nameof(HasSelectedSongs))]
    private int _selectedSongCount;

    [ObservableProperty]
    private bool _isPlaylistPickerOpen;

    [ObservableProperty]
    private string _playlistPickerSearchQuery = string.Empty;

    [ObservableProperty]
    private bool _hideAlreadyInPlaylist;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PickerConfirmButtonText))]
    [NotifyPropertyChangedFor(nameof(CanConfirmPicker))]
    [NotifyPropertyChangedFor(nameof(PickerSelectedSummaryText))]
    private int _pickerSelectedCount;

    [ObservableProperty]
    private string _scanStatusText = string.Empty;

    [ObservableProperty]
    private bool _isCreatingPlaylist;

    [ObservableProperty]
    private string _newPlaylistName = string.Empty;

    [ObservableProperty]
    private bool _hasFolders;

    public bool ShowSearchAndSort => true;
    public bool IsPlaylistsSubBarVisible => ActiveSegment == LibrarySegment.Playlists;
    public bool IsArtistsViewVisible => ActiveSegment == LibrarySegment.Artists;
    public bool IsAlbumsGridVisible => ActiveSegment == LibrarySegment.Albums && SelectedAlbum == null;
    public bool IsAlbumDetailVisible => ActiveSegment == LibrarySegment.Albums && SelectedAlbum != null;
    public bool IsSongListVisible =>
        ActiveSegment == LibrarySegment.All ||
        ActiveSegment == LibrarySegment.Playlists ||
        IsAlbumDetailVisible;

    public string HeaderTitle
    {
        get
        {
            return ActiveSegment switch
            {
                LibrarySegment.Playlists => SelectedPlaylist?.Name ?? LocalizationService.Instance.GetString("StrLib_MyPlaylists"),
                LibrarySegment.Artists => SelectedArtist?.Name ?? LocalizationService.Instance.GetString("StrLib_TabArtists"),
                LibrarySegment.Albums => SelectedAlbum?.AlbumName ?? LocalizationService.Instance.GetString("StrLib_TabAlbums"),
                _ => LocalizationService.Instance.GetString("StrLib_Title")
            };
        }
    }

    public string SongCountText
    {
        get
        {
            if (IsAlbumsGridVisible) return LocalizationService.Instance.Format("StrCommon_TotalAlbums", AlbumGroups.Count);
            return LocalizationService.Instance.Format("StrCommon_TotalSongs", DisplayedSongs.Count);
        }
    }

    public bool HasSelectedPlaylist => SelectedPlaylist != null;
    public bool IsInPlaylistView => ActiveSegment == LibrarySegment.Playlists && SelectedPlaylist != null;
    public string MultiSelectDeleteButtonText => LocalizationService.Instance.GetString(IsInPlaylistView ? "StrMenu_RemoveFromPlaylist" : "StrMenu_DeleteSong");
    public string MultiSelectDeleteTooltip => LocalizationService.Instance.GetString(IsInPlaylistView
        ? "StrLib_RemoveFromPlaylistTip"
        : "StrLib_DeleteFromLibTip");
    public bool CanEnterMultiSelect => IsSongListVisible && DisplayedSongs.Count > 0;
    public bool ShowMultiSelectBar => IsMultiSelectMode && IsSongListVisible;
    public bool HasSelectedSongs => SelectedSongCount > 0;
    public string MultiSelectCountText => LocalizationService.Instance.Format("StrCommon_SelectedCount", SelectedSongCount);
    public string PickerTitle => SelectedPlaylist != null
        ? LocalizationService.Instance.Format("StrPl_PickerTitleFmt", SelectedPlaylist.Name)
        : LocalizationService.Instance.GetString("StrPl_PickerTitleDefault");
    public string PickerConfirmButtonText => PickerSelectedCount > 0
        ? LocalizationService.Instance.Format("StrPl_PickerConfirmFmt", PickerSelectedCount)
        : LocalizationService.Instance.GetString("StrPl_PickerConfirm");
    public string PickerSelectedSummaryText => LocalizationService.Instance.Format("StrCommon_SelectedCount", PickerSelectedCount);
    public bool CanConfirmPicker => PickerSelectedCount > 0 && SelectedPlaylist != null;
    public bool IsPickerEmpty => IsPlaylistPickerOpen && PickerSongs.Count == 0;
    public string PlaylistEmptyTitle => LocalizationService.Instance.GetString(SelectedPlaylist != null ? "StrPl_EmptySongsTitle" : "StrPl_EmptyListTitle");
    public string PlaylistEmptySubtitle => LocalizationService.Instance.GetString(SelectedPlaylist != null
        ? "StrPl_EmptySongsDesc"
        : "StrPl_EmptyListDesc");
    public string PlaylistEmptyActionText => LocalizationService.Instance.GetString(SelectedPlaylist != null ? "StrPl_EmptySongsAction" : "StrPl_NewPlaylist");

    public bool IsEmpty => !IsScanning &&
                           ((IsArtistsViewVisible && ArtistGroups.Count == 0) ||
                            (IsAlbumsGridVisible && AlbumGroups.Count == 0) ||
                            (IsSongListVisible && DisplayedSongs.Count == 0));

    public bool IsPlaylistEmpty => IsEmpty && ActiveSegment == LibrarySegment.Playlists;
    public bool IsLibraryEmpty => IsEmpty && ActiveSegment != LibrarySegment.Playlists;

    public LibraryViewModel(
        MusicLibraryService libraryService,
        FileDialogService fileDialogService,
        PlaylistService playlistService,
        MainViewModel mainViewModel,
        PanelViewModel settingsPanel)
    {
        _libraryService = libraryService;
        _fileDialogService = fileDialogService;
        _playlistService = playlistService;
        _mainViewModel = mainViewModel;
        SettingsPanel = settingsPanel;
        _selectedSortOption = SortOptions[0];
        _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _searchDebounceTimer.Tick += OnSearchDebounceTick;

        _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var opt in LayoutModeOptions) opt.RefreshLabel();
        LibrarySortMode currentMode = SelectedSortOption?.Mode ?? LibrarySortMode.AddedDate;
        SortOptions = BuildSortOptions();
        OnPropertyChanged(nameof(SortOptions));
        SelectedSortOption = SortOptions.FirstOrDefault(o => o.Mode == currentMode) ?? SortOptions[0];
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(SongCountText));
        OnPropertyChanged(nameof(MultiSelectDeleteButtonText));
        OnPropertyChanged(nameof(MultiSelectDeleteTooltip));
        OnPropertyChanged(nameof(MultiSelectCountText));
        OnPropertyChanged(nameof(PickerTitle));
        OnPropertyChanged(nameof(PickerConfirmButtonText));
        OnPropertyChanged(nameof(PickerSelectedSummaryText));
        OnPropertyChanged(nameof(PlaylistEmptyTitle));
        OnPropertyChanged(nameof(PlaylistEmptySubtitle));
        OnPropertyChanged(nameof(PlaylistEmptyActionText));
        RefreshAllViews();
    }

    private void OnSearchDebounceTick(object? sender, EventArgs e)
    {
        _searchDebounceTimer.Stop();
        RefreshAllViews();
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
            return;

        if (e.PropertyName == nameof(MainViewModel.CurrentTrack))
        {
            SyncPlayingHighlight();
        }
        else if (e.PropertyName is nameof(MainViewModel.LibraryWidth)
                 or nameof(MainViewModel.IsLibraryMaximized)
                 or nameof(MainViewModel.MaximizedLibraryWidth))
        {
            int cols = GetAlbumColumns();
            if (cols != _lastAlbumColumns && AlbumGroups.Count > 0)
            {
                RebuildAlbumRows();
            }
        }
    }

    public void Initialize()
    {
        IsSortDescending = _mainViewModel.LibrarySortDescending;
        SelectedSortOption = SortOptions.FirstOrDefault(o => o.Mode == _mainViewModel.LibrarySortMode) ?? SortOptions[0];
        LayoutMode = _mainViewModel.LibraryLayoutMode;
        _ = InitializeSafeAsync();
    }

    private async Task InitializeSafeAsync()
    {
        try
        {
            await InitializeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                _mainViewModel.ShowTransientNotification(LocalizationService.Instance.Format("StrLib_InitFailed", ex.Message)));
        }
    }

    public async Task InitializeAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var displayedSet = new HashSet<LibrarySong>();

        await _libraryService.LoadAndHydrateAsync(
            onBatchReady: batch =>
            {
                if (_disposed)
                    return;

                if (IsSongListVisible && ActiveSegment == LibrarySegment.All && string.IsNullOrWhiteSpace(SearchQuery))
                {
                    _ = dispatcher.InvokeAsync(() =>
                    {
                        if (_disposed)
                            return;

                        var added = new List<LibrarySong>(batch.Count);
                        foreach (LibrarySong s in batch)
                        {
                            if (displayedSet.Add(s))
                            {
                                added.Add(s);
                            }
                        }
                        if (added.Count > 0)
                        {
                            DisplayedSongs.AddRange(added);
                            AppendSongsToDisplayedRows(added);
                        }
                        OnPropertyChanged(nameof(SongCountText));
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
            },
            onIndexLoaded: data =>
            {
                if (_disposed)
                    return;

                _ = dispatcher.InvokeAsync(() =>
                {
                    if (_disposed)
                        return;

                    Playlists.Clear();
                    foreach (CustomPlaylist p in data.Playlists)
                    {
                        Playlists.Add(p);
                    }
                    HasFolders = data.Folders.Count > 0;
                    if (!string.IsNullOrWhiteSpace(_libraryService.LastLoadWarning))
                    {
                        _mainViewModel.ShowTransientNotification(_libraryService.LastLoadWarning);
                    }
                }, System.Windows.Threading.DispatcherPriority.Background);
            }).ConfigureAwait(false);

        if (_disposed)
            return;

        await dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
                return;

            HasFolders = _libraryService.Data.Folders.Count > 0;
            RefreshAllViews();
        }, System.Windows.Threading.DispatcherPriority.Background);

        _ = UpgradeLegacyCoversInBackgroundAsync(dispatcher);
    }

    private async Task UpgradeLegacyCoversInBackgroundAsync(Dispatcher dispatcher)
    {
        try
        {
            bool upgraded = await _libraryService.UpgradeLegacyThumbnailsAsync().ConfigureAwait(false);
            if (upgraded && !_disposed)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed)
                    {
                        RefreshAllViews();
                    }
                }, DispatcherPriority.Background);
            }
        }
        catch
        {
            // Legacy thumbnail upgrade is best-effort.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Tick -= OnSearchDebounceTick;
        _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
    }

    public async Task OnFirstEntryIfNeededAsync()
    {
        if (_libraryService.Data.Folders.Count == 0 && !IsScanning)
        {
            await AddFolderAsync();
        }
    }

    [RelayCommand]
    private void BackToPlayer()
    {
        _mainViewModel.IsLibraryViewOpen = false;
    }

    [RelayCommand]
    private void SelectSegment(string indexStr)
    {
        if (!int.TryParse(indexStr, out int idx))
            return;

        IsSettingsSelected = false;
        SelectedAlbum = null;
        ActiveSegment = (LibrarySegment)Math.Clamp(idx, 0, 3);

        if (ActiveSegment == LibrarySegment.Playlists && SelectedPlaylist == null && Playlists.Count > 0)
        {
            SelectedPlaylist = Playlists[0];
        }
        if (ActiveSegment == LibrarySegment.Artists && SelectedArtist == null && ArtistGroups.Count > 0)
        {
            SelectedArtist = ArtistGroups[0];
        }

        if (IsMultiSelectMode)
        {
            ExitMultiSelectMode();
        }

        RefreshDisplayedSongs();
    }

    [RelayCommand]
    private void ToggleSettings()
    {
        IsSettingsSelected = !IsSettingsSelected;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        IsSettingsSelected = false;
    }

    [RelayCommand]
    private void SelectSettingsTab(string indexStr)
    {
        if (int.TryParse(indexStr, out int tab))
        {
            ActiveSettingsTab = Math.Clamp(tab, 0, 2);
        }
    }

    [RelayCommand]
    private void SelectLayoutMode(string? modeStr)
    {
        if (int.TryParse(modeStr, out int raw) && Enum.IsDefined(typeof(LibraryLayoutMode), raw))
        {
            LayoutMode = (LibraryLayoutMode)raw;
        }
    }

    partial void OnLayoutModeChanged(LibraryLayoutMode value)
    {
        _mainViewModel.LibraryLayoutMode = value;
        _mainViewModel.RequestPersistState();
    }

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        string? folder = _fileDialogService.PickFolder();
        if (string.IsNullOrWhiteSpace(folder))
            return;

        await ScanFoldersAsync([folder]);
    }

    [RelayCommand]
    private async Task RescanAllAsync()
    {
        if (_libraryService.Data.Folders.Count == 0)
        {
            await AddFolderAsync();
            return;
        }

        await ScanFoldersAsync(_libraryService.Data.Folders.ToList());
    }

    private async Task ScanFoldersAsync(IEnumerable<string> folders)
    {
        if (IsScanning)
            return;

        IsScanning = true;
        ScanStatusText = LocalizationService.Instance.GetString("StrLib_Scanning");
        var dispatcher = System.Windows.Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;

        try
        {
            await _libraryService.ScanFoldersAsync(
                folders,
                onBatchAdded: (batch, totalCount) =>
                {
                    _ = dispatcher.InvokeAsync(() =>
                    {
                        ScanStatusText = LocalizationService.Instance.Format("StrLib_ScanningCount", totalCount);
                        if (ActiveSegment == LibrarySegment.All && string.IsNullOrWhiteSpace(SearchQuery))
                        {
                            DisplayedSongs.AddRange(batch);
                            AppendSongsToDisplayedRows(batch);
                            OnPropertyChanged(nameof(SongCountText));
                        }
                    }, System.Windows.Threading.DispatcherPriority.Background);
                });

            HasFolders = _libraryService.Data.Folders.Count > 0;
            RefreshAllViews();
        }
        finally
        {
            IsScanning = false;
            ScanStatusText = string.Empty;
        }
    }

    [RelayCommand]
    private void ToggleSortDirection()
    {
        IsSortDescending = !IsSortDescending;
    }

    [RelayCommand]
    private void SelectPlaylist(CustomPlaylist? playlist)
    {
        if (playlist == null)
            return;

        IsSettingsSelected = false;
        ActiveSegment = LibrarySegment.Playlists;
        SelectedPlaylist = playlist;
        RefreshDisplayedSongs();
    }

    [RelayCommand]
    private void SelectArtist(ArtistGroup? artist)
    {
        if (artist == null)
            return;

        SelectedArtist = artist;
        RefreshDisplayedSongs();
    }

    [RelayCommand]
    private void OpenAlbum(AlbumGroup? album)
    {
        if (album == null)
            return;

        SelectedAlbum = album;
        RefreshDisplayedSongs();
    }

    [RelayCommand]
    private void CloseAlbumDetail()
    {
        SelectedAlbum = null;
        OnPropertyChanged(nameof(SongCountText));
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void PlayAlbum(AlbumGroup? album)
    {
        if (album == null || album.Songs.Count == 0)
            return;

        LibrarySong first = album.Songs[0];
        _playlistService.SyncFromLibrary(album.Songs, first.FilePath);
        TrackItem? target = _playlistService.SelectByPath(first.FilePath);
        if (target != null)
        {
            _mainViewModel.PlayTrack(target);
        }
        _mainViewModel.IsLibraryViewOpen = false;
    }

    [RelayCommand]
    private void BeginCreatePlaylist()
    {
        IsSettingsSelected = false;
        ActiveSegment = LibrarySegment.Playlists;
        NewPlaylistName = string.Empty;
        IsCreatingPlaylist = true;
    }

    [RelayCommand]
    private void ConfirmCreatePlaylist()
    {
        string trimmed = NewPlaylistName.Trim();
        IsCreatingPlaylist = false;
        if (string.IsNullOrEmpty(trimmed))
            return;

        string uniqueName = trimmed;
        int suffix = 2;
        while (Playlists.Any(p => string.Equals(p.Name, uniqueName, StringComparison.OrdinalIgnoreCase)))
        {
            uniqueName = $"{trimmed} ({suffix++})";
        }

        CustomPlaylist created = _libraryService.CreatePlaylist(uniqueName);
        Playlists.Add(created);
        SelectPlaylist(created);
    }

    [RelayCommand]
    private void CancelCreatePlaylist()
    {
        IsCreatingPlaylist = false;
        NewPlaylistName = string.Empty;
    }

    [RelayCommand]
    private void DeletePlaylist(CustomPlaylist? playlist)
    {
        if (playlist == null)
            return;

        bool wasSelected = ReferenceEquals(SelectedPlaylist, playlist);
        _libraryService.DeletePlaylist(playlist);
        Playlists.Remove(playlist);

        if (wasSelected)
        {
            SelectedPlaylist = Playlists.FirstOrDefault();
            RefreshDisplayedSongs();
        }
    }

    [RelayCommand]
    private async Task PlaySongAndReturnAsync(LibrarySong? song)
    {
        if (song == null)
            return;

        bool exists = await Task.Run(() => File.Exists(song.FilePath));
        if (!exists)
            return;

        _playlistService.SyncFromLibrary(DisplayedSongs, song.FilePath);
        TrackItem? target = _playlistService.SelectByPath(song.FilePath);
        if (target != null)
        {
            _mainViewModel.PlayTrack(target);
        }

        _mainViewModel.IsLibraryViewOpen = false;
    }

    [RelayCommand]
    private void PlayNext(LibrarySong? song)
    {
        if (song == null)
            return;

        _ = _mainViewModel.QueueTrackNextAsync(song.FilePath, song);
    }

    [RelayCommand]
    private void EnterMultiSelectWithSong(LibrarySong? song)
    {
        if (IsMultiSelectMode)
        {
            ExitMultiSelectMode();
            return;
        }

        if (!CanEnterMultiSelect)
            return;

        ClearSongSelection();
        IsMultiSelectMode = true;
        if (song != null)
        {
            song.IsMultiSelected = true;
            SelectedSongCount = DisplayedSongs.Count(s => s.IsMultiSelected);
        }
    }

    [RelayCommand]
    private void ContextDeleteSong(LibrarySong? song)
    {
        if (song == null)
            return;

        if (IsMultiSelectMode && song.IsMultiSelected && SelectedSongCount > 1)
        {
            DeleteSelectedSongs();
            return;
        }

        DeleteSong(song);
    }

    [RelayCommand]
    private void DeleteSelectedSongs()
    {
        List<LibrarySong> selected = GetSelectedSongs();
        if (selected.Count == 0)
            return;

        if (IsInPlaylistView && SelectedPlaylist != null)
        {
            CustomPlaylist target = SelectedPlaylist;
            int removed = _libraryService.RemoveSongsFromPlaylist(target, selected);
            ExitMultiSelectMode();
            RefreshPlaylistChipCounts();
            RefreshAllViews();
            if (removed > 0)
            {
                _mainViewModel.ShowTransientNotification(LocalizationService.Instance.Format("StrLib_RemovedFromPl", target.Name, removed));
            }
        }
        else
        {
            int removed = _libraryService.RemoveSongsFromLibrary(selected);
            ExitMultiSelectMode();
            RefreshPlaylistChipCounts();
            RefreshAllViews();
            if (removed > 0)
            {
                _mainViewModel.ShowTransientNotification(LocalizationService.Instance.Format("StrLib_RemovedFromLib", removed));
            }
        }
    }

    [RelayCommand]
    private void DeleteSong(LibrarySong? song)
    {
        if (song == null)
            return;

        if (ActiveSegment == LibrarySegment.Playlists && SelectedPlaylist != null)
        {
            _libraryService.RemoveSongFromPlaylist(SelectedPlaylist, song);
            RefreshPlaylistChipCounts();
        }
        else
        {
            _libraryService.RemoveSongFromLibrary(song);
            RefreshPlaylistChipCounts();
        }

        RefreshAllViews();
    }

    public void AddSongToPlaylist(CustomPlaylist playlist, LibrarySong song)
    {
        AddSongsToPlaylist(playlist, [song]);
    }

    public int AddSongsToPlaylist(CustomPlaylist playlist, IEnumerable<LibrarySong> songs)
    {
        int added = _libraryService.AddSongsToPlaylist(playlist, songs);
        RefreshPlaylistChipCounts();
        if (ActiveSegment == LibrarySegment.Playlists && ReferenceEquals(SelectedPlaylist, playlist))
        {
            RefreshDisplayedSongs();
            if (added > 0)
            {
                PlaylistSongsAddedRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        return added;
    }

    public void AddSelectedSongsToPlaylist(CustomPlaylist playlist)
    {
        List<LibrarySong> selected = GetSelectedSongs();
        if (selected.Count == 0)
            return;

        int added = AddSongsToPlaylist(playlist, selected);
        ExitMultiSelectMode();
        _mainViewModel.ShowTransientNotification(
            added > 0
                ? LocalizationService.Instance.Format("StrLib_AddedToPl", playlist.Name, added)
                : LocalizationService.Instance.Format("StrLib_AllAlreadyInPl", playlist.Name));
    }

    public List<LibrarySong> GetSelectedSongs()
    {
        var result = new List<LibrarySong>(Math.Max(0, SelectedSongCount));
        foreach (LibrarySong song in DisplayedSongs)
        {
            if (song.IsMultiSelected)
            {
                result.Add(song);
            }
        }
        return result;
    }

    [RelayCommand]
    private void ToggleMultiSelectMode()
    {
        if (IsMultiSelectMode)
        {
            ExitMultiSelectMode();
            return;
        }

        if (!CanEnterMultiSelect)
            return;

        ClearSongSelection();
        IsMultiSelectMode = true;
    }

    public void ExitMultiSelectMode()
    {
        ClearSongSelection();
        IsMultiSelectMode = false;
    }

    public void ToggleSongSelection(LibrarySong song)
    {
        song.IsMultiSelected = !song.IsMultiSelected;
        SelectedSongCount = DisplayedSongs.Count(s => s.IsMultiSelected);
    }

    [RelayCommand]
    private void SelectAllDisplayedSongs()
    {
        foreach (LibrarySong song in DisplayedSongs)
        {
            song.IsMultiSelected = true;
        }
        SelectedSongCount = DisplayedSongs.Count;
    }

    [RelayCommand]
    private void ClearSongSelection()
    {
        foreach (LibrarySong song in _libraryService.Data.Songs)
        {
            song.IsMultiSelected = false;
        }
        foreach (LibrarySong song in DisplayedSongs)
        {
            song.IsMultiSelected = false;
        }
        foreach (SongRowPair row in DisplayedSongRows)
        {
            row.Left.IsMultiSelected = false;
            if (row.Right != null)
            {
                row.Right.IsMultiSelected = false;
            }
        }
        SelectedSongCount = 0;
    }

    [RelayCommand]
    private void PlaylistEmptyPrimaryAction()
    {
        if (SelectedPlaylist != null)
        {
            OpenPlaylistPicker();
        }
        else
        {
            BeginCreatePlaylist();
        }
    }

    [RelayCommand]
    private void AddSelectedPlaylistToQueue()
    {
        if (SelectedPlaylist == null)
            return;

        CustomPlaylist target = SelectedPlaylist;
        List<LibrarySong> songs = ResolvePlaylistSongs(target).ToList();
        if (songs.Count == 0)
        {
            _mainViewModel.ShowTransientNotification(LocalizationService.Instance.Format("StrLib_PlEmptyMsg", target.Name));
            return;
        }

        bool wasIdle = _mainViewModel.CurrentTrack == null;
        int added = _playlistService.AppendFromLibrary(songs);
        if (wasIdle && added > 0)
        {
            TrackItem? first = _playlistService.SelectByPath(songs[0].FilePath);
            if (first != null)
            {
                _mainViewModel.PlayTrack(first);
            }
        }

        _mainViewModel.ShowTransientNotification(
            added > 0
                ? LocalizationService.Instance.Format("StrLib_PlQueuedMsg", target.Name, added)
                : LocalizationService.Instance.Format("StrLib_PlAllQueuedMsg", target.Name));
    }

    [RelayCommand]
    private void OpenPlaylistPicker()
    {
        if (SelectedPlaylist == null)
        {
            BeginCreatePlaylist();
            return;
        }

        if (_libraryService.Data.Songs.Count == 0)
        {
            _mainViewModel.ShowTransientNotification(LocalizationService.Instance.GetString("StrLib_EmptyPromptImport"));
            return;
        }

        IsSettingsSelected = false;
        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in SelectedPlaylist.SongPaths)
        {
            if (MusicLibraryService.TryNormalizePath(p, out string normalized))
            {
                existingPaths.Add(normalized);
            }
        }

        _allPickerItems = SortSongs(_libraryService.Data.Songs)
            .Select(song => new PlaylistPickerItem
            {
                Song = song,
                IsAlreadyInPlaylist = !string.IsNullOrEmpty(song.NormalizedPath) &&
                                      existingPaths.Contains(song.NormalizedPath)
            })
            .ToList();

        PlaylistPickerSearchQuery = string.Empty;
        HideAlreadyInPlaylist = false;
        PickerSelectedCount = 0;
        RefreshPickerSongs();
        IsPlaylistPickerOpen = true;
        OnPropertyChanged(nameof(PickerTitle));
        OnPropertyChanged(nameof(IsPickerEmpty));
    }

    [RelayCommand]
    private void ClosePlaylistPicker()
    {
        IsPlaylistPickerOpen = false;
        PickerSelectedCount = 0;
        OnPropertyChanged(nameof(IsPickerEmpty));
    }

    public void ClearPickerItemsIfClosed()
    {
        if (IsPlaylistPickerOpen)
            return;

        _allPickerItems = [];
        PickerSongs.ReplaceAll(Array.Empty<PlaylistPickerItem>());
        OnPropertyChanged(nameof(IsPickerEmpty));
    }

    public void TogglePickerItem(PlaylistPickerItem item)
    {
        if (item.IsAlreadyInPlaylist)
            return;

        item.IsSelected = !item.IsSelected;
        PickerSelectedCount = _allPickerItems.Count(i => i.IsSelected && !i.IsAlreadyInPlaylist);
    }

    [RelayCommand]
    private void SelectAllPickerSongs()
    {
        foreach (PlaylistPickerItem item in PickerSongs)
        {
            if (!item.IsAlreadyInPlaylist)
            {
                item.IsSelected = true;
            }
        }
        PickerSelectedCount = _allPickerItems.Count(i => i.IsSelected && !i.IsAlreadyInPlaylist);
    }

    [RelayCommand]
    private void ClearPickerSelection()
    {
        foreach (PlaylistPickerItem item in _allPickerItems)
        {
            item.IsSelected = false;
        }
        foreach (PlaylistPickerItem item in PickerSongs)
        {
            item.IsSelected = false;
        }
        PickerSelectedCount = 0;
    }

    [RelayCommand]
    private void ConfirmAddPickerSongs()
    {
        if (SelectedPlaylist == null)
            return;

        List<LibrarySong> songsToAdd = _allPickerItems
            .Where(i => i.IsSelected && !i.IsAlreadyInPlaylist)
            .Select(i => i.Song)
            .ToList();

        if (songsToAdd.Count == 0)
            return;

        CustomPlaylist target = SelectedPlaylist;
        int added = AddSongsToPlaylist(target, songsToAdd);
        ClosePlaylistPicker();
        _mainViewModel.ShowTransientNotification(
            added > 0
                ? LocalizationService.Instance.Format("StrLib_AddedToPl", target.Name, added)
                : LocalizationService.Instance.Format("StrLib_AllAlreadyInPl", target.Name));
    }

    partial void OnPlaylistPickerSearchQueryChanged(string value)
    {
        if (IsPlaylistPickerOpen)
        {
            RefreshPickerSongs();
        }
    }

    partial void OnHideAlreadyInPlaylistChanged(bool value)
    {
        if (IsPlaylistPickerOpen)
        {
            RefreshPickerSongs();
        }
    }

    private void RefreshPickerSongs()
    {
        string query = PlaylistPickerSearchQuery.Trim();
        IEnumerable<PlaylistPickerItem> filtered = _allPickerItems;
        if (HideAlreadyInPlaylist)
        {
            filtered = filtered.Where(i => !i.IsAlreadyInPlaylist);
        }

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(i =>
                i.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                i.DisplayArtist.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                i.DisplayAlbum.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        PickerSongs.ReplaceAll(filtered.ToList());
        OnPropertyChanged(nameof(IsPickerEmpty));
    }

    private void RefreshPlaylistChipCounts()
    {
        System.Windows.Data.CollectionViewSource.GetDefaultView(Playlists)?.Refresh();
    }

    partial void OnSelectedPlaylistChanged(CustomPlaylist? value)
    {
        foreach (CustomPlaylist p in Playlists)
        {
            p.IsSelected = ReferenceEquals(p, value);
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        _searchDebounceTimer.Stop();
        if (string.IsNullOrWhiteSpace(value))
        {
            RefreshAllViews();
        }
        else
        {
            _searchDebounceTimer.Start();
        }
    }

    partial void OnSelectedSortOptionChanged(LibrarySortOption value)
    {
        if (value == null)
            return;
        _mainViewModel.LibrarySortMode = value.Mode;
        RefreshDisplayedSongs();
    }

    partial void OnIsSortDescendingChanged(bool value)
    {
        _mainViewModel.LibrarySortDescending = value;
        RefreshDisplayedSongs();
    }

    private void RefreshAllViews()
    {
        RebuildGroups();
        RefreshDisplayedSongs();
    }

    private void RebuildGroups()
    {
        string query = SearchQuery.Trim();
        IEnumerable<LibrarySong> all = _libraryService.Data.Songs;

        // Rebuild Artists using single-Reset batch update (filter before sorting each group).
        var artists = all
            .GroupBy(s => s.DisplayArtist, StringComparer.OrdinalIgnoreCase)
            .Where(g => string.IsNullOrEmpty(query) || g.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(g =>
            {
                var songs = SortSongs(g).ToList();
                string? coverPath = songs.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.CoverCachePath))?.CoverCachePath;
                return new ArtistGroup
                {
                    Name = g.Key,
                    SongCount = songs.Count,
                    CoverCachePath = coverPath,
                    Songs = songs
                };
            })
            .OrderByDescending(a => a.SongCount)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ArtistGroups.ReplaceAll(artists);

        if (SelectedArtist != null)
        {
            SelectedArtist = ArtistGroups.FirstOrDefault(
                a => string.Equals(a.Name, SelectedArtist.Name, StringComparison.OrdinalIgnoreCase));
        }
        SelectedArtist ??= ArtistGroups.FirstOrDefault();

        // Rebuild Albums using single-Reset batch update + virtualized row chunking
        var albums = all
            .GroupBy(s => s.DisplayAlbum, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                if (!string.IsNullOrEmpty(query) &&
                    !g.Key.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !g.Any(s => s.DisplayArtist.Contains(query, StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                var songs = SortSongs(g).ToList();
                string? coverPath = songs.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.CoverCachePath))?.CoverCachePath;
                return new AlbumGroup
                {
                    AlbumName = g.Key,
                    ArtistName = songs[0].DisplayArtist,
                    SongCount = songs.Count,
                    CoverCachePath = coverPath,
                    Songs = songs
                };
            })
            .Where(al => al != null)
            .Select(al => al!)
            .OrderByDescending(al => al.SongCount)
            .ThenBy(al => al.AlbumName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AlbumGroups.ReplaceAll(albums);
        RebuildAlbumRows();

        if (SelectedAlbum != null)
        {
            SelectedAlbum = AlbumGroups.FirstOrDefault(
                al => string.Equals(al.AlbumName, SelectedAlbum.AlbumName, StringComparison.OrdinalIgnoreCase));
        }
    }

    private int GetAlbumColumns()
    {
        double w = _mainViewModel.IsLibraryMaximized && _mainViewModel.MaximizedLibraryWidth > 0
            ? _mainViewModel.MaximizedLibraryWidth
            : _mainViewModel.LibraryWidth;
        double scale = _mainViewModel.LibraryAutoScale;
        double cardWidth = Math.Round(Math.Clamp(166.0 * scale, 148.0, 270.0));
        double slotWidth = cardWidth + 12.0;
        double available = Math.Max(360.0, w - 58.0);
        return Math.Max(2, (int)Math.Floor(available / slotWidth));
    }

    private void RebuildAlbumRows()
    {
        int cols = GetAlbumColumns();
        _lastAlbumColumns = cols;
        if (AlbumGroups.Count == 0)
        {
            AlbumRows.ReplaceAll(Array.Empty<AlbumRowGroup>());
            return;
        }

        var rows = new List<AlbumRowGroup>((AlbumGroups.Count + cols - 1) / cols);
        for (int i = 0; i < AlbumGroups.Count; i += cols)
        {
            int count = Math.Min(cols, AlbumGroups.Count - i);
            var chunk = new AlbumGroup[count];
            for (int c = 0; c < count; c++)
            {
                chunk[c] = AlbumGroups[i + c];
            }
            rows.Add(new AlbumRowGroup { Items = chunk });
        }
        AlbumRows.ReplaceAll(rows);
    }

    private void RefreshDisplayedSongs()
    {
        if (ActiveSegment == LibrarySegment.Albums && SelectedAlbum == null)
        {
            OnPropertyChanged(nameof(SongCountText));
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }

        IEnumerable<LibrarySong> source = ActiveSegment switch
        {
            LibrarySegment.Playlists when SelectedPlaylist != null => ResolvePlaylistSongs(SelectedPlaylist),
            LibrarySegment.Playlists => Array.Empty<LibrarySong>(),
            LibrarySegment.Artists when SelectedArtist != null => SelectedArtist.Songs,
            LibrarySegment.Artists => Array.Empty<LibrarySong>(),
            LibrarySegment.Albums when SelectedAlbum != null => SelectedAlbum.Songs,
            LibrarySegment.Albums => Array.Empty<LibrarySong>(),
            _ => _libraryService.Data.Songs
        };

        string query = SearchQuery.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            source = source.Where(s =>
                s.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.DisplayArtist.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.DisplayAlbum.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var sorted = SortSongs(source).ToList();
        DisplayedSongs.ReplaceAll(sorted);
        RebuildDisplayedSongRows(sorted);

        SyncPlayingHighlight();
        if (IsMultiSelectMode)
        {
            SelectedSongCount = DisplayedSongs.Count(s => s.IsMultiSelected);
        }
        OnPropertyChanged(nameof(SongCountText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsPlaylistEmpty));
        OnPropertyChanged(nameof(IsLibraryEmpty));
        OnPropertyChanged(nameof(CanEnterMultiSelect));
    }

    private void RebuildDisplayedSongRows(IReadOnlyList<LibrarySong> songs)
    {
        if (songs.Count == 0)
        {
            DisplayedSongRows.ReplaceAll(Array.Empty<SongRowPair>());
            return;
        }

        var rows = new List<SongRowPair>((songs.Count + 1) / 2);
        for (int i = 0; i < songs.Count; i += 2)
        {
            rows.Add(new SongRowPair
            {
                Left = songs[i],
                Right = i + 1 < songs.Count ? songs[i + 1] : null
            });
        }
        DisplayedSongRows.ReplaceAll(rows);
    }

    private void AppendSongsToDisplayedRows(IReadOnlyList<LibrarySong> songs)
    {
        if (songs.Count == 0)
            return;

        int i = 0;
        if (DisplayedSongRows.Count > 0 && DisplayedSongRows[^1].Right == null)
        {
            DisplayedSongRows[^1] = new SongRowPair
            {
                Left = DisplayedSongRows[^1].Left,
                Right = songs[0]
            };
            i = 1;
        }

        if (i >= songs.Count)
            return;

        var rows = new List<SongRowPair>((songs.Count - i + 1) / 2);
        for (; i < songs.Count; i += 2)
        {
            rows.Add(new SongRowPair
            {
                Left = songs[i],
                Right = i + 1 < songs.Count ? songs[i + 1] : null
            });
        }
        DisplayedSongRows.AddRange(rows);
    }

    private IEnumerable<LibrarySong> ResolvePlaylistSongs(CustomPlaylist playlist)
    {
        var songMap = new Dictionary<string, LibrarySong>(StringComparer.OrdinalIgnoreCase);
        foreach (LibrarySong s in _libraryService.Data.Songs)
        {
            string normalized = s.NormalizedPath;
            if (!string.IsNullOrEmpty(normalized))
            {
                songMap.TryAdd(normalized, s);
            }
        }

        foreach (string p in playlist.SongPaths)
        {
            if (MusicLibraryService.TryNormalizePath(p, out string normalized) &&
                songMap.TryGetValue(normalized, out LibrarySong? matched))
            {
                yield return matched;
            }
        }
    }

    private IEnumerable<LibrarySong> SortSongs(IEnumerable<LibrarySong> source)
    {
        LibrarySortMode mode = SelectedSortOption?.Mode ?? LibrarySortMode.AddedDate;
        return mode switch
        {
            LibrarySortMode.Duration => IsSortDescending
                ? source.OrderByDescending(s => s.DurationSeconds)
                : source.OrderBy(s => s.DurationSeconds),
            LibrarySortMode.FileSize => IsSortDescending
                ? source.OrderByDescending(s => s.FileSizeBytes)
                : source.OrderBy(s => s.FileSizeBytes),
            _ => IsSortDescending
                ? source.OrderByDescending(s => s.AddedAtUtc)
                : source.OrderBy(s => s.AddedAtUtc)
        };
    }

    [RelayCommand(CanExecute = nameof(HasCurrentPlayingSong))]
    private void LocateCurrentSong()
    {
        LibrarySong? target = ResolveCurrentPlayingSong();
        if (target != null)
        {
            ScrollToSongRequested?.Invoke(this, target);
        }
    }

    private LibrarySong? ResolveCurrentPlayingSong()
    {
        string? currentPath = _mainViewModel.CurrentTrack?.FilePath;
        if (!MusicLibraryService.TryNormalizePath(currentPath, out string fullPath))
            return null;

        return DisplayedSongs.FirstOrDefault(s =>
            string.Equals(s.NormalizedPath, fullPath, StringComparison.OrdinalIgnoreCase));
    }

    private void SyncPlayingHighlight()
    {
        bool hasCurrent = MusicLibraryService.TryNormalizePath(_mainViewModel.CurrentTrack?.FilePath, out string fullCurrentPath);
        foreach (LibrarySong song in DisplayedSongs)
        {
            song.IsCurrentPlaying = hasCurrent &&
                                    string.Equals(song.NormalizedPath, fullCurrentPath, StringComparison.OrdinalIgnoreCase);
        }

        OnPropertyChanged(nameof(HasCurrentPlayingSong));
        LocateCurrentSongCommand.NotifyCanExecuteChanged();
    }
}
