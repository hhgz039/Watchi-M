using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WatchiM.Audio;
using WatchiM.Models;
using WatchiM.Services;
using Application = System.Windows.Application;

namespace WatchiM.ViewModels;

/// <summary>
/// ViewModel for the independent translucent floating management window (Playlist + EQ & Output).
/// </summary>
public partial class PanelViewModel : ObservableObject, IDisposable
{
    private readonly AudioEngine _audioEngine;
    private readonly PlaylistService _playlistService;
    private readonly MainViewModel _mainViewModel;
    private readonly FileDialogService _fileDialogService;
    private readonly MusicLibraryService? _libraryService;
    private bool _suppressDeviceSync;
    private CancellationTokenSource? _outputSwitchDebounceCts;
    private volatile bool _pendingOutputSwitchActive;
    private AudioPipelineStatus? _lastPipelineStatus;

    public ObservableCollection<TrackItem> Tracks => _playlistService.Tracks;
    public MainViewModel Player => _mainViewModel;
    public UpdateSettingsViewModel Updates { get; }
    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = [];
    public ObservableCollection<EqualizerBand> EqualizerBands { get; } = [];
    public ObservableCollection<EqualizerPreset> Presets { get; } = new(EqualizerPreset.CreateDefaults());

    public IReadOnlyList<LocalizedChoice<bool>> OutputModeOptions { get; } =
    [
        new(false, "StrSet_WasapiShared"),
        new(true, "StrSet_WasapiExclusive")
    ];

    public double? PanelWindowLeft { get; set; }
    public double? PanelWindowTop { get; set; }

    [ObservableProperty]
    private bool _isCreatingPreset;
    private bool _disposed;
    private CancellationTokenSource? _eqPersistDebounceCts;

    [ObservableProperty]
    private string _newPresetName = string.Empty;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedDevice;

    [ObservableProperty]
    private bool _useExclusiveMode;

    [ObservableProperty]
    private string _pipelineStatusText = LocalizationService.Instance.GetString("StrAudio_StandbyShared");

    [ObservableProperty]
    private bool _isEqualizerEnabled = true;

