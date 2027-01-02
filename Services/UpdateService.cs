using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using Microsoft.Win32;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using Velopack.Windows;
using WatchiM.Models;

namespace WatchiM.Services;

public enum UpdateInstallKind
{
    Development,
    UnmanagedZip,
    VelopackInstalled,
    VelopackPortable
}

public enum UpdateState
{
    Idle,
    UnsupportedEnvironment,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,
    ReadyToApply,
    ScheduledOnExit,
    Deferred,
    Migrating,
    Error
}

public sealed record InstallMigrationPlan(
    string SourceRootDir,
    string TargetRootDir,
    string LaunchExePath);

/// <summary>
/// Manages Velopack update discovery, background downloads, throttling, diagnostics, and deferred apply flows.
/// Production builds always use the canonical public GitHub Releases source without credentials.
/// </summary>
public sealed class UpdateService : IDisposable
{
    public const string RepositoryUrl = "https://github.com/hhgz039/Watchi-M";
    public const string ReleasesPageUrl = "https://github.com/hhgz039/Watchi-M/releases/latest";

    public static readonly TimeSpan DefaultAutoCheckDelay = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan AutoCheckThrottleInterval = TimeSpan.FromHours(24);
    private const long MaxLogFileBytes = 1024 * 1024;
    private static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromMinutes(5);

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly string _logFilePath;
    private readonly IVelopackLocator? _locator;
    private readonly UpdateManager? _updateManager;
    private readonly IUpdateSource _updateSource;
    private readonly bool _isUsingProductionGithubSource;
    private readonly UpdateInstallKind _installKind;
    private readonly string _currentVersionText;
    private readonly HashSet<string> _autoDownloadSuppressedVersions = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _autoCheckDelayCts;
    private CancellationTokenSource? _downloadCts;
    private UpdateInfo? _availableUpdate;
    private VelopackAsset? _downloadedAsset;
    private bool _autoCheckUpdates = true;
    private bool _autoDownloadUpdates = true;
    private DateTimeOffset? _lastUpdateCheckUtc;
    private DateTimeOffset? _lastUpdateFailureUtc;
    private UpdateState _state = UpdateState.Idle;
    private int _downloadProgress;
    private string _statusMessage = string.Empty;
    private bool _applyOnExit;
    private bool _disposed;

    public event EventHandler? StateChanged;
    public event EventHandler? PersistSettingsRequested;
    public event EventHandler? ApplyNowAndRestartRequested;
    public event EventHandler<InstallMigrationPlan>? MigrationRelaunchRequested;
    public event EventHandler<string>? NotificationRequested;

