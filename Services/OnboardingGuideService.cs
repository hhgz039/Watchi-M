using System.Windows;
using System.Windows.Threading;
using WatchiM.ViewModels;
using WatchiM.Views;

namespace WatchiM.Services;

/// <summary>
/// Orchestrates the 14-step interactive onboarding tour in natural first-run order:
/// 1) Import & Library setup -> 2) Player playback & shortcuts -> 3) Quick Settings audio & vinyl -> 4) Zoom tip.
/// Automatically switches views/tabs/scroll targets, reveals stealth player controls when explained,
/// and binds Owner dynamically so the guide stays above the active app window at all times.
/// </summary>
public sealed class OnboardingGuideService : IDisposable
{
    private enum GuideSurface
    {
        Player,
        Library,
        QuickPanel
    }

    private sealed record GuideStep(
        string Scope,
        string Title,
        string Description,
        GuideSurface Surface,
        string AnchorZone,
        Action<OnboardingGuideService> Apply);

    private readonly MainWindow _mainWindow;
    private readonly PanelWindow _panelWindow;
    private readonly MainViewModel _mainViewModel;
    private readonly LibraryViewModel _libraryViewModel;
    private readonly PanelViewModel _panelViewModel;
    private readonly ThemeService _themeService;
    private readonly Action _persistSettings;
    private IReadOnlyList<GuideStep> _steps;

    private OnboardingGuideWindow? _guideWindow;
    private int _currentIndex;
    private bool _disposed;

    public bool IsActive => _guideWindow is { IsVisible: true };

    public OnboardingGuideService(
        MainWindow mainWindow,
        PanelWindow panelWindow,
        MainViewModel mainViewModel,
        LibraryViewModel libraryViewModel,
        PanelViewModel panelViewModel,
        ThemeService themeService,
        Action persistSettings)
    {
        _mainWindow = mainWindow;
        _panelWindow = panelWindow;
        _mainViewModel = mainViewModel;
        _libraryViewModel = libraryViewModel;
        _panelViewModel = panelViewModel;
        _themeService = themeService;
        _persistSettings = persistSettings;

        _steps = BuildLocalizedSteps();

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            _steps = BuildLocalizedSteps();
            if (IsActive)
            {
                RenderCurrentStep(animate: false);
            }
        };