    [ObservableProperty]
    private bool _isSoftLimiterEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CrossfadeDisplayText))]
    private double _crossfadeSeconds;

    public string CrossfadeDisplayText => CrossfadeSeconds <= 0.05
        ? LocalizationService.Instance.GetString("StrSet_CrossfadeOff")
        : LocalizationService.Instance.Format("StrSet_CrossfadeSec", CrossfadeSeconds);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VinylSpeedText))]
    private double _vinylSecondsPerRevolution = 8.0;

    public string VinylSpeedText => LocalizationService.Instance.Format("StrSet_SecFmt", VinylSecondsPerRevolution);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivePresetDisplayName))]
    [NotifyPropertyChangedFor(nameof(ActivePresetLabelText))]
    private string _activePresetName = "原声";

    public string ActivePresetDisplayName => EqualizerPreset.LocalizeName(ActivePresetName);
    public string ActivePresetLabelText => LocalizationService.Instance.Format("StrEq_CurrentFmt", ActivePresetDisplayName);

    public string TrackCountText => LocalizationService.Instance.Format("StrCommon_TotalSongs", Tracks.Count);
    public bool HasCurrentPlayingTrack => ResolveCurrentPlayingTrack() != null;

    public event EventHandler<TrackItem>? ScrollToTrackRequested;

    public PanelViewModel(
        AudioEngine audioEngine,
        PlaylistService playlistService,
        MainViewModel mainViewModel,
        FileDialogService fileDialogService,
        UpdateService updateService,
        MusicLibraryService? libraryService = null)
    {
        _audioEngine = audioEngine;
        _playlistService = playlistService;
        _mainViewModel = mainViewModel;
        _fileDialogService = fileDialogService;
        _libraryService = libraryService;
        Updates = new UpdateSettingsViewModel(updateService, fileDialogService);

        for (int i = 0; i < 10; i++)
        {
            EqualizerBands.Add(new EqualizerBand
            {
                Index = i,
                Frequency = EqualizerSampleProvider.BandFrequencies[i],
                Label = EqualizerSampleProvider.BandLabels[i],
                GainChangedCallback = OnBandGainChanged
            });
        }

        _playlistService.Tracks.CollectionChanged += OnTracksCollectionChanged;
        _audioEngine.PipelineStatusChanged += OnPipelineStatusChanged;
        _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var opt in OutputModeOptions) opt.RefreshLabel();
        foreach (var preset in Presets)
        {
            preset.NotifyDisplayNameChanged();
        }
        OnPropertyChanged(nameof(CrossfadeDisplayText));
        OnPropertyChanged(nameof(VinylSpeedText));
        OnPropertyChanged(nameof(ActivePresetDisplayName));
        OnPropertyChanged(nameof(ActivePresetLabelText));
        OnPropertyChanged(nameof(TrackCountText));
        if (_lastPipelineStatus is { } st)
        {
            PipelineStatusText = st.Summary;
        }
        else
        {
            PipelineStatusText = LocalizationService.Instance.GetString(UseExclusiveMode ? "StrAudio_StandbyExclusive" : "StrAudio_StandbyShared");
        }
        string? prevDeviceId = SelectedDevice?.Id;
        var snapshot = OutputDevices.ToList();
        _suppressDeviceSync = true;
        try
        {
            OutputDevices.Clear();
            foreach (var d in snapshot)
            {
                OutputDevices.Add(d);
            }
            if (prevDeviceId != null)
            {
                SelectedDevice = OutputDevices.FirstOrDefault(d => d.Id == prevDeviceId);
            }
        }
        finally
        {
            _suppressDeviceSync = false;
        }
    }

    public void InitializeFromSettings(AppSettings settings)
    {
        _suppressDeviceSync = true;
        try
        {
            IsPinned = settings.IsPanelPinned;
            UseExclusiveMode = settings.UseExclusiveMode;
            IsEqualizerEnabled = settings.IsEqualizerEnabled;
            IsSoftLimiterEnabled = settings.IsSoftLimiterEnabled;
            CrossfadeSeconds = Math.Clamp(settings.CrossfadeSeconds, 0.0, 12.0);
            _audioEngine.CrossfadeSeconds = CrossfadeSeconds;
            VinylSecondsPerRevolution = settings.VinylSecondsPerRevolution;
            PanelWindowLeft = settings.PanelWindowLeft;
            PanelWindowTop = settings.PanelWindowTop;

            // Load user-defined custom presets after defaults
            for (int i = Presets.Count - 1; i >= 0; i--)
            {
                if (Presets[i].IsCustom)
                    Presets.RemoveAt(i);
            }
            if (settings.CustomEqualizerPresets != null)
            {
                foreach (CustomEqualizerPresetData custom in settings.CustomEqualizerPresets)
                {
                    if (string.IsNullOrWhiteSpace(custom.Name) || custom.Gains == null || custom.Gains.Length != 10)
                        continue;
                    if (Presets.Any(p => string.Equals(p.Name, custom.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
                        continue;
                    double[] clamped = custom.Gains.Select(g => Math.Clamp(g, -12.0, 12.0)).ToArray();
                    Presets.Add(new EqualizerPreset(custom.Name.Trim(), clamped, isCustom: true));
                }
            }

            for (int i = 0; i < 10 && i < settings.EqualizerGains.Length; i++)
            {
                EqualizerBands[i].GainDb = Math.Clamp(settings.EqualizerGains[i], -12.0, 12.0);
            }

            RestorePresetSelectionFromSettings(settings.ActiveEqualizerPresetName);
            RefreshDevicesInternal(settings.AudioDeviceId);
            UpdatePipelineText(null);
        }
        finally
        {
            _suppressDeviceSync = false;
        }
    }

    public double[] ExportEqualizerGains()
        => EqualizerBands.Select(b => b.GainDb).ToArray();

    public List<CustomEqualizerPresetData> ExportCustomPresets()
        => Presets.Where(p => p.IsCustom)
                  .Select(p => new CustomEqualizerPresetData
                  {
                      Name = p.Name,
                      Gains = p.Gains.ToArray()
                  })
                  .ToList();

    [RelayCommand]
    private void SelectTab(string indexStr)
    {
        if (int.TryParse(indexStr, out int idx))
        {
            SelectedTabIndex = idx;
        }
    }

    [RelayCommand]
    private void TogglePin()
    {
        IsWindowPinned = !IsWindowPinned;
    }

    partial void OnIsPinnedChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(IsWindowPinned));
        _mainViewModel.RequestPersistState();
    }

    public bool IsWindowPinned
    {
        get => _mainViewModel.IsTopmost;
        set
        {
            if (_mainViewModel.IsTopmost != value)
            {
                _mainViewModel.IsTopmost = value;
                OnPropertyChanged(nameof(IsWindowPinned));
            }
        }
    }

    [RelayCommand]
    private void AddFiles()
    {
        string[]? files = _fileDialogService.PickAudioFiles();
        if (files != null && files.Length > 0)
        {
            bool shouldAutoPlay = _mainViewModel.CurrentTrack == null;
            _mainViewModel.ImportAndPlayPaths(files, autoPlay: shouldAutoPlay);
        }
    }

    [RelayCommand]
    private void AddFolder()
    {
        string? folder = _fileDialogService.PickFolder();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            bool shouldAutoPlay = _mainViewModel.CurrentTrack == null;
            _mainViewModel.ImportAndPlayPaths([folder], autoPlay: shouldAutoPlay);
        }
    }

    public IReadOnlyList<CustomPlaylist> GetAvailablePlaylists()
    {
        if (_libraryService == null)
            return Array.Empty<CustomPlaylist>();

        return _libraryService.Data.Playlists.ToList();
    }

    public void PlayLibraryPlaylist(CustomPlaylist? playlist)
    {
        if (playlist == null || _libraryService == null)
            return;

        var songMap = new Dictionary<string, LibrarySong>(StringComparer.OrdinalIgnoreCase);
        foreach (LibrarySong s in _libraryService.Data.Songs)
        {
            string normalized = s.NormalizedPath;
            if (!string.IsNullOrEmpty(normalized))
            {
                songMap.TryAdd(normalized, s);
            }
        }

        var songs = new List<LibrarySong>(playlist.SongPaths.Count);
        foreach (string p in playlist.SongPaths)
        {
            if (MusicLibraryService.TryNormalizePath(p, out string normalized) &&
                songMap.TryGetValue(normalized, out LibrarySong? matched))
            {
                songs.Add(matched);
            }
        }

        if (songs.Count == 0)
        {
            _mainViewModel.ShowTransientNotification(LocalizationService.Instance.Format("StrLib_PlNoPlayableMsg", playlist.Name));
            return;
        }

        _playlistService.SyncFromLibrary(songs, songs[0].FilePath);
        TrackItem? firstTrack = _playlistService.SelectByPath(songs[0].FilePath);
        if (firstTrack != null)
        {
            _mainViewModel.PlayTrack(firstTrack);
        }
        _mainViewModel.ShowTransientNotification(LocalizationService.Instance.Format("StrLib_PlPlayingMsg", playlist.Name, songs.Count));
    }

    [RelayCommand]
    private void ClearPlaylist()
    {
        _playlistService.Clear();
        _mainViewModel.OnPlaylistCleared();
    }

    [RelayCommand]
    private void PlayTrack(TrackItem? track)
    {
        if (track != null)
        {
            _mainViewModel.PlayTrack(track);
        }
    }

    [RelayCommand]
    private void PlayNextTrack(TrackItem? track)
    {
        if (track == null)
            return;

        _ = _mainViewModel.QueueTrackNextAsync(track.FilePath).ContinueWith(
            t =>
            {
                string msg = t.Exception?.GetBaseException().Message ?? LocalizationService.Instance.GetString("StrCommon_UnknownError");
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    _mainViewModel.ShowTransientNotification(LocalizationService.Instance.Format("StrMsg_QueueInsertFailed", msg)));
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    [RelayCommand(CanExecute = nameof(HasCurrentPlayingTrack))]
    private void LocateCurrentTrack()
    {
        TrackItem? target = ResolveCurrentPlayingTrack();
        if (target != null)
        {
            ScrollToTrackRequested?.Invoke(this, target);
        }
    }

    private TrackItem? ResolveCurrentPlayingTrack()
    {
        if (_mainViewModel.CurrentTrack is TrackItem current && Tracks.Contains(current))
            return current;

        return Tracks.FirstOrDefault(t => t.IsPlaying);
    }

    [RelayCommand]
    private void RemoveTrack(TrackItem? track)
    {
        if (track == null)
            return;

        _mainViewModel.OnTrackRemoved(track);
        _playlistService.RemoveTrack(track);
    }

    [RelayCommand]
    private void OpenTrackFolder(TrackItem? track)
    {
        if (track == null || !File.Exists(track.FilePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{track.FilePath}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        RefreshDevicesInternal(SelectedDevice?.Id);
    }

    [RelayCommand]
    private void ApplyPreset(EqualizerPreset? preset)
    {
        if (preset == null)
            return;

        _suppressDeviceSync = true;
        try
        {
            for (int i = 0; i < 10 && i < preset.Gains.Count; i++)
            {
                EqualizerBands[i].GainDb = preset.Gains[i];
            }
        }
        finally
        {
            _suppressDeviceSync = false;
        }

        SetActivePreset(preset.Name);
        CancelEqualizerPersistDebounce();
        _mainViewModel.RequestPersistState();
    }

    [RelayCommand]
    private void ResetEqualizer()
    {
        _suppressDeviceSync = true;
        try
        {
            foreach (var band in EqualizerBands)
            {
                band.GainDb = 0.0;
            }
        }
        finally
        {
            _suppressDeviceSync = false;
        }

        SetActivePreset("原声");
        _mainViewModel.RequestPersistState();
    }

    [RelayCommand]
    private void BeginSaveCustomPreset()
    {
        NewPresetName = string.Empty;
        IsCreatingPreset = true;
    }

    [RelayCommand]
    private void CancelSaveCustomPreset()
    {
        IsCreatingPreset = false;
        NewPresetName = string.Empty;
    }

    [RelayCommand]
    private void ConfirmSaveCustomPreset()
    {
        string name = NewPresetName.Trim();
        IsCreatingPreset = false;

        if (string.IsNullOrEmpty(name))
        {
            int idx = 1;
            while (Presets.Any(p => string.Equals(p.Name, LocalizationService.Instance.Format("StrEq_CustomFmt", idx), StringComparison.OrdinalIgnoreCase)))
            {
                idx++;
            }
            name = LocalizationService.Instance.Format("StrEq_CustomFmt", idx);
        }

        // Prevent overwriting built-in presets
        EqualizerPreset? existing = Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null && !existing.IsCustom)
        {
            name = LocalizationService.Instance.Format("StrEq_CustomSuffix", name);
            existing = Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        double[] gains = ExportEqualizerGains();
        if (existing != null && existing.IsCustom)
        {
            int pos = Presets.IndexOf(existing);
            Presets[pos] = new EqualizerPreset(name, gains, isActive: true, isCustom: true);
        }
        else
        {
            Presets.Add(new EqualizerPreset(name, gains, isActive: true, isCustom: true));
        }

        SetActivePreset(name);
        _mainViewModel.RequestPersistState();
    }

    [RelayCommand]
    private void DeleteCustomPreset(EqualizerPreset? preset)
    {
        if (preset == null || !preset.IsCustom)
            return;

        Presets.Remove(preset);
        SyncActivePresetFromGains();
        _mainViewModel.RequestPersistState();
    }

    private void SetActivePreset(string? name)
    {
        ActivePresetName = string.IsNullOrWhiteSpace(name) ? LocalizationService.Instance.GetString("StrCommon_UntitledPreset") : name;
        foreach (var p in Presets)
        {
            p.IsActive = name != null && string.Equals(p.Name, name, StringComparison.Ordinal);
        }
    }

    public string ExportActivePresetName()
    {
        return Presets.FirstOrDefault(p => p.IsActive)?.Name ?? string.Empty;
    }

    private void RestorePresetSelectionFromSettings(string? savedPresetName)
    {
        if (!string.IsNullOrWhiteSpace(savedPresetName))
        {
            var preferred = Presets.FirstOrDefault(p =>
                string.Equals(p.Name, savedPresetName, StringComparison.OrdinalIgnoreCase));
            if (preferred != null && GainsMatchPreset(preferred))
            {
                SetActivePreset(preferred.Name);
                return;
            }
        }

        SyncActivePresetFromGains();
        if (Presets.Any(p => p.IsActive))
            return;

        // Heal legacy configs where SettingsService previously clamped negative EQ bands to 0.
        if (savedPresetName == null)
        {
            EqualizerPreset? healedPreset = null;
            int matchCount = 0;
            foreach (var preset in Presets)
            {
                if (!MatchesPresetWithZeroedNegatives(preset))
                    continue;

                healedPreset = preset;
                matchCount++;
                if (matchCount > 1)
                    break;
            }

            if (matchCount == 1 && healedPreset != null)
            {
                for (int i = 0; i < 10 && i < healedPreset.Gains.Count; i++)
                {
                    EqualizerBands[i].GainDb = healedPreset.Gains[i];
                }

                SetActivePreset(healedPreset.Name);
            }
        }
    }

    private bool GainsMatchPreset(EqualizerPreset preset)
    {
        for (int i = 0; i < 10 && i < preset.Gains.Count; i++)
        {
            if (Math.Abs(EqualizerBands[i].GainDb - preset.Gains[i]) > 0.05)
                return false;
        }

        return true;
    }

    private bool MatchesPresetWithZeroedNegatives(EqualizerPreset preset)
    {
        if (preset.Gains.Count < 10)
            return false;

        bool hasNegativeBand = false;
        for (int i = 0; i < 10; i++)
        {
            double targetGain = preset.Gains[i];
            double loadedGain = EqualizerBands[i].GainDb;
            if (targetGain < -0.05)
            {
                hasNegativeBand = true;
                if (Math.Abs(loadedGain) > 0.05)
                    return false;
            }
            else if (Math.Abs(loadedGain - targetGain) > 0.05)
            {
                return false;
            }
        }

        return hasNegativeBand;
    }

    private void SyncActivePresetFromGains()
    {
        foreach (var p in Presets)
        {
            if (GainsMatchPreset(p))
            {
                SetActivePreset(p.Name);
                return;
            }
        }

        SetActivePreset(null);
    }

    private void RefreshDevicesInternal(string? preferredDeviceId)
    {
        _suppressDeviceSync = true;
        try
        {
            IReadOnlyList<AudioDeviceInfo> devices = WasapiDeviceEnumerator.GetOutputDevices();
            OutputDevices.Clear();
            foreach (var d in devices)
            {
                OutputDevices.Add(d);
            }

            AudioDeviceInfo? match = null;
            if (!string.IsNullOrWhiteSpace(preferredDeviceId))
            {
                match = OutputDevices.FirstOrDefault(
                    d => string.Equals(d.Id, preferredDeviceId, StringComparison.OrdinalIgnoreCase));
            }
            match ??= OutputDevices.FirstOrDefault(d => d.IsDefault) ?? OutputDevices.FirstOrDefault();
            SelectedDevice = match;
        }
        finally
        {
            _suppressDeviceSync = false;
        }
    }

    partial void OnSelectedDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressDeviceSync || value == null)
            return;

        ScheduleOutputSwitch(value.Id, UseExclusiveMode);
    }

    partial void OnUseExclusiveModeChanged(bool value)
    {
        if (_suppressDeviceSync)
            return;

        ScheduleOutputSwitch(SelectedDevice?.Id, value);
    }

    private void ScheduleOutputSwitch(string? deviceId, bool useExclusiveMode)
    {
        if (_disposed)
            return;

        _pendingOutputSwitchActive = true;
        PipelineStatusText = LocalizationService.Instance.GetString(useExclusiveMode ? "StrAudio_SwitchingExclusive" : "StrAudio_SwitchingShared");

        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        var previous = Interlocked.Exchange(ref _outputSwitchDebounceCts, cts);
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(220, token).ConfigureAwait(false);
                if (_disposed || token.IsCancellationRequested)
                    return;

                _pendingOutputSwitchActive = false;
                await _audioEngine.SwitchOutputConfigurationAsync(deviceId, useExclusiveMode).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _pendingOutputSwitchActive = false;
                Trace.WriteLine($"[PanelViewModel] Deferred output switch failed: {ex.Message}");
            }
        });
    }

    partial void OnIsEqualizerEnabledChanged(bool value)
    {
        _audioEngine.IsEqualizerEnabled = value;
        if (!_suppressDeviceSync)
        {
            _mainViewModel.RequestPersistState();
        }
    }

    partial void OnIsSoftLimiterEnabledChanged(bool value)
    {
        _audioEngine.IsSoftLimiterEnabled = value;
        if (!_suppressDeviceSync)
        {
            _mainViewModel.RequestPersistState();
        }
    }

    partial void OnCrossfadeSecondsChanged(double value)
    {
        double safe = double.IsFinite(value) ? Math.Clamp(Math.Round(value * 2.0) / 2.0, 0.0, 12.0) : 0.0;
        if (Math.Abs(safe - value) > 0.001)
        {
            CrossfadeSeconds = safe;
            return;
        }

        _audioEngine.CrossfadeSeconds = safe;
        if (!_suppressDeviceSync)
        {
            _mainViewModel.NotifyCrossfadeSettingChanged();
            ScheduleEqualizerPersist();
        }
    }

    partial void OnVinylSecondsPerRevolutionChanged(double value)
    {
        double clamped = Math.Clamp(value, 4.0, 16.0);
        if (Math.Abs(_mainViewModel.VinylSecondsPerRevolution - clamped) > 0.01)
        {
            _mainViewModel.VinylSecondsPerRevolution = clamped;
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.VinylSecondsPerRevolution))
        {
            VinylSecondsPerRevolution = _mainViewModel.VinylSecondsPerRevolution;
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentTrack))
        {
            OnPropertyChanged(nameof(HasCurrentPlayingTrack));
            LocateCurrentTrackCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsTopmost))
        {
            OnPropertyChanged(nameof(IsWindowPinned));
        }
    }

    private void OnBandGainChanged(int index, double gainDb)
    {
        _audioEngine.SetBandGain(index, gainDb);
        if (!_suppressDeviceSync)
        {
            SyncActivePresetFromGains();
            ScheduleEqualizerPersist();
        }
    }

    private void CancelEqualizerPersistDebounce()
    {
        var previous = Interlocked.Exchange(ref _eqPersistDebounceCts, null);
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    private void ScheduleEqualizerPersist()
    {
        if (_disposed)
            return;

        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        var previous = Interlocked.Exchange(ref _eqPersistDebounceCts, cts);
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (_disposed || token.IsCancellationRequested)
                    return;

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    _ = dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!_disposed && !token.IsCancellationRequested)
                        {
                            _mainViewModel.RequestPersistState();
                        }
                    }));
                }
                else
                {
                    _mainViewModel.RequestPersistState();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[PanelViewModel] Deferred EQ persist failed: {ex.Message}");
            }
        });
    }

    private void OnTracksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(TrackCountText));
        OnPropertyChanged(nameof(HasCurrentPlayingTrack));
        LocateCurrentTrackCommand.NotifyCanExecuteChanged();
    }

    private void OnPipelineStatusChanged(object? sender, AudioPipelineStatus status)
    {
        _lastPipelineStatus = status;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_pendingOutputSwitchActive)
                return;

            // Keep radio state synchronized if WASAPI Exclusive fell back to Shared.
            if (UseExclusiveMode != _audioEngine.UseExclusiveMode)
            {
                _suppressDeviceSync = true;
                UseExclusiveMode = _audioEngine.UseExclusiveMode;
                _suppressDeviceSync = false;
            }
            UpdatePipelineText(status);
        });
    }

    private void UpdatePipelineText(AudioPipelineStatus? status)
    {
        if (status != null)
        {
            PipelineStatusText = status.Summary;
            return;
        }

        PipelineStatusText = LocalizationService.Instance.GetString(UseExclusiveMode ? "StrAudio_StandbyExclusive" : "StrAudio_StandbyShared");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelEqualizerPersistDebounce();
        var switchCts = Interlocked.Exchange(ref _outputSwitchDebounceCts, null);
        if (switchCts != null)
        {
            try { switchCts.Cancel(); } catch { }
            switchCts.Dispose();
        }
        Updates.Dispose();
        _playlistService.Tracks.CollectionChanged -= OnTracksCollectionChanged;
        _audioEngine.PipelineStatusChanged -= OnPipelineStatusChanged;
        _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
    }
}
