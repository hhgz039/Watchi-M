using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WatchiM.Audio;
using WatchiM.Models;
using WatchiM.Services;
using WatchiM.ViewModels;
using WatchiM.Views;
using Application = System.Windows.Application;

namespace WatchiM;

/// <summary>
/// Application composition root, single-instance IPC, crash logging, lifecycle, and persistence coordinator.
/// </summary>
public partial class App : Application
{
    private AudioEngine? _audioEngine;
    private SettingsService? _settingsService;
    private MusicLibraryService? _musicLibraryService;
    private TrayIconService? _trayIconService;
    private UpdateService? _updateService;
    private MainViewModel? _mainViewModel;
    private PanelViewModel? _panelViewModel;
    private LibraryViewModel? _libraryViewModel;
    private MainWindow? _mainWindow;
    private PanelWindow? _panelWindow;
    private OnboardingGuideService? _onboardingGuideService;
    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _pipeServerCts;
    private bool _ownsSingleInstanceMutex;
    private bool _isShuttingDown;
    private bool _hasDisposed;

    private static string GetUserScopeToken()
    {
        string raw = $"{Environment.UserDomainName}_{Environment.UserName}";
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        }
        return sb.ToString();
    }

    private static string SingleInstanceMutexName => $"Local\\WatchiM_SingleInstance_{GetUserScopeToken()}";
    private static string SingleInstancePipeName => $"WatchiM_Pipe_{GetUserScopeToken()}";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
            _ownsSingleInstanceMutex = createdNew;
            if (!createdNew)
            {
                TryForwardArgsToPrimaryInstance(e.Args);
                _isShuttingDown = true;
                _hasDisposed = true;
                Shutdown();
                return;
            }
        }
        catch (Exception ex)
        {
            LogDiagnostic("SingleInstanceMutexInit", ex);
        }

        GCSettings.LatencyMode = GCLatencyMode.Interactive;

        // Enable legacy Windows codepages (GBK / GB2312 / GB18030) for .lrc lyric files.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        _settingsService = new SettingsService();
        AppSettings settings = _settingsService.Load();
        LocalizationService.Instance.SetLanguage(settings.Language, notifyIfUnchanged: true);

        _updateService = new UpdateService();
        _updateService.InitializeFromSettings(settings);

        // Configure shader/GPU acceleration mode BEFORE constructing any WPF Window so ProcessRenderMode takes immediate effect.
        ShaderAccelerationService.Instance.Configure(settings.IsShaderAccelerationEnabled, settings.PerformanceMode);

        // Warm heavy 3D model mesh/texture decoding across ThreadPool cores early if ChibiModel is active.
        if (settings.VinylDisplayMode == VinylDisplayMode.ChibiModel)
        {
            _ = ChibiModelMeshHelper.PrewarmModelAsync(settings.PlayerModelKind);
        }

        var metadataService = new MetadataService();
        var lrcParserService = new LrcParserService(metadataService);
        var fileDialogService = new FileDialogService();
        var playlistService = new PlaylistService(metadataService);
        var themeService = new ThemeService();
        _musicLibraryService = new MusicLibraryService(metadataService);

        _audioEngine = new AudioEngine();
        _trayIconService = new TrayIconService();

        _mainViewModel = new MainViewModel(
            _audioEngine,
            playlistService,
            metadataService,
            lrcParserService,
            fileDialogService,
            _trayIconService,
            themeService);

        _panelViewModel = new PanelViewModel(
            _audioEngine,
            playlistService,
            _mainViewModel,
            fileDialogService,
            _updateService,
            _musicLibraryService);

        _libraryViewModel = new LibraryViewModel(
            _musicLibraryService,
            fileDialogService,
            playlistService,
            _mainViewModel,
            _panelViewModel);

        _mainViewModel.InitializeFromSettings(settings);
        _panelViewModel.InitializeFromSettings(settings);
        _libraryViewModel.Initialize();

        _mainWindow = new MainWindow(_mainViewModel, _libraryViewModel, themeService);
        double initialW = 796 * _mainViewModel.PlayerScale;
        double initialH = 316 * _mainViewModel.PlayerScale;
        (double left, double top) = _mainViewModel.GetPreferredWindowPosition(
            forLibrary: false,
            initialW,
            initialH);
        _mainWindow.Left = left;
        _mainWindow.Top = top;
        _mainWindow.InitializeSavedPosition(left, top);

        _panelWindow = new PanelWindow(_panelViewModel, _mainViewModel, themeService);
        _onboardingGuideService = new OnboardingGuideService(
            _mainWindow,
            _panelWindow,
            _mainViewModel,
            _libraryViewModel,
            _panelViewModel,
            themeService,
            SaveSettingsSnapshot);

        WireEvents();
        StartSingleInstancePipeServer();

        MainWindow = _mainWindow;
        _mainWindow.Show();
        Trace.WriteLine($"[App] Startup {DwmGlassHelper.GetRenderTierDiagnostic(_mainWindow)}");

        if (!string.IsNullOrWhiteSpace(_settingsService.LastLoadWarning))
        {
            _mainViewModel.ShowTransientNotification(LocalizationService.Instance.GetString(_settingsService.LastLoadWarning));
        }

        if (e.Args.Length > 0)
        {
            _mainViewModel.ImportAndPlayPaths(e.Args, autoPlay: true);
        }

        // Delayed non-blocking auto-check; skipped for dev/unmanaged ZIP or within 24h throttle window.
        _updateService.ScheduleAutoCheck();

        if (!_mainViewModel.HasCompletedOnboarding)
        {
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
            {
                if (!_disposedOrShuttingDown() && _mainWindow is { IsVisible: true })
                {
                    _onboardingGuideService?.Start(isManualReplay: false);
                }
            });
        }
    }

    private static void TryForwardArgsToPrimaryInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", SingleInstancePipeName, PipeDirection.Out);
            client.Connect(800);
            string payload = JsonSerializer.Serialize(args);
            using var writer = new StreamWriter(client, Encoding.UTF8);
            writer.WriteLine(payload);
            writer.Flush();
        }
        catch (Exception ex)
        {
            LogDiagnostic("ForwardArgsToPrimaryInstance", ex);
        }
    }

    private void StartSingleInstancePipeServer()
    {
        _pipeServerCts = new CancellationTokenSource();
        CancellationToken ct = _pipeServerCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && !_isShuttingDown)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        SingleInstancePipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    string[]? args = JsonSerializer.Deserialize<string[]>(line);
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_isShuttingDown)
                            return;

                        EnsureMainWindowVisible();
                        if (args is { Length: > 0 })
                        {
                            _mainViewModel?.ImportAndPlayPaths(args, autoPlay: true);
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogDiagnostic("SingleInstancePipeServer", ex);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
        }, ct);
    }

    private void WireEvents()
    {
        if (_mainWindow == null || _panelWindow == null || _mainViewModel == null || _trayIconService == null)
            return;

        _mainViewModel.TogglePanelRequested += (_, _) => ToggleFloatingPanel();
        _mainViewModel.OpenOnboardingGuideRequested += (_, _) => _onboardingGuideService?.Start(isManualReplay: true);
        _mainViewModel.MinimizeToTrayRequested += (_, _) => MinimizeToTray();
        _mainViewModel.ExitApplicationRequested += (_, _) => ShutdownGracefully();
        _mainViewModel.PersistStateRequested += (_, _) => SaveSettingsSnapshot();
        _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        _mainWindow.HostLocationOrSizeChanged += (_, _) => _panelWindow.SyncPositionWithOwner(_mainWindow);
        _mainWindow.PersistPositionRequested += (_, _) => SaveSettingsSnapshot();
        _mainWindow.StateChanged += (_, _) =>
        {
            if (_mainWindow.WindowState == WindowState.Minimized && !_panelViewModel!.IsPinned)
            {
                _panelWindow.HideWithFade();
            }
        };

        _trayIconService.ToggleWindowRequested += (_, _) => Dispatcher.Invoke(ToggleMainWindow);
        _trayIconService.OpenFilesRequested += (_, _) => Dispatcher.Invoke(() =>
        {
            EnsureMainWindowVisible();
            _mainViewModel.OpenFiles();
        });
        _trayIconService.OpenFolderRequested += (_, _) => Dispatcher.Invoke(() =>
        {
            EnsureMainWindowVisible();
            _mainViewModel.OpenFolder();
        });
        _trayIconService.OpenPanelRequested += (_, _) => Dispatcher.Invoke(() =>
        {
            EnsureMainWindowVisible();
            _panelWindow.ShowWithFade(_mainWindow);
        });
        _trayIconService.ToggleTopmostRequested += (_, _) => Dispatcher.Invoke(() => _mainViewModel.ToggleTopmost());
        _trayIconService.MinimizeToTrayRequested += (_, _) => Dispatcher.Invoke(MinimizeToTray);
        _trayIconService.ExitRequested += (_, _) => Dispatcher.Invoke(() => ShutdownGracefully());

        if (_updateService != null)
        {
            _updateService.PersistSettingsRequested += OnUpdatePersistSettingsRequested;
            _updateService.ApplyNowAndRestartRequested += OnUpdateApplyNowAndRestartRequested;
            _updateService.MigrationRelaunchRequested += OnUpdateMigrationRelaunchRequested;
            _updateService.NotificationRequested += OnUpdateNotificationRequested;
        }
    }

    private void OnUpdatePersistSettingsRequested(object? sender, EventArgs e)
    {
        if (_disposedOrShuttingDown())
            return;

        Dispatcher.BeginInvoke(SaveSettingsSnapshot);
    }

    private void OnUpdateApplyNowAndRestartRequested(object? sender, EventArgs e)
    {
        if (_disposedOrShuttingDown())
            return;

        Dispatcher.Invoke(() => ShutdownGracefully(applyUpdateNowAndRestart: true));
    }

    private void OnUpdateMigrationRelaunchRequested(object? sender, InstallMigrationPlan plan)
    {
        if (_disposedOrShuttingDown())
            return;

        Dispatcher.Invoke(() => CompleteInstallMigrationAndRestart(plan));
    }

    private void OnUpdateNotificationRequested(object? sender, string message)
    {
        if (_disposedOrShuttingDown())
            return;

        Dispatcher.BeginInvoke(() => _mainViewModel?.ShowTransientNotification(message));
    }

    private bool _disposedOrShuttingDown() => _isShuttingDown || _hasDisposed;

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsPlaying) && _mainViewModel != null)
        {
            // Keep SustainedLowLatency scoped to active playback so background/idle memory stays lean.
            GCSettings.LatencyMode = _mainViewModel.IsPlaying
                ? GCLatencyMode.SustainedLowLatency
                : GCLatencyMode.Interactive;
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        e.Cancel = false;
        _isShuttingDown = true;
        _mainWindow?.AllowShutdownClose();
        SaveSettingsAndDispose(librarySaveTimeout: TimeSpan.FromSeconds(3));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isShuttingDown = true;
        SaveSettingsAndDispose();
        base.OnExit(e);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogDiagnostic("AppDomain.UnhandledException", ex);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogDiagnostic("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogDiagnostic("DispatcherUnhandledException", e.Exception);

        if (_isShuttingDown || _hasDisposed || e.Exception is ObjectDisposedException)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        try
        {
            System.Windows.MessageBox.Show(
                LocalizationService.Instance.Format("StrApp_CrashBody", e.Exception.Message),
                LocalizationService.Instance.GetString("StrApp_CrashTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
        }
    }

    private static void LogDiagnostic(string source, Exception ex)
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.GetTempPath();

            string logDir = Path.Combine(localAppData, "WatchiM");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "crash.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex.GetType().FullName}: {ex.Message}\r\n{ex.StackTrace}\r\n\r\n";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            Trace.WriteLine($"[{source}] {ex}");
        }
    }

    private void ToggleFloatingPanel()
    {
        if (_mainWindow == null || _panelWindow == null)
            return;

        if (_panelWindow.IsVisible)
        {
            _panelWindow.HideWithFade();
        }
        else
        {
            _panelWindow.ShowWithFade(_mainWindow);
        }
    }

    private void ToggleMainWindow()
    {
        if (_mainWindow == null)
            return;

        if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            MinimizeToTray();
        }
        else
        {
            EnsureMainWindowVisible();
        }
    }

    private void EnsureMainWindowVisible()
    {
        if (_mainWindow == null)
            return;

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        ShaderAccelerationService.Instance.SetUiIdle(false);
        _mainWindow.Activate();
    }

    private void MinimizeToTray()
    {
        ShaderAccelerationService.Instance.SetUiIdle(true);
        _onboardingGuideService?.Stop(markCompleted: false);
        _panelWindow?.HideWithFade();
        _mainWindow?.Hide();
    }

    private void ShutdownGracefully(bool applyUpdateNowAndRestart = false)
    {
        if (_isShuttingDown)
        {
            _mainWindow?.AllowShutdownClose();
            return;
        }

        _isShuttingDown = true;

        if (applyUpdateNowAndRestart && _updateService?.HasPendingApplyAsset == true)
        {
            // Flush settings/library, release audio & single-instance mutex before launching immediate restart apply.
            SaveSettingsAndDispose(disposeUpdateService: false);
            _mainWindow?.AllowShutdownClose();
            try { _panelWindow?.Close(); } catch { }
            try { _mainWindow?.Close(); } catch { }

            if (_updateService.ApplyUpdatesAndRestartNow())
            {
                return;
            }

            try { _updateService.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeUpdateService", ex); }
            _updateService = null;
            try { Shutdown(); } catch { }
            return;
        }

        // Launch Velopack's exit-watcher updater BEFORE cleanup/OnExit when "退出时更新" was selected.
        if (_updateService?.ShouldApplyOnExit == true)
        {
            _updateService.TryStartWaitExitThenApplyOnExit(restart: false);
        }

        SaveSettingsAndDispose();
        _mainWindow?.AllowShutdownClose();
        try { _panelWindow?.Close(); } catch { }
        try { _mainWindow?.Close(); } catch { }
        try { Shutdown(); } catch { }
    }

    private void CompleteInstallMigrationAndRestart(InstallMigrationPlan plan)
    {
        if (_isShuttingDown)
        {
            _mainWindow?.AllowShutdownClose();
            return;
        }

        _isShuttingDown = true;
        SaveSettingsAndDispose();
        _mainWindow?.AllowShutdownClose();
        try { _panelWindow?.Close(); } catch { }
        try { _mainWindow?.Close(); } catch { }
        UpdateService.SpawnPostExitMigrationScript(plan);
        try { Shutdown(); } catch { }
    }

    private void SaveSettingsSnapshot()
    {
        if (_hasDisposed || _isShuttingDown)
            return;

        if (_settingsService != null && _mainViewModel != null && _panelViewModel != null && _mainWindow != null)
        {
            AppSettings snapshot = _mainViewModel.ExportSettings(
                _panelViewModel.IsPinned,
                _panelViewModel.ExportEqualizerGains(),
                _panelViewModel.ExportCustomPresets(),
                _panelViewModel.PanelWindowLeft,
                _panelViewModel.PanelWindowTop,
                _panelViewModel.ExportActivePresetName(),
                _panelViewModel.CrossfadeSeconds);
            _updateService?.ExportSettings(snapshot);
            _ = _settingsService.SaveAsync(snapshot).ContinueWith(
                t =>
                {
                    if (t.Exception != null)
                        LogDiagnostic("SaveSettingsSnapshot", t.Exception);
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
    }

    private void SaveSettingsAndDispose(bool disposeUpdateService = true, TimeSpan? librarySaveTimeout = null)
    {
        if (_hasDisposed)
            return;

        _hasDisposed = true;
        GCSettings.LatencyMode = GCLatencyMode.Interactive;

        if (_updateService != null)
        {
            try { _updateService.PersistSettingsRequested -= OnUpdatePersistSettingsRequested; } catch { }
            try { _updateService.ApplyNowAndRestartRequested -= OnUpdateApplyNowAndRestartRequested; } catch { }
            try { _updateService.MigrationRelaunchRequested -= OnUpdateMigrationRelaunchRequested; } catch { }
            try { _updateService.NotificationRequested -= OnUpdateNotificationRequested; } catch { }
        }

        try { _pipeServerCts?.Cancel(); } catch { }
        try { _pipeServerCts?.Dispose(); } catch { }
        _pipeServerCts = null;

        if (_mainViewModel != null)
        {
            try { _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged; } catch { }
        }

        try
        {
            if (_settingsService != null && _mainViewModel != null && _panelViewModel != null && _mainWindow != null)
            {
                AppSettings snapshot = _mainViewModel.ExportSettings(
                    _panelViewModel.IsPinned,
                    _panelViewModel.ExportEqualizerGains(),
                    _panelViewModel.ExportCustomPresets(),
                    _panelViewModel.PanelWindowLeft,
                    _panelViewModel.PanelWindowTop,
                    _panelViewModel.ExportActivePresetName(),
                    _panelViewModel.CrossfadeSeconds);
                _updateService?.ExportSettings(snapshot);
                _settingsService.Save(snapshot);
            }
        }
        catch (Exception ex)
        {
            LogDiagnostic("SaveSettingsOnShutdown", ex);
        }

        try
        {
            if (_musicLibraryService != null)
            {
                TimeSpan timeout = librarySaveTimeout ?? TimeSpan.FromSeconds(6);
                if (!_musicLibraryService.FlushOnShutdown(timeout))
                {
                    LogDiagnostic(
                        "SaveLibraryOnShutdown",
                        new TimeoutException($"Library save timed out after {timeout.TotalSeconds:0.#}s during shutdown."));
                }
            }
        }
        catch (Exception ex)
        {
            LogDiagnostic("SaveLibraryOnShutdown", ex);
        }
        try { _onboardingGuideService?.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeOnboardingGuide", ex); }
        _onboardingGuideService = null;
        try { _libraryViewModel?.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeLibraryViewModel", ex); }
        try { _mainViewModel?.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeMainViewModel", ex); }
        try { _panelViewModel?.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposePanelViewModel", ex); }
        try { _audioEngine?.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeAudioEngine", ex); }
        try { _trayIconService?.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeTrayIconService", ex); }
        try { ShaderAccelerationService.Instance.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeShaderAccelerationService", ex); }

        if (disposeUpdateService && _updateService != null)
        {
            try { _updateService.Dispose(); } catch (Exception ex) { LogDiagnostic("DisposeUpdateService", ex); }
            _updateService = null;
        }

        if (_singleInstanceMutex != null)
        {
            if (_ownsSingleInstanceMutex)
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }
    }
}
