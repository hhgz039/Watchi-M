using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WatchiM.Models;
using WatchiM.Services;
using WatchiM.ViewModels;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;

namespace WatchiM.Views;

/// <summary>
/// Independent translucent floating panel window for Playlist management and EQ/WASAPI configuration.
/// </summary>
public partial class PanelWindow : Window
{
    private static readonly KeySpline IosDecelSpline = CreateFrozenSpline(0.22, 1.0, 0.36, 1.0);

    private readonly PanelViewModel _viewModel;
    private readonly MainViewModel _mainViewModel;
    private Window? _ownerWindow;
    private bool _suppressDeactivateAutoHide;
    private bool _isFadingOut;
    private bool _isPositioningProgrammatically;
    private int _panelAnimVersion;
    private int _lastTabIndex;

    public PanelWindow(PanelViewModel viewModel, MainViewModel mainViewModel, Services.ThemeService? themeService = null)
    {
        themeService?.AttachToElement(this);
        InitializeComponent();
        TrayIconService.ApplyWindowIcon(this);
        _viewModel = viewModel;
        _mainViewModel = mainViewModel;
        _lastTabIndex = _viewModel.SelectedTabIndex;
        DataContext = _viewModel;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.ScrollToTrackRequested += OnScrollToTrackRequested;
        _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        Loaded += (_, _) => SyncPinAndTopmostState();
        LocationChanged += OnPanelLocationChanged;
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ScrollToTrackRequested -= OnScrollToTrackRequested;
            _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        };
    }

    private static KeySpline CreateFrozenSpline(double x1, double y1, double x2, double y2)
    {
        var spline = new KeySpline(x1, y1, x2, y2);
        spline.Freeze();
        return spline;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ShaderAccelerationService.Instance.ApplyToWindow(this);
    }

    public void ShowWithFade(Window owner)
    {
        _ownerWindow = owner;
        SyncPinAndTopmostState();

        int version = ++_panelAnimVersion;
        _isFadingOut = false;
        ClampPanelDimensionsToWorkArea();
        RestoreOrPositionNearOwner(owner);
        if (!IsVisible)
        {
            BeginAnimation(OpacityProperty, null);
            PanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PanelTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            Opacity = 0;
            PanelScale.ScaleX = 0.92;
            PanelScale.ScaleY = 0.92;
            PanelTranslate.Y = 14.0;
            Show();
        }
        ShaderAccelerationService.Instance.ApplyToWindow(this);
        SyncPinAndTopmostState();
        Activate();
        _mainViewModel.IsPanelOpen = true;

        TimeSpan openDur = TimeSpan.FromMilliseconds(260);
        BeginPanelSpline(PanelScale, ScaleTransform.ScaleXProperty, 1.0, openDur);
        BeginPanelSpline(PanelScale, ScaleTransform.ScaleYProperty, 1.0, openDur);
        BeginPanelSpline(PanelTranslate, TranslateTransform.YProperty, 0.0, openDur);

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ShaderAccelerationService.ConfigureTimeline(fadeIn);
        BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// Keeps the floating quick panel non-topmost at all times, detaching Win32 owner-band linkage
    /// while the player window is topmost so topmost behavior only applies to the player window.
    /// </summary>
    public void SyncPinAndTopmostState()
    {
        if (_ownerWindow != null)
        {
            Window? desiredOwner = _mainViewModel.IsTopmost ? null : _ownerWindow;
            if (!ReferenceEquals(Owner, desiredOwner))
            {
                Owner = desiredOwner;
            }
        }

        if (Topmost)
        {
            Topmost = false;
        }

        if (IsLoaded)
        {
            DwmGlassHelper.ApplyTopmost(this, false);
        }

        if (_ownerWindow != null && _mainViewModel.IsTopmost && _ownerWindow.IsVisible)
        {
            DwmGlassHelper.ApplyTopmost(_ownerWindow, true);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PanelViewModel.IsPinned))
        {
            SyncPinAndTopmostState();
        }
        else if (e.PropertyName == nameof(PanelViewModel.SelectedTabIndex))
        {
            int nextTab = _viewModel.SelectedTabIndex;
            int delta = nextTab - _lastTabIndex;
            _lastTabIndex = nextTab;
            if (delta != 0 && IsVisible)
            {
                AnimateTabTransition(delta > 0 ? 1 : -1);
            }
        }
    }

    private void AnimateTabTransition(int direction)
    {
        double startX = direction >= 0 ? 22.0 : -22.0;
        TimeSpan dur = TimeSpan.FromMilliseconds(220);

        PanelTabTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        PanelTabTranslate.X = startX;
        BeginPanelSpline(PanelTabTranslate, TranslateTransform.XProperty, 0.0, dur);

        PanelTabViewport.BeginAnimation(OpacityProperty, null);
        PanelTabViewport.Opacity = 0.25;
        PanelTabViewport.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            },
            HandoffBehavior.SnapshotAndReplace);
    }

    private static void BeginPanelSpline(Animatable target, DependencyProperty property, double targetValue, TimeSpan duration)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(targetValue, KeyTime.FromTimeSpan(duration), IosDecelSpline));
        target.BeginAnimation(property, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsTopmost))
        {
            Dispatcher.BeginInvoke(SyncPinAndTopmostState);
        }
    }

    public void HideWithFade()
    {
        if (!IsVisible || _isFadingOut)
            return;

        int version = ++_panelAnimVersion;
        _isFadingOut = true;
        _mainViewModel.IsPanelOpen = false;

        TimeSpan closeDur = TimeSpan.FromMilliseconds(180);
        var closeEase = new CubicEase { EasingMode = EasingMode.EaseIn };

        PanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, closeDur) { EasingFunction = closeEase }, HandoffBehavior.SnapshotAndReplace);
        PanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, closeDur) { EasingFunction = closeEase }, HandoffBehavior.SnapshotAndReplace);
        PanelTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, closeDur) { EasingFunction = closeEase }, HandoffBehavior.SnapshotAndReplace);

        var fadeOut = new DoubleAnimation(0.0, closeDur)
        {
            EasingFunction = closeEase
        };
        fadeOut.Completed += (_, _) =>
        {
            if (version == _panelAnimVersion && _isFadingOut)
            {
                _isFadingOut = false;
                Hide();
            }
        };
        BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
    }

    public void SyncPositionWithOwner(Window owner)
    {
        if (!IsVisible || _viewModel.IsPinned || (_viewModel.PanelWindowLeft.HasValue && _viewModel.PanelWindowTop.HasValue))
            return;

        PositionNearOwner(owner);
    }

    private void ClampPanelDimensionsToWorkArea()
    {
        Rect workArea = SystemParameters.WorkArea;
        double maxW = Math.Max(480.0, workArea.Width - 24.0);
        double maxH = Math.Max(320.0, workArea.Height - 24.0);
        Width = Math.Min(648.0, maxW);
        Height = Math.Min(544.0, maxH);
    }

    private void RestoreOrPositionNearOwner(Window owner)
    {
        if (_viewModel.PanelWindowLeft.HasValue && _viewModel.PanelWindowTop.HasValue)
        {
            (double left, double top) = SettingsService.EnsureWithinWorkArea(
                _viewModel.PanelWindowLeft,
                _viewModel.PanelWindowTop,
                Width,
                Height);
            SetWindowPositionProgrammatically(left, top);
            return;
        }

        PositionNearOwner(owner);
    }

    private void PositionNearOwner(Window owner)
    {
        Rect workArea = SystemParameters.WorkArea;
        double ownerW = owner.ActualWidth > 0 ? owner.ActualWidth : 796;
        double ownerH = owner.ActualHeight > 0 ? owner.ActualHeight : 316;
        double desiredLeft = owner.Left + (ownerW - Width) * 0.5 + 80;
        double desiredTop = owner.Top + ownerH - 6;

        // Flip above owner if bottom space is insufficient.
        if (desiredTop + Height > workArea.Bottom)
        {
            desiredTop = owner.Top - Height + 6;
        }

        double clampedLeft = Math.Clamp(desiredLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
        double clampedTop = Math.Clamp(desiredTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
        SetWindowPositionProgrammatically(clampedLeft, clampedTop);
    }

    private void SetWindowPositionProgrammatically(double left, double top)
    {
        _isPositioningProgrammatically = true;
        try
        {
            Left = left;
            Top = top;
        }
        finally
        {
            _isPositioningProgrammatically = false;
        }
    }

    private void OnPanelLocationChanged(object? sender, EventArgs e)
    {
        if (_isPositioningProgrammatically || !IsVisible || !IsLoaded || Left <= -10000 || Top <= -10000)
            return;

        _viewModel.PanelWindowLeft = Left;
        _viewModel.PanelWindowTop = Top;
        _mainViewModel.RequestPersistState();
    }

    private void OnPresetNameKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.ConfirmSaveCustomPresetCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelSaveCustomPresetCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_suppressDeactivateAutoHide)
        {
            return;
        }

        HideWithFade();
    }

    public void SetSuppressDeactivateAutoHide(bool suppress)
    {
        _suppressDeactivateAutoHide = suppress;
    }

    public void ScrollPlayerSettingsTo(string target)
    {
        if (PanelPlayerSettingsScrollViewer == null)
            return;

        if (target == "top")
        {
            PanelPlayerSettingsScrollViewer.ScrollToTop();
            return;
        }

        FrameworkElement? element = target switch
        {
            "vinyl" => PanelVinylDisplayCard,
            "speed" => PanelVinylSpeedRow,
            "spindle" => PanelSpindleRow,
            _ => null
        };

        if (element != null)
        {
            element.BringIntoView();
        }
        else
        {
            PanelPlayerSettingsScrollViewer.ScrollToEnd();
        }
    }

    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        if (!WindowDragHelper.CanDragFromSource(e.OriginalSource))
            return;

        WindowDragHelper.SafeDragMove(this);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        HideWithFade();
    }

    private void OnQuickPlayPlaylistClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button)
            return;

        IReadOnlyList<CustomPlaylist> playlists = _viewModel.GetAvailablePlaylists();
        var menu = new System.Windows.Controls.ContextMenu
        {
            Style = (Style)FindResource("GlowContextMenuStyle"),
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var itemStyle = (Style)FindResource("GlowMenuItemStyle");
        if (playlists.Count == 0)
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem
            {
                Header = Services.LocalizationService.Instance.GetString("StrCommon_NoCustomPlaylist"),
                IsEnabled = false,
                Style = itemStyle
            });
        }
        else
        {
            foreach (CustomPlaylist playlist in playlists)
            {
                CustomPlaylist target = playlist;
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = Services.LocalizationService.Instance.Format("StrCommon_PlaylistCountItem", playlist.Name, playlist.SongPaths.Count),
                    Style = itemStyle
                };
                item.Click += (_, _) => _viewModel.PlayLibraryPlaylist(target);
                menu.Items.Add(item);
            }
        }

        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        _suppressDeactivateAutoHide = true;
        try
        {
            _viewModel.AddFilesCommand.Execute(null);
        }
        finally
        {
            Dispatcher.BeginInvoke(() => _suppressDeactivateAutoHide = false, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    private void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        _suppressDeactivateAutoHide = true;
        try
        {
            _viewModel.AddFolderCommand.Execute(null);
        }
        finally
        {
            Dispatcher.BeginInvoke(() => _suppressDeactivateAutoHide = false, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    private void OnScrollToTrackRequested(object? sender, TrackItem track)
    {
        UiScrollHelper.ScrollItemToCenter(PlaylistBox, _viewModel.Tracks, track);
    }

    private void OnPlaylistMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PlaylistBox.SelectedItem is TrackItem track)
        {
            _viewModel.PlayTrackCommand.Execute(track);
        }
    }

    private void OnPlaylistDragEnter(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnPlaylistDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            bool shouldAutoPlay = _mainViewModel.CurrentTrack == null;
            _mainViewModel.ImportAndPlayPaths(paths, autoPlay: shouldAutoPlay);
        }
    }
}
