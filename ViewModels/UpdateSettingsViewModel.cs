using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WatchiM.Services;
using Application = System.Windows.Application;

namespace WatchiM.ViewModels;

/// <summary>
/// Thin UI-thread-marshaled ViewModel binding UpdateService state and commands to both settings cards.
/// </summary>
public partial class UpdateSettingsViewModel : ObservableObject, IDisposable
{
    private readonly UpdateService _updateService;
    private readonly FileDialogService _fileDialogService;
    private bool _disposed;

    public UpdateSettingsViewModel(UpdateService updateService, FileDialogService? fileDialogService = null)
    {
        _updateService = updateService;
        _fileDialogService = fileDialogService ?? new FileDialogService();
        _updateService.StateChanged += OnServiceStateChanged;
        LocalizationService.Instance.LanguageChanged += OnServiceStateChanged;
    }

    public string CurrentVersionText => _updateService.CurrentVersionText;
    public string RepositoryUrl => UpdateService.RepositoryUrl;
    public string InstallKindLabel => _updateService.InstallKindLabel;
    public string InstallDirectoryPath => _updateService.InstallDirectoryPath;
    public bool CanChangeInstallLocation =>
        _updateService.CanChangeInstallLocation &&
        _updateService.State is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Migrating);
    public bool AreAutoTogglesEnabled => _updateService.CanSelfUpdate;

    public bool AutoCheckUpdates
    {
        get => _updateService.AutoCheckUpdates;
        set
        {
            if (_updateService.AutoCheckUpdates != value)
            {
                _updateService.AutoCheckUpdates = value;
                OnPropertyChanged();
            }
        }
    }

    public bool AutoDownloadUpdates
    {
        get => _updateService.AutoDownloadUpdates;
        set
        {
            if (_updateService.AutoDownloadUpdates != value)
            {
                _updateService.AutoDownloadUpdates = value;
                OnPropertyChanged();
            }
        }
    }

    public string StatusMessage => _updateService.StatusMessage;
    public int DownloadProgress => _updateService.DownloadProgress;
    public bool IsChecking => _updateService.State == UpdateState.Checking;
    public bool IsDownloading => _updateService.State == UpdateState.Downloading;
    public bool IsMigrating => _updateService.State == UpdateState.Migrating;
    public bool CanCheckUpdates => _updateService.State is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Migrating);
    public bool CanDownload => _updateService.State == UpdateState.UpdateAvailable;
    public bool CanCancelDownload => _updateService.State == UpdateState.Downloading;
    public bool CanApplyNow => _updateService.State is UpdateState.ReadyToApply or UpdateState.ScheduledOnExit or UpdateState.Deferred;
    public bool CanScheduleExitUpdate => _updateService.State is UpdateState.ReadyToApply or UpdateState.Deferred;
    public bool CanDeferUpdate => _updateService.State is UpdateState.ReadyToApply or UpdateState.ScheduledOnExit;
    public bool ShowReleasesPageButton => _updateService.State is UpdateState.UnsupportedEnvironment or UpdateState.Error;

    [RelayCommand]
    private Task CheckForUpdatesAsync()
        => _updateService.CheckForUpdatesAsync(isManual: true);

    [RelayCommand]
    private Task DownloadUpdateAsync()
        => _updateService.DownloadAvailableUpdateAsync();

    [RelayCommand]
    private void CancelDownload()
        => _updateService.CancelDownload();

    [RelayCommand]
    private void ApplyNow()
        => _updateService.RequestApplyNowAndRestart();

    [RelayCommand]
    private void ScheduleExitUpdate()
        => _updateService.MarkApplyOnExit();

    [RelayCommand]
    private void DeferUpdate()
        => _updateService.DeferUpdate();

    [RelayCommand]
    private void OpenReleasesPage()
        => _updateService.OpenReleasesPage();

    [RelayCommand]
    private void OpenRepository()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = UpdateService.RepositoryUrl,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch failures.
        }
    }

    [RelayCommand]
    private void CopyRepositoryUrl()
    {
        try
        {
            System.Windows.Clipboard.SetText(UpdateService.RepositoryUrl);
        }
        catch
        {
            // Ignore transient clipboard lock errors.
        }
    }

    [RelayCommand]
    private void OpenInstallDirectory()
        => _updateService.OpenInstallDirectory();

    [RelayCommand]
    private async Task ChangeInstallLocationAsync()
    {
        if (!CanChangeInstallLocation)
            return;

        string? selected = _fileDialogService.PickFolder(
            LocalizationService.Instance.GetString("StrUpd_MigPickTitle"),
            _updateService.InstallDirectoryPath);
        if (string.IsNullOrWhiteSpace(selected))
            return;

        if (!UpdateService.TryResolveMigrationTarget(
                selected,
                _updateService.InstallDirectoryPath,
                out string resolvedTarget,
                out string validationError))
        {
            System.Windows.MessageBox.Show(
                validationError,
                LocalizationService.Instance.GetString("StrUpd_MigCannotTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        MessageBoxResult confirm = System.Windows.MessageBox.Show(
            LocalizationService.Instance.Format("StrUpd_MigConfirmBody", resolvedTarget),
            LocalizationService.Instance.GetString("StrUpd_MigConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        (bool success, string message) = await _updateService.MigrateInstallLocationAsync(resolvedTarget);
        if (!success && !_disposed)
        {
            System.Windows.MessageBox.Show(
                message,
                LocalizationService.Instance.GetString("StrUpd_MigFailedTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                _ = dispatcher.BeginInvoke(RefreshAllProperties);
            }
            return;
        }

        RefreshAllProperties();
    }

    private void RefreshAllProperties()
    {
        if (_disposed)
            return;

        OnPropertyChanged(nameof(CurrentVersionText));
        OnPropertyChanged(nameof(InstallKindLabel));
        OnPropertyChanged(nameof(InstallDirectoryPath));
        OnPropertyChanged(nameof(CanChangeInstallLocation));
        OnPropertyChanged(nameof(AreAutoTogglesEnabled));
        OnPropertyChanged(nameof(AutoCheckUpdates));
        OnPropertyChanged(nameof(AutoDownloadUpdates));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(DownloadProgress));
        OnPropertyChanged(nameof(IsChecking));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(IsMigrating));
        OnPropertyChanged(nameof(CanCheckUpdates));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanCancelDownload));
        OnPropertyChanged(nameof(CanApplyNow));
        OnPropertyChanged(nameof(CanScheduleExitUpdate));
        OnPropertyChanged(nameof(CanDeferUpdate));
        OnPropertyChanged(nameof(ShowReleasesPageButton));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _updateService.StateChanged -= OnServiceStateChanged;
    }
}