        _mainWindow.LocationChanged += OnAnchorMovedOrResized;
        _mainWindow.SizeChanged += OnAnchorMovedOrResized;
        _panelWindow.LocationChanged += OnAnchorMovedOrResized;
    }

    private static GuideStep[] BuildLocalizedSteps()
    {
        var loc = LocalizationService.Instance;
        return
        [
            new GuideStep(loc.GetString("StrGuide_S1_Badge"), loc.GetString("StrGuide_S1_Title"), loc.GetString("StrGuide_S1_Desc"), GuideSurface.Player, "vinyl", s => s.ShowPlayerView(revealControls: false)),
            new GuideStep(loc.GetString("StrGuide_S2_Badge"), loc.GetString("StrGuide_S2_Title"), loc.GetString("StrGuide_S2_Desc"), GuideSurface.Library, "lib-import", s => s.ShowLibraryMain()),
            new GuideStep(loc.GetString("StrGuide_S3_Badge"), loc.GetString("StrGuide_S3_Title"), loc.GetString("StrGuide_S3_Desc"), GuideSurface.Library, "lib-theme", s => s.ShowLibraryMain()),
            new GuideStep(loc.GetString("StrGuide_S4_Badge"), loc.GetString("StrGuide_S4_Title"), loc.GetString("StrGuide_S4_Desc"), GuideSurface.Library, "lib-settings-layout", s => s.ShowLibrarySettings(tabIndex: 0)),
            new GuideStep(loc.GetString("StrGuide_S5_Badge"), loc.GetString("StrGuide_S5_Title"), loc.GetString("StrGuide_S5_Desc"), GuideSurface.Library, "lib-settings-software", s => s.ShowLibrarySettings(tabIndex: 2)),
            new GuideStep(loc.GetString("StrGuide_S6_Badge"), loc.GetString("StrGuide_S6_Title"), loc.GetString("StrGuide_S6_Desc"), GuideSurface.Player, "player-controls", s => s.ShowPlayerView(revealControls: true)),
            new GuideStep(loc.GetString("StrGuide_S7_Badge"), loc.GetString("StrGuide_S7_Title"), loc.GetString("StrGuide_S7_Desc"), GuideSurface.Player, "vinyl", s => s.ShowPlayerView(revealControls: false)),
            new GuideStep(loc.GetString("StrGuide_S8_Badge"), loc.GetString("StrGuide_S8_Title"), loc.GetString("StrGuide_S8_Desc"), GuideSurface.Player, "player-controls", s => s.ShowPlayerView(revealControls: true)),
            new GuideStep(loc.GetString("StrGuide_S9_Badge"), loc.GetString("StrGuide_S9_Title"), loc.GetString("StrGuide_S9_Desc"), GuideSurface.QuickPanel, "panel-eq", s => s.ShowQuickPanelTab(tabIndex: 1, playerScrollTarget: null)),
            new GuideStep(loc.GetString("StrGuide_S10_Badge"), loc.GetString("StrGuide_S10_Title"), loc.GetString("StrGuide_S10_Desc"), GuideSurface.QuickPanel, "panel-lyrics", s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "top")),
            new GuideStep(loc.GetString("StrGuide_S11_Badge"), loc.GetString("StrGuide_S11_Title"), loc.GetString("StrGuide_S11_Desc"), GuideSurface.QuickPanel, "panel-vinyl", s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "vinyl")),
            new GuideStep(loc.GetString("StrGuide_S12_Badge"), loc.GetString("StrGuide_S12_Title"), loc.GetString("StrGuide_S12_Desc"), GuideSurface.QuickPanel, "panel-speed", s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "speed")),
            new GuideStep(loc.GetString("StrGuide_S13_Badge"), loc.GetString("StrGuide_S13_Title"), loc.GetString("StrGuide_S13_Desc"), GuideSurface.QuickPanel, "panel-spindle", s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "spindle")),
            new GuideStep(loc.GetString("StrGuide_S14_Badge"), loc.GetString("StrGuide_S14_Title"), loc.GetString("StrGuide_S14_Desc"), GuideSurface.Player, "vinyl", s => s.ShowPlayerView(revealControls: false))
        ];
    }

    private void OnAnchorMovedOrResized(object? sender, EventArgs e)
    {
        if (!IsActive || _disposed)
            return;

        RepositionAfterLayout(_steps[_currentIndex]);
    }

    private void SyncGuideOwner(Window? desiredOwner)
    {
        if (_guideWindow == null)
            return;

        bool ownerTopmost = desiredOwner != null && ReferenceEquals(desiredOwner, _mainWindow) && _mainViewModel.IsTopmost;
        if (desiredOwner is { IsVisible: true } && !ReferenceEquals(_guideWindow.Owner, desiredOwner))
        {
            try
            {
                _guideWindow.Owner = desiredOwner;
            }
            catch
            {
                // Ignore if owner window handle is transitioning during close/hide.
            }
        }

        if (_guideWindow.Topmost != ownerTopmost)
        {
            _guideWindow.Topmost = ownerTopmost;
        }
    }

    public void Start(bool isManualReplay = false)
    {
        if (_disposed)
            return;

        if (!isManualReplay && _mainViewModel.HasCompletedOnboarding)
            return;

        EnsureWindowVisible(_mainWindow);
        _currentIndex = 0;
        EnsureGuideWindow();
        RenderCurrentStep(animate: false);

        if (_guideWindow != null && !_guideWindow.IsVisible)
        {
            SyncGuideOwner(_steps[_currentIndex].Surface == GuideSurface.QuickPanel && _panelWindow.IsVisible
                ? _panelWindow
                : _mainWindow);
            _guideWindow.Show();
            RepositionAfterLayout(_steps[_currentIndex]);
        }
    }

    public void Stop(bool markCompleted)
    {
        _mainWindow.SetForceShowControls(false);
        _panelWindow.SetSuppressDeactivateAutoHide(false);

        if (_guideWindow != null)
        {
            try { _guideWindow.Hide(); } catch { }
        }

        if (markCompleted && !_mainViewModel.HasCompletedOnboarding)
        {
            _mainViewModel.HasCompletedOnboarding = true;
            _persistSettings();
        }
    }

    private void EnsureGuideWindow()
    {
        if (_guideWindow != null)
            return;

        _guideWindow = new OnboardingGuideWindow(_themeService);
        _guideWindow.NextRequested += OnNextRequested;
        _guideWindow.PreviousRequested += OnPreviousRequested;
        _guideWindow.SkipRequested += OnSkipRequested;
    }

    private void OnNextRequested(object? sender, EventArgs e)
    {
        if (_currentIndex >= _steps.Count - 1)
        {
            Stop(markCompleted: true);
            return;
        }

        _currentIndex++;
        RenderCurrentStep(animate: true);
    }

    private void OnPreviousRequested(object? sender, EventArgs e)
    {
        if (_currentIndex <= 0)
            return;

        _currentIndex--;
        RenderCurrentStep(animate: true);
    }

    private void OnSkipRequested(object? sender, EventArgs e)
    {
        Stop(markCompleted: true);
    }

    private void RenderCurrentStep(bool animate)
    {
        if (_guideWindow == null)
            return;

        GuideStep step = _steps[_currentIndex];
        bool isQuickPanelStep = step.Surface == GuideSurface.QuickPanel;
        _panelWindow.SetSuppressDeactivateAutoHide(isQuickPanelStep);

        step.Apply(this);

        // Bind Owner to the active surface so OS window manager always keeps the guide strictly above it,
        // even when the user clicks anywhere on MainWindow or PanelWindow (and never traps it on top of other apps).
        Window activeOwner = isQuickPanelStep && _panelWindow.IsVisible ? _panelWindow : _mainWindow;
        SyncGuideOwner(activeOwner);
        _guideWindow.DisplayStep(_currentIndex, _steps.Count, step.Scope, step.Title, step.Description, animate);

        RepositionAfterLayout(step);
    }

    private void RepositionAfterLayout(GuideStep step)
    {
        _mainWindow.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_guideWindow == null || !_guideWindow.IsVisible)
                return;

            Window anchor = step.Surface == GuideSurface.QuickPanel && _panelWindow.IsVisible
                ? _panelWindow
                : _mainWindow;

            SyncGuideOwner(anchor);

            double w = anchor.ActualWidth > 10 ? anchor.ActualWidth : anchor.Width;
            double h = anchor.ActualHeight > 10 ? anchor.ActualHeight : anchor.Height;
            var bounds = new Rect(anchor.Left, anchor.Top, double.IsFinite(w) ? w : 640, double.IsFinite(h) ? h : 360);

            Rect? elementBounds = step.AnchorZone switch
            {
                "vinyl" => _mainWindow.GetVinylBoundsInDip(),
                "player-controls" => _mainWindow.GetControlButtonsBoundsInDip(),
                _ => null
            };

            _guideWindow.PositionAtAnchor(bounds, step.AnchorZone, elementBounds);
        });
    }

    private void ShowPlayerView(bool revealControls)
    {
        if (_panelWindow.IsVisible)
        {
            _panelWindow.HideWithFade();
        }
        _libraryViewModel.IsSettingsSelected = false;
        _mainViewModel.IsLibraryViewOpen = false;
        EnsureWindowVisible(_mainWindow);
        _mainWindow.SetForceShowControls(revealControls);
    }

    private void ShowLibraryMain()
    {
        _mainWindow.SetForceShowControls(false);
        if (_panelWindow.IsVisible)
        {
            _panelWindow.HideWithFade();
        }
        _mainViewModel.IsLibraryViewOpen = true;
        _libraryViewModel.IsSettingsSelected = false;
        EnsureWindowVisible(_mainWindow);
    }

    private void ShowLibrarySettings(int tabIndex)
    {
        _mainWindow.SetForceShowControls(false);
        if (_panelWindow.IsVisible)
        {
            _panelWindow.HideWithFade();
        }
        _mainViewModel.IsLibraryViewOpen = true;
        _libraryViewModel.ActiveSettingsTab = tabIndex;
        _libraryViewModel.IsSettingsSelected = true;
        EnsureWindowVisible(_mainWindow);
    }

    private void ShowQuickPanelTab(int tabIndex, string? playerScrollTarget)
    {
        _mainWindow.SetForceShowControls(false);
        _libraryViewModel.IsSettingsSelected = false;
        _mainViewModel.IsLibraryViewOpen = false;
        EnsureWindowVisible(_mainWindow);

        _panelViewModel.SelectedTabIndex = tabIndex;
        if (!_panelWindow.IsVisible)
        {
            _panelWindow.ShowWithFade(_mainWindow);
        }

        if (!string.IsNullOrEmpty(playerScrollTarget))
        {
            _panelWindow.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _panelWindow.ScrollPlayerSettingsTo(playerScrollTarget);
            });
        }
    }

    private static void EnsureWindowVisible(Window window)
    {
        if (!window.IsVisible)
        {
            window.Show();
        }
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _mainWindow.LocationChanged -= OnAnchorMovedOrResized;
        _mainWindow.SizeChanged -= OnAnchorMovedOrResized;
        _panelWindow.LocationChanged -= OnAnchorMovedOrResized;
        _mainWindow.SetForceShowControls(false);
        _panelWindow.SetSuppressDeactivateAutoHide(false);

        if (_guideWindow != null)
        {
            _guideWindow.NextRequested -= OnNextRequested;
            _guideWindow.PreviousRequested -= OnPreviousRequested;
            _guideWindow.SkipRequested -= OnSkipRequested;
            try { _guideWindow.Owner = null; } catch { }
            try { _guideWindow.Close(); } catch { }
            _guideWindow = null;
        }
    }
}