    public UpdateService(
        IUpdateSource? sourceOverride = null,
        IVelopackLocator? locatorOverride = null,
        Func<DateTimeOffset>? utcNowProvider = null,
        string? logFilePathOverride = null)
    {
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _logFilePath = string.IsNullOrWhiteSpace(logFilePathOverride)
            ? GetDefaultLogFilePath()
            : logFilePathOverride;

        _isUsingProductionGithubSource = sourceOverride == null;
        _updateSource = sourceOverride ?? CreateProductionSource();
        _locator = locatorOverride ?? (VelopackLocator.IsCurrentSet ? VelopackLocator.Current : null);

        try
        {
            _updateManager = new UpdateManager(_updateSource, options: null, locator: locatorOverride);
        }
        catch (Exception ex)
        {
            LogDiagnostic("UpdateManagerInit", ex);
            _updateManager = null;
        }

        _installKind = DetectInstallKind(_updateManager);
        _currentVersionText = ResolveCurrentVersionText(_updateManager);

        if (!CanSelfUpdate)
        {
            _state = UpdateState.UnsupportedEnvironment;
            _statusMessage = BuildUnsupportedMessage(_installKind);
        }
        else if (_updateManager?.UpdatePendingRestart is VelopackAsset pending)
        {
            // SetAutoApplyOnStartup(false) ensures a deferred update is never silently applied on restart.
            _downloadedAsset = pending;
            _state = UpdateState.Deferred;
            _statusMessage = LocalizationService.Instance.Format("StrUpd_Deferred", FormatVersion(pending.Version));
            LogInfo($"Detected pending downloaded update {FormatVersion(pending.Version)} (kept deferred).");
        }
        else
        {
            _state = UpdateState.Idle;
            _statusMessage = LocalizationService.Instance.GetString("StrUpd_NotChecked");
        }

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;

            _statusMessage = _state switch
            {
                UpdateState.UnsupportedEnvironment => BuildUnsupportedMessage(_installKind),
                UpdateState.Idle => LocalizationService.Instance.GetString("StrUpd_NotChecked"),
                UpdateState.Checking => LocalizationService.Instance.GetString("StrUpd_Checking"),
                UpdateState.UpToDate => LocalizationService.Instance.Format("StrUpd_UpToDate", _currentVersionText),
                UpdateState.UpdateAvailable when _availableUpdate != null => LocalizationService.Instance.Format("StrUpd_Available", FormatVersion(_availableUpdate.TargetFullRelease.Version)),
                UpdateState.Downloading when _availableUpdate != null => LocalizationService.Instance.Format("StrUpd_Downloading", FormatVersion(_availableUpdate.TargetFullRelease.Version), _downloadProgress),
                UpdateState.ReadyToApply when _downloadedAsset != null => LocalizationService.Instance.Format("StrUpd_DownloadedChoice", FormatVersion(_downloadedAsset.Version)),
                UpdateState.ScheduledOnExit when _downloadedAsset != null => LocalizationService.Instance.Format("StrUpd_PendingExit", FormatVersion(_downloadedAsset.Version)),
                UpdateState.Deferred when _downloadedAsset != null => LocalizationService.Instance.Format("StrUpd_Deferred", FormatVersion(_downloadedAsset.Version)),
                _ => _statusMessage
            };
        }
        RaiseStateChanged();
    }

    public static IUpdateSource CreateProductionSource()
        => new GithubSource(RepositoryUrl, accessToken: null, prerelease: false);

    public bool IsUsingProductionGithubSource => _isUsingProductionGithubSource;
    public IUpdateSource UpdateSource => _updateSource;
    public UpdateInstallKind InstallKind => _installKind;
    public bool CanSelfUpdate => _installKind is UpdateInstallKind.VelopackInstalled or UpdateInstallKind.VelopackPortable;
    public string CurrentVersionText => _currentVersionText;
    public string LogFilePath => _logFilePath;
    public string InstallDirectoryPath => CanSelfUpdate && ResolveRootAppDir() is string rootDir
        ? rootDir
        : TrimTrailingDirectorySeparators(AppContext.BaseDirectory);
    public bool CanChangeInstallLocation => CanSelfUpdate && ResolveRootAppDir() != null;

    public string InstallKindLabel => _installKind switch
    {
        UpdateInstallKind.VelopackInstalled => LocalizationService.Instance.GetString("StrUpd_KindInstalled"),
        UpdateInstallKind.VelopackPortable => LocalizationService.Instance.GetString("StrUpd_KindPortable"),
        UpdateInstallKind.UnmanagedZip => LocalizationService.Instance.GetString("StrUpd_KindZip"),
        _ => LocalizationService.Instance.GetString("StrUpd_KindDev")
    };

    public bool AutoCheckUpdates
    {
        get { lock (_stateLock) return _autoCheckUpdates; }
        set
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _autoCheckUpdates != value;
                _autoCheckUpdates = value;
            }
            if (changed)
            {
                if (!value)
                {
                    CancelScheduledAutoCheck();
                }
                RaiseStateChanged();
                PersistSettingsRequested?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool AutoDownloadUpdates
    {
        get { lock (_stateLock) return _autoDownloadUpdates; }
        set
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _autoDownloadUpdates != value;
                _autoDownloadUpdates = value;
            }
            if (changed)
            {
                RaiseStateChanged();
                PersistSettingsRequested?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public DateTimeOffset? LastUpdateCheckUtc
    {
        get { lock (_stateLock) return _lastUpdateCheckUtc; }
    }

    public DateTimeOffset? LastUpdateFailureUtc
    {
        get { lock (_stateLock) return _lastUpdateFailureUtc; }
    }

    public UpdateState State
    {
        get { lock (_stateLock) return _state; }
    }

    public int DownloadProgress
    {
        get { lock (_stateLock) return _downloadProgress; }
    }

    public string StatusMessage
    {
        get { lock (_stateLock) return _statusMessage; }
    }

    public string? AvailableVersionText
    {
        get
        {
            lock (_stateLock)
            {
                if (_downloadedAsset != null)
                    return FormatVersion(_downloadedAsset.Version);
                if (_availableUpdate?.TargetFullRelease != null)
                    return FormatVersion(_availableUpdate.TargetFullRelease.Version);
                return null;
            }
        }
    }

    public bool ShouldApplyOnExit
    {
        get { lock (_stateLock) return _applyOnExit && _downloadedAsset != null; }
    }

    public bool HasPendingApplyAsset
    {
        get { lock (_stateLock) return _downloadedAsset != null; }
    }

    public void InitializeFromSettings(AppSettings settings)
    {
        lock (_stateLock)
        {
            _autoCheckUpdates = settings.AutoCheckUpdates;
            _autoDownloadUpdates = settings.AutoDownloadUpdates;
            _lastUpdateCheckUtc = settings.LastUpdateCheckUtc;
            _lastUpdateFailureUtc = settings.LastUpdateFailureUtc;
        }
        RaiseStateChanged();
    }

    public void ExportSettings(AppSettings settings)
    {
        lock (_stateLock)
        {
            settings.AutoCheckUpdates = _autoCheckUpdates;
            settings.AutoDownloadUpdates = _autoDownloadUpdates;
            settings.LastUpdateCheckUtc = _lastUpdateCheckUtc;
            settings.LastUpdateFailureUtc = _lastUpdateFailureUtc;
        }
    }

    public bool ShouldRunAutoCheck(DateTimeOffset nowUtc)
    {
        if (!CanSelfUpdate)
            return false;

        bool enabled;
        DateTimeOffset? lastCheck;
        DateTimeOffset? lastFailure;
        lock (_stateLock)
        {
            if (_disposed || _downloadedAsset != null)
                return false;

            enabled = _autoCheckUpdates;
            lastCheck = _lastUpdateCheckUtc;
            lastFailure = _lastUpdateFailureUtc;
        }

        if (!enabled)
            return false;

        DateTimeOffset? latestAttempt = GetLatestTimestamp(lastCheck, lastFailure);
        if (!latestAttempt.HasValue)
            return true;

        if (latestAttempt.Value > nowUtc + ClockSkewTolerance)
            return true;

        return (nowUtc - latestAttempt.Value) >= AutoCheckThrottleInterval;
    }

    public void ScheduleAutoCheck(TimeSpan? delay = null)
    {
        if (!CanSelfUpdate)
            return;

        if (!ShouldRunAutoCheck(_utcNow()))
            return;

        CancellationTokenSource cts;
        lock (_stateLock)
        {
            if (_disposed)
                return;

            CancelScheduledAutoCheckLocked();
            cts = new CancellationTokenSource();
            _autoCheckDelayCts = cts;
        }

        TimeSpan effectiveDelay = delay ?? DefaultAutoCheckDelay;
        _ = Task.Run(async () =>
        {
            try
            {
                if (effectiveDelay > TimeSpan.Zero)
                {
                    await Task.Delay(effectiveDelay, cts.Token).ConfigureAwait(false);
                }

                if (cts.IsCancellationRequested || _disposed)
                    return;

                await CheckForUpdatesAsync(isManual: false, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogDiagnostic("ScheduleAutoCheck", ex);
            }
        });
    }

    public async Task CheckForUpdatesAsync(bool isManual, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return;

        if (!CanSelfUpdate || _updateManager == null)
        {
            SetState(UpdateState.UnsupportedEnvironment, BuildUnsupportedMessage(_installKind), progress: 0);
            LogInfo($"Skipped {(isManual ? "manual" : "auto")} update check: install kind is {_installKind}.");
            return;
        }

        DateTimeOffset now = _utcNow();
        if (!isManual && !ShouldRunAutoCheck(now))
        {
            return;
        }

        try
        {
            if (!await _opLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        UpdateInfo? updateToAutoDownload = null;
        bool shouldTriggerAutoDownload = false;
        try
        {
            // Persist attempt timestamp up front so crashes/network hangs still honor the 24h throttle.
            RecordCheckAttemptTimestamp(now);
            SetState(UpdateState.Checking, LocalizationService.Instance.GetString("StrUpd_Checking"), progress: 0);

            LogInfo($"Checking updates ({(isManual ? "manual" : "auto")}, kind={_installKind}, source={DescribeSource()}).");
            UpdateInfo? found = await _updateManager.CheckForUpdatesAsync().ConfigureAwait(false);

            if (found == null)
            {
                VelopackAsset? pending;
                lock (_stateLock)
                {
                    _availableUpdate = null;
                    pending = _downloadedAsset;
                }

                if (pending != null)
                {
                    SetState(
                        _applyOnExit ? UpdateState.ScheduledOnExit : UpdateState.Deferred,
                        _applyOnExit
                            ? LocalizationService.Instance.Format("StrUpd_PendingExit", FormatVersion(pending.Version))
                            : LocalizationService.Instance.Format("StrUpd_PendingChoice", FormatVersion(pending.Version)),
                        progress: 100);
                }
                else
                {
                    SetState(UpdateState.UpToDate, LocalizationService.Instance.Format("StrUpd_UpToDate", _currentVersionText), progress: 0);
                }

                LogInfo("Check completed: already up to date.");
                return;
            }

            string versionText = FormatVersion(found.TargetFullRelease.Version);
            bool alreadyDownloaded;
            bool autoDownload;
            bool suppressed;
            lock (_stateLock)
            {
                _availableUpdate = found;
                alreadyDownloaded = _downloadedAsset != null &&
                                    _downloadedAsset.Version == found.TargetFullRelease.Version;
                autoDownload = _autoDownloadUpdates;
                suppressed = !isManual && _autoDownloadSuppressedVersions.Contains(versionText);
            }

            if (alreadyDownloaded)
            {
                UpdateState keepState;
                string keepMsg;
                lock (_stateLock)
                {
                    keepState = _applyOnExit ? UpdateState.ScheduledOnExit : UpdateState.ReadyToApply;
                    keepMsg = _applyOnExit
                        ? LocalizationService.Instance.Format("StrUpd_PendingExit", versionText)
                        : LocalizationService.Instance.Format("StrUpd_DownloadedChoice", versionText);
                }
                SetState(keepState, keepMsg, progress: 100);
                return;
            }

            SetState(UpdateState.UpdateAvailable, LocalizationService.Instance.Format("StrUpd_Available", versionText), progress: 0);
            LogInfo($"Update available: {versionText} (autoDownload={autoDownload}, suppressed={suppressed}).");

            if (!isManual && (!autoDownload || suppressed))
            {
                NotificationRequested?.Invoke(this, LocalizationService.Instance.Format("StrUpd_AvailableNotify", versionText));
            }
            else if (autoDownload && !suppressed)
            {
                updateToAutoDownload = found;
                shouldTriggerAutoDownload = true;
            }
        }
        catch (OperationCanceledException)
        {
            LogInfo("Update check cancelled.");
        }
        catch (Exception ex)
        {
            DateTimeOffset failTime = _utcNow();
            RecordFailureTimestamp(failTime);
            LogDiagnostic(isManual ? "ManualCheckFailed" : "AutoCheckFailed", ex);

            if (isManual)
            {
                SetState(UpdateState.Error, LocalizationService.Instance.Format("StrUpd_CheckFailed", FormatShortError(ex)), progress: 0);
            }
            else
            {
                // Auto-check failures stay silent (no popup) and preserve current idle/deferred UI cleanly.
                lock (_stateLock)
                {
                    if (_downloadedAsset != null)
                    {
                        _state = _applyOnExit ? UpdateState.ScheduledOnExit : UpdateState.Deferred;
                    }
                    else
                    {
                        _state = UpdateState.Idle;
                        _statusMessage = LocalizationService.Instance.GetString("StrUpd_LastAutoFailed");
                    }
                }
                RaiseStateChanged();
            }
        }
        finally
        {
            try { _opLock.Release(); } catch (ObjectDisposedException) { }
        }

        if (shouldTriggerAutoDownload && updateToAutoDownload != null && !_disposed && !cancellationToken.IsCancellationRequested)
        {
            await DownloadUpdateInternalAsync(updateToAutoDownload, isManual: isManual, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DownloadAvailableUpdateAsync(CancellationToken cancellationToken = default)
    {
        UpdateInfo? target;
        lock (_stateLock)
        {
            target = _availableUpdate;
        }

        if (target == null)
            return;

        await DownloadUpdateInternalAsync(target, isManual: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task DownloadUpdateInternalAsync(UpdateInfo updateInfo, bool isManual, CancellationToken externalToken)
    {
        if (_disposed || !CanSelfUpdate || _updateManager == null)
            return;

        try
        {
            if (!await _opLock.WaitAsync(0, externalToken).ConfigureAwait(false))
                return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        CancellationTokenSource? linkedCts = null;
        string versionText = FormatVersion(updateInfo.TargetFullRelease.Version);
        int lastReportedProgress = -1;

        try
        {
            CancellationTokenSource downloadCts;
            lock (_stateLock)
            {
                if (_disposed)
                    return;

                _downloadCts?.Dispose();
                downloadCts = new CancellationTokenSource();
                _downloadCts = downloadCts;
                _autoDownloadSuppressedVersions.Remove(versionText);
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(downloadCts.Token, externalToken);
            SetState(UpdateState.Downloading, LocalizationService.Instance.Format("StrUpd_Downloading", versionText, 0), progress: 0);
            LogInfo($"Starting download for {versionText}.");

            await _updateManager.DownloadUpdatesAsync(
                updateInfo,
                progress =>
                {
                    int clamped = Math.Clamp(progress, 0, 100);
                    if (clamped == lastReportedProgress)
                        return;

                    lastReportedProgress = clamped;
                    SetState(UpdateState.Downloading, LocalizationService.Instance.Format("StrUpd_Downloading", versionText, clamped), clamped);
                },
                linkedCts.Token).ConfigureAwait(false);

            lock (_stateLock)
            {
                _downloadedAsset = updateInfo.TargetFullRelease;
                _applyOnExit = false;
            }

            SetState(
                UpdateState.ReadyToApply,
                LocalizationService.Instance.Format("StrUpd_DownloadDone", versionText),
                progress: 100);
            LogInfo($"Download completed for {versionText}.");
            NotificationRequested?.Invoke(this, LocalizationService.Instance.Format("StrUpd_DownloadDoneNotify", versionText));
        }
        catch (OperationCanceledException)
        {
            lock (_stateLock)
            {
                _autoDownloadSuppressedVersions.Add(versionText);
            }
            SetState(UpdateState.UpdateAvailable, LocalizationService.Instance.Format("StrUpd_DownloadCancelled", versionText), progress: 0);
            LogInfo($"Download cancelled for {versionText}.");
        }
        catch (Exception ex)
        {
            RecordFailureTimestamp(_utcNow());
            LogDiagnostic(isManual ? "ManualDownloadFailed" : "AutoDownloadFailed", ex);

            if (isManual)
            {
                SetState(UpdateState.Error, LocalizationService.Instance.Format("StrUpd_DownloadFailed", FormatShortError(ex)), progress: 0);
            }
            else
            {
                SetState(UpdateState.UpdateAvailable, LocalizationService.Instance.Format("StrUpd_AutoDownloadFailed", versionText), progress: 0);
            }
        }
        finally
        {
            linkedCts?.Dispose();
            lock (_stateLock)
            {
                _downloadCts?.Dispose();
                _downloadCts = null;
            }
            try { _opLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void CancelDownload()
    {
        lock (_stateLock)
        {
            try { _downloadCts?.Cancel(); } catch { }
        }
    }

    public void RequestApplyNowAndRestart()
    {
        if (!HasPendingApplyAsset || !CanSelfUpdate)
            return;

        LogInfo($"User requested immediate restart to apply update {AvailableVersionText}.");
        ApplyNowAndRestartRequested?.Invoke(this, EventArgs.Empty);
    }

    public void MarkApplyOnExit()
    {
        string? versionText;
        lock (_stateLock)
        {
            if (_downloadedAsset == null || !CanSelfUpdate)
                return;

            _applyOnExit = true;
            versionText = FormatVersion(_downloadedAsset.Version);
        }

        SetState(
            UpdateState.ScheduledOnExit,
            LocalizationService.Instance.Format("StrUpd_ExitApplySet", versionText),
            progress: 100);
        LogInfo($"User scheduled update {versionText} to apply on exit.");
    }

    public void DeferUpdate()
    {
        string? versionText;
        lock (_stateLock)
        {
            if (_downloadedAsset == null)
                return;

            _applyOnExit = false;
            versionText = FormatVersion(_downloadedAsset.Version);
            _autoDownloadSuppressedVersions.Add(versionText);
        }

        SetState(
            UpdateState.Deferred,
            LocalizationService.Instance.Format("StrUpd_LaterSet", versionText),
            progress: 100);
        LogInfo($"User deferred update {versionText}.");
    }

    /// <summary>
    /// Starts Velopack's exit-watcher updater before app cleanup finishes.
    /// Must NOT be called from OnExit after disposal has already completed.
    /// </summary>
    public bool TryStartWaitExitThenApplyOnExit(bool restart = false)
    {
        VelopackAsset? asset;
        lock (_stateLock)
        {
            if (!_applyOnExit || _downloadedAsset == null || _updateManager == null || !CanSelfUpdate)
                return false;

            asset = _downloadedAsset;
            _applyOnExit = false;
        }

        try
        {
            LogInfo($"Launching WaitExitThenApplyUpdates for {FormatVersion(asset.Version)} (restart={restart}).");
            _updateManager.WaitExitThenApplyUpdates(asset, silent: false, restart: restart);
            return true;
        }
        catch (Exception ex)
        {
            LogDiagnostic("WaitExitThenApplyUpdates", ex);
            return false;
        }
    }

    /// <summary>
    /// Applies the downloaded update and restarts immediately.
    /// Caller must flush settings, dispose audio, and release the single-instance mutex first.
    /// </summary>
    public bool ApplyUpdatesAndRestartNow()
    {
        VelopackAsset? asset;
        lock (_stateLock)
        {
            if (_downloadedAsset == null || _updateManager == null || !CanSelfUpdate)
                return false;

            asset = _downloadedAsset;
            _applyOnExit = false;
        }

        try
        {
            LogInfo($"Applying update {FormatVersion(asset.Version)} and restarting immediately.");
            _updateManager.ApplyUpdatesAndRestart(asset);
            return true;
        }
        catch (Exception ex)
        {
            LogDiagnostic("ApplyUpdatesAndRestart", ex);
            return false;
        }
    }

    public void OpenReleasesPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = ReleasesPageUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            LogDiagnostic("OpenReleasesPage", ex);
            SetState(State, LocalizationService.Instance.Format("StrUpd_OpenBrowserFailed", ReleasesPageUrl), DownloadProgress);
        }
    }

    public void OpenInstallDirectory()
    {
        string dir = InstallDirectoryPath;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            LogDiagnostic("OpenInstallDirectory", ex);
        }
    }

    public static bool TryResolveMigrationTarget(
        string? selectedFolder,
        string? currentRootDir,
        out string targetDir,
        out string errorMessage)
    {
        targetDir = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(selectedFolder))
        {
            errorMessage = LocalizationService.Instance.GetString("StrUpd_MigPickValid");
            return false;
        }

        if (string.IsNullOrWhiteSpace(currentRootDir))
        {
            errorMessage = LocalizationService.Instance.GetString("StrUpd_MigUnsupported");
            return false;
        }

        string currentFull;
        string selectedFull;
        try
        {
            currentFull = TrimTrailingDirectorySeparators(Path.GetFullPath(currentRootDir));
            selectedFull = TrimTrailingDirectorySeparators(Path.GetFullPath(selectedFolder.Trim()));
        }
        catch (Exception ex)
        {
            errorMessage = LocalizationService.Instance.Format("StrUpd_MigInvalidPath", ex.Message);
            return false;
        }

        string leaf = Path.GetFileName(selectedFull);
        bool appendAppFolder =
            !string.Equals(leaf, "WatchiM", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(leaf, "Watchi M", StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(selectedFull) &&
            HasAnyFileSystemEntries(selectedFull);

        targetDir = TrimTrailingDirectorySeparators(
            appendAppFolder ? Path.Combine(selectedFull, "WatchiM") : selectedFull);

        if (string.Equals(targetDir, currentFull, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = LocalizationService.Instance.GetString("StrUpd_MigSameDir");
            return false;
        }

        if (IsSubPathOf(targetDir, currentFull) || IsSubPathOf(currentFull, targetDir))
        {
            errorMessage = LocalizationService.Instance.GetString("StrUpd_MigNested");
            return false;
        }

        if (Directory.Exists(targetDir) && HasAnyFileSystemEntries(targetDir))
        {
            errorMessage = LocalizationService.Instance.GetString("StrUpd_MigNonEmpty");
            return false;
        }

        bool createdProbeDir = false;
        try
        {
            if (!Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
                createdProbeDir = true;
            }

            string probe = Path.Combine(targetDir, $".watchim_write_probe_{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = LocalizationService.Instance.Format("StrUpd_MigNotWritable", FormatShortError(ex));
            return false;
        }
        finally
        {
            if (createdProbeDir)
            {
                try
                {
                    if (Directory.Exists(targetDir) && !HasAnyFileSystemEntries(targetDir))
                    {
                        Directory.Delete(targetDir, recursive: false);
                    }
                }
                catch
                {
                }
            }
        }
    }

    public async Task<(bool Success, string Message)> MigrateInstallLocationAsync(
        string selectedOrResolvedFolder,
        IReadOnlyList<string>? shortcutDirsOverride = null,
        string? uninstallRegSubKeyOverride = null,
        bool launchHelperProcess = true,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || !CanChangeInstallLocation || ResolveRootAppDir() is not string sourceRoot)
        {
            return (false, LocalizationService.Instance.GetString("StrUpd_MigOnlyVpk"));
        }

        if (!TryResolveMigrationTarget(selectedOrResolvedFolder, sourceRoot, out string targetRoot, out string validationError))
        {
            return (false, validationError);
        }

        try
        {
            if (!await _opLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return (false, LocalizationService.Instance.GetString("StrUpd_MigBusy"));
            }
        }
        catch (ObjectDisposedException)
        {
            return (false, LocalizationService.Instance.GetString("StrUpd_MigClosed"));
        }

        UpdateState prevState;
        string prevMessage;
        int prevProgress;
        lock (_stateLock)
        {
            prevState = _state;
            prevMessage = _statusMessage;
            prevProgress = _downloadProgress;
        }

        bool targetCreatedFresh = !Directory.Exists(targetRoot);
        try
        {
            SetState(UpdateState.Migrating, LocalizationService.Instance.Format("StrUpd_MigCopying", targetRoot), progress: 0);
            LogInfo($"Starting install location migration: '{sourceRoot}' -> '{targetRoot}' (kind={_installKind}).");

            await Task.Run(() => CopyInstallDirectoryTree(sourceRoot, targetRoot, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            string newUpdateExe = Path.Combine(targetRoot, "Update.exe");
            string newCurrentExe = Path.Combine(targetRoot, "current", "Watchi M.exe");
            if (!File.Exists(newUpdateExe) || !File.Exists(newCurrentExe))
            {
                throw new InvalidOperationException(LocalizationService.Instance.GetString("StrUpd_MigMissingFiles"));
            }

            if (_installKind == UpdateInstallKind.VelopackInstalled)
            {
                string appId = !string.IsNullOrWhiteSpace(_updateManager?.AppId) ? _updateManager.AppId : "WatchiM";
                string regSubKey = string.IsNullOrWhiteSpace(uninstallRegSubKeyOverride)
                    ? $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{appId}"
                    : uninstallRegSubKeyOverride;
                UpdateUninstallRegistryPaths(regSubKey, sourceRoot, targetRoot);

                IReadOnlyList<string> shortcutDirs = shortcutDirsOverride ?? GetDefaultShortcutSearchDirs();
                UpdateShortcutsTargetPaths(shortcutDirs, sourceRoot, targetRoot);
            }

            string stubExe = Path.Combine(targetRoot, "Watchi M.exe");
            string launchExe = File.Exists(stubExe) ? stubExe : newCurrentExe;
            var plan = new InstallMigrationPlan(sourceRoot, targetRoot, launchExe);

            SetState(UpdateState.Migrating, LocalizationService.Instance.GetString("StrUpd_MigRestarting"), progress: 100);
            LogInfo($"Migration copy and metadata update succeeded; relaunching '{launchExe}'.");

            if (launchHelperProcess)
            {
                MigrationRelaunchRequested?.Invoke(this, plan);
            }

            return (true, LocalizationService.Instance.Format("StrUpd_MigDone", targetRoot));
        }
        catch (OperationCanceledException)
        {
            CleanupFailedMigrationTarget(targetRoot, targetCreatedFresh);
            SetState(prevState, prevMessage, prevProgress);
            return (false, LocalizationService.Instance.GetString("StrUpd_MigCancelled"));
        }
        catch (Exception ex)
        {
            CleanupFailedMigrationTarget(targetRoot, targetCreatedFresh);
            LogDiagnostic("MigrateInstallLocation", ex);
            SetState(prevState, LocalizationService.Instance.Format("StrUpd_MigFailedFmt", FormatShortError(ex)), prevProgress);
            return (false, LocalizationService.Instance.Format("StrUpd_MigFailedDetail", FormatShortError(ex)));
        }
        finally
        {
            try { _opLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public static bool SpawnPostExitMigrationScript(InstallMigrationPlan plan)
    {
        try
        {
            string scriptPath = Path.Combine(Path.GetTempPath(), $"watchim_migrate_{Guid.NewGuid():N}.cmd");
            int currentPid = Environment.ProcessId;
            string script =
                "@echo off\r\n" +
                "chcp 65001 >nul\r\n" +
                $"set \"WAIT_PID={currentPid}\"\r\n" +
                "for /L %%i in (1,1,20) do (\r\n" +
                "    tasklist /FI \"PID eq %WAIT_PID%\" 2>nul | find \"%WAIT_PID%\" >nul || goto :after_exit\r\n" +
                "    timeout /t 1 /nobreak >nul\r\n" +
                ")\r\n" +
                ":after_exit\r\n" +
                $"start \"\" \"{plan.LaunchExePath}\"\r\n" +
                "for /L %%i in (1,1,5) do (\r\n" +
                $"    if not exist \"{plan.SourceRootDir}\" goto :cleanup_done\r\n" +
                $"    rmdir /s /q \"{plan.SourceRootDir}\" >nul 2>nul\r\n" +
                "    timeout /t 1 /nobreak >nul\r\n" +
                ")\r\n" +
                ":cleanup_done\r\n" +
                "del \"%~f0\" >nul 2>nul\r\n";

            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            });
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[UpdateService] SpawnPostExitMigrationScript failed: {ex.Message}");
            return false;
        }
    }

    private string? ResolveRootAppDir()
    {
        if (!string.IsNullOrWhiteSpace(_locator?.RootAppDir))
            return TrimTrailingDirectorySeparators(Path.GetFullPath(_locator.RootAppDir));

        try
        {
            string baseDir = TrimTrailingDirectorySeparators(Path.GetFullPath(AppContext.BaseDirectory));
            string? parent = Directory.GetParent(baseDir)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent) && File.Exists(Path.Combine(parent, "Update.exe")))
                return TrimTrailingDirectorySeparators(parent);
        }
        catch
        {
        }

        return null;
    }

    private void CopyInstallDirectoryTree(string sourceDir, string targetDir, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDir);

        foreach (string file in Directory.GetFiles(sourceDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = Path.GetFileName(file);
            if (string.Equals(name, ".velopack_lock", StringComparison.OrdinalIgnoreCase))
                continue;

            string destFile = Path.Combine(targetDir, name);
            try
            {
                File.Copy(file, destFile, overwrite: true);
            }
            catch (IOException ex) when (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            {
                LogInfo($"Skipped locked log file during migration ({name}): {ex.Message}");
            }
        }

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = Path.GetFileName(subDir);
            if (string.Equals(name, "VelopackTemp", StringComparison.OrdinalIgnoreCase))
                continue;

            CopyInstallDirectoryTree(subDir, Path.Combine(targetDir, name), cancellationToken);
        }
    }

    private void CleanupFailedMigrationTarget(string targetRoot, bool targetCreatedFresh)
    {
        try
        {
            if (targetCreatedFresh && Directory.Exists(targetRoot))
            {
                Directory.Delete(targetRoot, recursive: true);
            }
        }
        catch (Exception ex)
        {
            LogDiagnostic("CleanupFailedMigrationTarget", ex);
        }
    }

    private void UpdateUninstallRegistryPaths(string regSubKey, string oldRoot, string newRoot)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(regSubKey, writable: true);
            if (key == null)
                return;

            foreach (string valueName in new[] { "InstallLocation", "DisplayIcon", "UninstallString", "QuietUninstallString" })
            {
                if (key.GetValue(valueName) is not string currentVal || string.IsNullOrWhiteSpace(currentVal))
                    continue;

                string updated = ReplacePathPrefixOrdinalIgnoreCase(currentVal, oldRoot, newRoot);
                if (!string.Equals(updated, currentVal, StringComparison.Ordinal))
                {
                    key.SetValue(valueName, updated, RegistryValueKind.String);
                }
            }
        }
        catch (Exception ex)
        {
            LogDiagnostic("UpdateUninstallRegistryPaths", ex);
        }
    }

    private void UpdateShortcutsTargetPaths(IReadOnlyList<string> searchDirs, string oldRoot, string newRoot)
    {
        foreach (string root in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            IEnumerable<string> links;
            try
            {
                links = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                LogDiagnostic("EnumerateShortcuts", ex);
                continue;
            }

            foreach (string lnk in links)
            {
                try
                {
                    using var shortcut = new ShellLink(lnk);
                    bool changed = false;

                    if (IsSameOrSubPathOf(shortcut.Target, oldRoot))
                    {
                        shortcut.Target = ReplacePathPrefixOrdinalIgnoreCase(shortcut.Target, oldRoot, newRoot);
                        changed = true;
                    }
                    if (IsSameOrSubPathOf(shortcut.WorkingDirectory, oldRoot))
                    {
                        shortcut.WorkingDirectory = ReplacePathPrefixOrdinalIgnoreCase(shortcut.WorkingDirectory, oldRoot, newRoot);
                        changed = true;
                    }
                    if (IsSameOrSubPathOf(shortcut.IconPath, oldRoot))
                    {
                        shortcut.IconPath = ReplacePathPrefixOrdinalIgnoreCase(shortcut.IconPath, oldRoot, newRoot);
                        changed = true;
                    }

                    if (changed)
                    {
                        shortcut.Save();
                    }
                }
                catch (Exception ex)
                {
                    LogDiagnostic($"UpdateShortcut:{Path.GetFileName(lnk)}", ex);
                }
            }
        }
    }

    private static IReadOnlyList<string> GetDefaultShortcutSearchDirs()
    {
        var dirs = new List<string>(2);
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop)) dirs.Add(desktop);
        }
        catch { }

        try
        {
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (!string.IsNullOrWhiteSpace(programs)) dirs.Add(programs);
        }
        catch { }

        return dirs;
    }

    private static string ReplacePathPrefixOrdinalIgnoreCase(string input, string oldRoot, string newRoot)
    {
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(oldRoot))
            return input;

        return input.Replace(oldRoot, newRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasAnyFileSystemEntries(string path)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSubPathOf(string candidate, string parent)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(parent))
            return false;

        string trimmedParent = TrimTrailingDirectorySeparators(parent);
        string normalizedParent = trimmedParent.EndsWith(Path.DirectorySeparatorChar)
            ? trimmedParent
            : trimmedParent + Path.DirectorySeparatorChar;
        string normalizedCandidate = TrimTrailingDirectorySeparators(candidate);
        return normalizedCandidate.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrSubPathOf(string? candidate, string parent)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(parent))
            return false;

        string normalizedCandidate = TrimTrailingDirectorySeparators(candidate.Trim());
        string normalizedParent = TrimTrailingDirectorySeparators(parent.Trim());
        return string.Equals(normalizedCandidate, normalizedParent, StringComparison.OrdinalIgnoreCase) ||
               IsSubPathOf(normalizedCandidate, normalizedParent);
    }

    private static string TrimTrailingDirectorySeparators(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + Path.DirectorySeparatorChar;
        return string.IsNullOrEmpty(trimmed) ? path : trimmed;
    }

    private void RecordCheckAttemptTimestamp(DateTimeOffset timestampUtc)
    {
        lock (_stateLock)
        {
            _lastUpdateCheckUtc = timestampUtc;
        }
        PersistSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RecordFailureTimestamp(DateTimeOffset timestampUtc)
    {
        lock (_stateLock)
        {
            _lastUpdateFailureUtc = timestampUtc;
        }
        PersistSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SetState(UpdateState state, string message, int progress)
    {
        lock (_stateLock)
        {
            _state = state;
            _statusMessage = message;
            _downloadProgress = Math.Clamp(progress, 0, 100);
        }
        RaiseStateChanged();
    }

    private void RaiseStateChanged()
    {
        if (!_disposed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CancelScheduledAutoCheck()
    {
        lock (_stateLock)
        {
            CancelScheduledAutoCheckLocked();
        }
    }

    private void CancelScheduledAutoCheckLocked()
    {
        try { _autoCheckDelayCts?.Cancel(); } catch { }
        try { _autoCheckDelayCts?.Dispose(); } catch { }
        _autoCheckDelayCts = null;
    }

    private static DateTimeOffset? GetLatestTimestamp(DateTimeOffset? a, DateTimeOffset? b)
    {
        if (!a.HasValue) return b;
        if (!b.HasValue) return a;
        return a.Value >= b.Value ? a : b;
    }

    private string DescribeSource()
    {
        if (_updateSource is GithubSource gh)
            return $"GitHub({gh.RepoUri}, prerelease={gh.Prerelease}, auth={(_isUsingProductionGithubSource ? "none" : "custom")})";
        return _updateSource.GetType().Name;
    }

    private static UpdateInstallKind DetectInstallKind(UpdateManager? manager)
    {
        if (manager != null && manager.IsInstalled)
        {
            return manager.IsPortable
                ? UpdateInstallKind.VelopackPortable
                : UpdateInstallKind.VelopackInstalled;
        }

        if (IsLikelyDevelopmentBuild())
            return UpdateInstallKind.Development;

        return UpdateInstallKind.UnmanagedZip;
    }

    private static bool IsLikelyDevelopmentBuild()
    {
        if (Debugger.IsAttached)
            return true;

        string baseDir = AppContext.BaseDirectory;
        if (baseDir.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) ||
            baseDir.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 4 && dir != null; depth++)
            {
                if (dir.EnumerateFiles("*.csproj").Any())
                    return true;
                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return false;
    }

    private static string ResolveCurrentVersionText(UpdateManager? manager)
    {
        if (manager?.IsInstalled == true && manager.CurrentVersion != null)
        {
            return FormatVersion(manager.CurrentVersion);
        }

        var assembly = typeof(UpdateService).Assembly;
        string? infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            int plusIdx = infoVersion.IndexOf('+');
            string clean = plusIdx > 0 ? infoVersion[..plusIdx] : infoVersion;
            return clean.StartsWith('v') || clean.StartsWith('V') ? clean : $"v{clean}";
        }

        Version? asmVer = assembly.GetName().Version;
        if (asmVer != null)
            return $"v{asmVer.Major}.{asmVer.Minor}.{asmVer.Build}";

        return "v1.2.0";
    }

    private static string FormatVersion(SemanticVersion version)
        => $"v{version.ToNormalizedString()}";

    private static string BuildUnsupportedMessage(UpdateInstallKind kind)
        => kind == UpdateInstallKind.Development
            ? LocalizationService.Instance.GetString("StrUpd_DevSkip")
            : LocalizationService.Instance.GetString("StrUpd_ZipSkip");

    private static string FormatShortError(Exception ex)
    {
        string msg = ex.Message.Trim();
        if (string.IsNullOrEmpty(msg))
            return ex.GetType().Name;
        return msg.Length > 90 ? msg[..90] + "..." : msg;
    }

    private static string GetDefaultLogFilePath()
    {
        string localAppData = string.Empty;
        try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } catch { }
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();

        return Path.Combine(localAppData, "WatchiM", "update.log");
    }

    private void LogInfo(string message)
        => WriteLogLine("INFO", message);

    private void LogDiagnostic(string source, Exception ex)
        => WriteLogLine($"ERROR:{source}", $"{ex.GetType().FullName}: {ex.Message}\r\n{ex.StackTrace}");

    private void WriteLogLine(string level, string message)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length > MaxLogFileBytes)
            {
                string rotated = _logFilePath + ".old";
                File.Move(_logFilePath, rotated, overwrite: true);
            }

            string entry = $"[{_utcNow():yyyy-MM-dd HH:mm:ss}Z] [{level}] {message}{Environment.NewLine}";
            File.AppendAllText(_logFilePath, entry);
        }
        catch
        {
            Trace.WriteLine($"[UpdateService:{level}] {message}");
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            CancelScheduledAutoCheckLocked();
            try { _downloadCts?.Cancel(); } catch { }
            try { _downloadCts?.Dispose(); } catch { }
            _downloadCts = null;
        }

        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _opLock.Dispose();
    }
}
