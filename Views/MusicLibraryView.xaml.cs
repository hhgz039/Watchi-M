using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using WatchiM.Models;
using WatchiM.Services;
using WatchiM.ViewModels;
using ContextMenu = System.Windows.Controls.ContextMenu;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;
using UserControl = System.Windows.Controls.UserControl;

namespace WatchiM.Views;

/// <summary>
/// Interaction logic for MusicLibraryView.xaml (iOS tactile button, dual-layer depth settings sheet, segmented slide).
/// </summary>
public partial class MusicLibraryView : UserControl
{
    // --- Tunable iOS Physics & Easing Parameters (GPU RenderTransform / Opacity only) ---
    private const int BtnPressDurationMs = 100;
    private const double BtnPressScale = 0.92;
    private const double BtnPressOpacity = 0.85;
    private const int BtnReleaseDurationMs = 200;
    private const double BtnReleaseBackAmplitude = 0.45;

    private const int SettingsOpenDurationMs = 320;
    private const int SettingsCloseDurationMs = 220;
    private const double BgRecedeScale = 0.97;
    private const double BgBlurTargetRadius = 18.0;
    private const double SheetOpenStartScale = 0.92;
    private const double SheetOpenStartOffsetY = 24.0;
    private const double SheetCloseEndScale = 0.94;
    private const double SheetCloseEndOffsetY = 16.0;

    private const int CardStaggerStepMs = 25;
    private const int CardEntranceDurationMs = 260;
    private const double CardEntranceOffsetY = 16.0;

    private static readonly KeySpline IosDecelSpline = CreateFrozenSpline(0.22, 1.0, 0.36, 1.0);

    public event EventHandler? DragWindowRequested;
    public event EventHandler? MinimizeRequested;
    public event EventHandler? MaximizeRequested;
    public event EventHandler? CloseRequested;

    private bool _isSettingsButtonPressed;
    private int _settingsAnimVersion;
    private int _pickerAnimVersion;
    private BlurEffect? _libraryBlurEffect;
    private LibrarySegment _lastSegment = LibrarySegment.All;
    private AlbumGroup? _lastSelectedAlbum;
    private CustomPlaylist? _lastSelectedPlaylist;

    public MusicLibraryView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private static KeySpline CreateFrozenSpline(double x1, double y1, double x2, double y2)
    {
        var spline = new KeySpline(x1, y1, x2, y2);
        spline.Freeze();
        return spline;
    }

    /// <summary>
    /// Handles unified back navigation (Esc / mouse side Back button):
    /// Inline edit -> Picker -> Multi-select -> Settings -> Album detail -> Player view.
    /// </summary>
    public bool TryNavigateBack()
    {
        if (!IsVisible || DataContext is not LibraryViewModel vm)
            return false;

        if (vm.IsCreatingPlaylist)
        {
            vm.CancelCreatePlaylistCommand.Execute(null);
            return true;
        }
        if (vm.SettingsPanel.IsCreatingPreset)
        {
            vm.SettingsPanel.CancelSaveCustomPresetCommand.Execute(null);
            return true;
        }
        if (vm.IsPlaylistPickerOpen)
        {
            vm.ClosePlaylistPickerCommand.Execute(null);
            return true;
        }
        if (vm.IsMultiSelectMode)
        {
            vm.ExitMultiSelectMode();
            return true;
        }
        if (vm.IsSettingsSelected)
        {
            vm.IsSettingsSelected = false;
            return true;
        }
        if (vm.ActiveSegment == LibrarySegment.Albums && vm.SelectedAlbum != null)
        {
            vm.SelectedAlbum = null;
            return true;
        }

        vm.BackToPlayerCommand.Execute(null);
        return true;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is LibraryViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
            oldVm.ScrollToSongRequested -= OnScrollToSongRequested;
            oldVm.PlaylistSongsAddedRequested -= OnPlaylistSongsAddedRequested;
        }
        if (e.NewValue is LibraryViewModel newVm)
        {
            newVm.PropertyChanged += OnViewModelPropertyChanged;
            newVm.ScrollToSongRequested += OnScrollToSongRequested;
            newVm.PlaylistSongsAddedRequested += OnPlaylistSongsAddedRequested;
            _lastSegment = newVm.ActiveSegment;
            _lastSelectedAlbum = newVm.SelectedAlbum;
            _lastSelectedPlaylist = newVm.SelectedPlaylist;
            AnimateSegmentIndicator(newVm.ActiveSegment, animate: false);
            AnimateSettingsPanel(newVm.IsSettingsSelected, animate: false);
            AnimatePlaylistPicker(newVm.IsPlaylistPickerOpen, animate: false);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm)
            return;

        if (e.PropertyName == nameof(LibraryViewModel.ActiveSegment))
        {
            int delta = (int)vm.ActiveSegment - (int)_lastSegment;
            _lastSegment = vm.ActiveSegment;
            AnimateSegmentIndicator(vm.ActiveSegment, animate: true);
            if (delta != 0)
            {
                AnimateLibraryContentTransition(delta > 0 ? 1 : -1);
            }
        }
        else if (e.PropertyName == nameof(LibraryViewModel.SelectedAlbum))
        {
            bool opening = vm.SelectedAlbum != null && _lastSelectedAlbum == null;
            bool closing = vm.SelectedAlbum == null && _lastSelectedAlbum != null;
            _lastSelectedAlbum = vm.SelectedAlbum;
            if (vm.ActiveSegment == LibrarySegment.Albums && (opening || closing))
            {
                AnimateLibraryContentTransition(opening ? 1 : -1);
            }
        }
        else if (e.PropertyName == nameof(LibraryViewModel.SelectedPlaylist))
        {
            CustomPlaylist? previous = _lastSelectedPlaylist;
            _lastSelectedPlaylist = vm.SelectedPlaylist;
            if (vm.ActiveSegment == LibrarySegment.Playlists &&
                vm.SelectedPlaylist != null &&
                !ReferenceEquals(previous, vm.SelectedPlaylist))
            {
                int oldIdx = previous != null ? vm.Playlists.IndexOf(previous) : -1;
                int newIdx = vm.Playlists.IndexOf(vm.SelectedPlaylist);
                int direction = (oldIdx >= 0 && newIdx >= 0 && newIdx < oldIdx) ? -1 : 1;
                AnimatePlaylistContentTransition(direction);
            }
        }
        else if (e.PropertyName == nameof(LibraryViewModel.IsPlaylistPickerOpen))
        {
            AnimatePlaylistPicker(vm.IsPlaylistPickerOpen, animate: true);
        }
        else if (e.PropertyName == nameof(LibraryViewModel.SelectedArtist) && vm.ActiveSegment == LibrarySegment.Artists)
        {
            AnimateArtistSongsEntrance();
        }
        else if (e.PropertyName == nameof(LibraryViewModel.IsSettingsSelected))
        {
            AnimateSettingsPanel(vm.IsSettingsSelected, animate: true);
        }
        else if (e.PropertyName == nameof(LibraryViewModel.ActiveSettingsTab) && vm.IsSettingsSelected)
        {
            AnimateActiveTabCardsStagger(vm.ActiveSettingsTab);
        }
    }

    private void OnSettingsButtonPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isSettingsButtonPressed = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scaleDur = TimeSpan.FromMilliseconds(BtnPressDurationMs);

        SettingsBtnScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(BtnPressScale, scaleDur) { EasingFunction = ease },
            HandoffBehavior.SnapshotAndReplace);
        SettingsBtnScale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(BtnPressScale, scaleDur) { EasingFunction = ease },
            HandoffBehavior.SnapshotAndReplace);
        SettingsToggleButton.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(BtnPressOpacity, scaleDur) { EasingFunction = ease },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void OnSettingsButtonPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ReleaseSettingsButtonTactile();
    }

    private void OnSettingsButtonMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        ReleaseSettingsButtonTactile();
    }

    private void ReleaseSettingsButtonTactile()
    {
        if (!_isSettingsButtonPressed)
            return;

        _isSettingsButtonPressed = false;
        var bounceEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = BtnReleaseBackAmplitude };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var releaseDur = TimeSpan.FromMilliseconds(BtnReleaseDurationMs);

        SettingsBtnScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1.0, releaseDur) { EasingFunction = bounceEase },
            HandoffBehavior.SnapshotAndReplace);
        SettingsBtnScale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.0, releaseDur) { EasingFunction = bounceEase },
            HandoffBehavior.SnapshotAndReplace);
        SettingsToggleButton.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = fadeEase },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void OnSettingsBackdropMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is LibraryViewModel vm && vm.IsSettingsSelected)
        {
            vm.IsSettingsSelected = false;
            e.Handled = true;
        }
    }

    private BlurEffect EnsureLibraryBlurEffect()
    {
        return _libraryBlurEffect ??= new BlurEffect
        {
            KernelType = KernelType.Gaussian,
            RenderingBias = RenderingBias.Performance,
            Radius = 0.0
        };
    }

    private void AnimateSettingsPanel(bool open, bool animate)
    {
        int version = ++_settingsAnimVersion;
        bool useBlur = ShaderAccelerationService.Instance.UseGpuShaderEffects &&
                       ShaderAccelerationService.Instance.EffectScale > 0.25;
        double targetBlurRadius = Math.Round(BgBlurTargetRadius * ShaderAccelerationService.Instance.EffectScale, 1);

        if (!animate)
        {
            LibraryMainScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            LibraryMainScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _libraryBlurEffect?.BeginAnimation(BlurEffect.RadiusProperty, null);
            SettingsPanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsPanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SettingsPanelTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SettingsOverlayPanel.BeginAnimation(OpacityProperty, null);

            LibraryMainScale.ScaleX = open ? BgRecedeScale : 1.0;
            LibraryMainScale.ScaleY = open ? BgRecedeScale : 1.0;
            if (open && useBlur)
            {
                BlurEffect blur = EnsureLibraryBlurEffect();
                blur.Radius = targetBlurRadius;
                LibraryMainLayer.Effect = blur;
            }
            else
            {
                LibraryMainLayer.Effect = null;
            }
            LibraryMainLayer.IsHitTestVisible = !open;

            SettingsBackdropMask.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            SettingsBackdropMask.IsHitTestVisible = open;

            SettingsPanelScale.ScaleX = open ? 1.0 : SheetCloseEndScale;
            SettingsPanelScale.ScaleY = open ? 1.0 : SheetCloseEndScale;
            SettingsPanelTranslate.Y = open ? 0.0 : SheetCloseEndOffsetY;
            SettingsOverlayPanel.Opacity = open ? 1.0 : 0.0;
            SettingsOverlayPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            SettingsOverlayPanel.IsHitTestVisible = open;
            return;
        }

        if (open)
        {
            ShaderAccelerationService.Instance.NotifyUserInteraction(800);
            bool wasCollapsed = SettingsOverlayPanel.Visibility != Visibility.Visible;
            if (wasCollapsed)
            {
                SettingsOverlayPanel.Opacity = 0.0;
                SettingsPanelScale.ScaleX = SheetOpenStartScale;
                SettingsPanelScale.ScaleY = SheetOpenStartScale;
                SettingsPanelTranslate.Y = SheetOpenStartOffsetY;
            }

            SettingsBackdropMask.Visibility = Visibility.Visible;
            SettingsBackdropMask.IsHitTestVisible = true;
            SettingsOverlayPanel.Visibility = Visibility.Visible;
            SettingsOverlayPanel.IsHitTestVisible = true;
            LibraryMainLayer.IsHitTestVisible = false;

            TimeSpan openDuration = TimeSpan.FromMilliseconds(SettingsOpenDurationMs);
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

            BeginSplineAnimation(LibraryMainScale, ScaleTransform.ScaleXProperty, BgRecedeScale, openDuration);
            BeginSplineAnimation(LibraryMainScale, ScaleTransform.ScaleYProperty, BgRecedeScale, openDuration);

            if (useBlur)
            {
                BlurEffect blur = EnsureLibraryBlurEffect();
                if (wasCollapsed || !ReferenceEquals(LibraryMainLayer.Effect, blur))
                {
                    blur.Radius = 0.0;
                    LibraryMainLayer.Effect = blur;
                }
                var blurIn = new DoubleAnimation(targetBlurRadius, TimeSpan.FromMilliseconds(260)) { EasingFunction = fadeEase };
                ShaderAccelerationService.ConfigureTimeline(blurIn);
                blur.BeginAnimation(BlurEffect.RadiusProperty, blurIn, HandoffBehavior.SnapshotAndReplace);
            }
            else
            {
                LibraryMainLayer.Effect = null;
            }

            BeginSplineAnimation(SettingsPanelScale, ScaleTransform.ScaleXProperty, 1.0, openDuration);
            BeginSplineAnimation(SettingsPanelScale, ScaleTransform.ScaleYProperty, 1.0, openDuration);
            BeginSplineAnimation(SettingsPanelTranslate, TranslateTransform.YProperty, 0.0, openDuration);

            SettingsOverlayPanel.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = fadeEase },
                HandoffBehavior.SnapshotAndReplace);

            if (DataContext is LibraryViewModel vm)
            {
                AnimateActiveTabCardsStagger(vm.ActiveSettingsTab);
            }
        }
        else
        {
            SettingsOverlayPanel.IsHitTestVisible = false;
            SettingsBackdropMask.IsHitTestVisible = false;
            LibraryMainLayer.IsHitTestVisible = true;

            TimeSpan closeDuration = TimeSpan.FromMilliseconds(SettingsCloseDurationMs);
            var closeInEase = new CubicEase { EasingMode = EasingMode.EaseIn };
            var restoreEase = new CubicEase { EasingMode = EasingMode.EaseOut };

            LibraryMainScale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1.0, closeDuration) { EasingFunction = restoreEase },
                HandoffBehavior.SnapshotAndReplace);
            LibraryMainScale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1.0, closeDuration) { EasingFunction = restoreEase },
                HandoffBehavior.SnapshotAndReplace);

            if (_libraryBlurEffect != null && ReferenceEquals(LibraryMainLayer.Effect, _libraryBlurEffect))
            {
                var blurOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = closeInEase };
                ShaderAccelerationService.ConfigureTimeline(blurOut);
                _libraryBlurEffect.BeginAnimation(BlurEffect.RadiusProperty, blurOut, HandoffBehavior.SnapshotAndReplace);
            }

            SettingsPanelScale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(SheetCloseEndScale, closeDuration) { EasingFunction = closeInEase },
                HandoffBehavior.SnapshotAndReplace);
            SettingsPanelScale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(SheetCloseEndScale, closeDuration) { EasingFunction = closeInEase },
                HandoffBehavior.SnapshotAndReplace);
            SettingsPanelTranslate.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(SheetCloseEndOffsetY, closeDuration) { EasingFunction = closeInEase },
                HandoffBehavior.SnapshotAndReplace);

            var panelFadeOut = new DoubleAnimation(0.0, closeDuration) { EasingFunction = closeInEase };
            panelFadeOut.Completed += (_, _) =>
            {
                if (version == _settingsAnimVersion)
                {
                    _libraryBlurEffect?.BeginAnimation(BlurEffect.RadiusProperty, null);
                    LibraryMainLayer.Effect = null;
                    SettingsOverlayPanel.Visibility = Visibility.Collapsed;
                    SettingsBackdropMask.Visibility = Visibility.Collapsed;
                }
            };
            SettingsOverlayPanel.BeginAnimation(OpacityProperty, panelFadeOut, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void AnimateActiveTabCardsStagger(int tabIndex)
    {
        Border[] cards = tabIndex switch
        {
            1 => [PlayerSettingsCard1, PlayerSettingsCard2],
            2 => [SoftwareSettingsCard1, SoftwareSettingsCard2, SoftwareSettingsCard3, SoftwareSettingsCard4],
            _ => [LibSettingsCard1, LibSettingsCard2, LibSettingsCard3]
        };

        TimeSpan cardDuration = TimeSpan.FromMilliseconds(CardEntranceDurationMs);
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (int i = 0; i < cards.Length; i++)
        {
            Border card = cards[i];
            if (card.RenderTransform is not TranslateTransform translate)
                continue;

            TimeSpan beginDelay = TimeSpan.FromMilliseconds(35 + i * CardStaggerStepMs);

            card.BeginAnimation(OpacityProperty, null);
            card.Opacity = 0.0;
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = CardEntranceOffsetY;

            var slideUp = new DoubleAnimationUsingKeyFrames();
            slideUp.BeginTime = beginDelay;
            slideUp.KeyFrames.Add(new SplineDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(cardDuration), IosDecelSpline));
            translate.BeginAnimation(TranslateTransform.YProperty, slideUp, HandoffBehavior.SnapshotAndReplace);

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                BeginTime = beginDelay,
                EasingFunction = fadeEase
            };
            card.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static void BeginSplineAnimation(
        Animatable target,
        DependencyProperty property,
        double targetValue,
        TimeSpan duration)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(targetValue, KeyTime.FromTimeSpan(duration), IosDecelSpline));
        ShaderAccelerationService.ConfigureTimeline(anim);
        target.BeginAnimation(property, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnSegmentButtonsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        LibrarySegment seg = DataContext is LibraryViewModel vm ? vm.ActiveSegment : _lastSegment;
        AnimateSegmentIndicator(seg, animate: false);
    }

    private System.Windows.Controls.Button? GetSegmentButton(LibrarySegment segment) => segment switch
    {
        LibrarySegment.All => SegmentBtn0,
        LibrarySegment.Playlists => SegmentBtn1,
        LibrarySegment.Artists => SegmentBtn2,
        LibrarySegment.Albums => SegmentBtn3,
        _ => SegmentBtn0
    };

    private void AnimateSegmentIndicator(LibrarySegment segment, bool animate)
    {
        System.Windows.Controls.Button? targetBtn = GetSegmentButton(segment);
        double targetX = (int)segment * 72.0;
        double targetWidth = 72.0;

        if (targetBtn != null && SegmentButtonsPanel != null && targetBtn.ActualWidth > 0)
        {
            try
            {
                targetX = targetBtn.TranslatePoint(new System.Windows.Point(0, 0), SegmentButtonsPanel).X;
                targetWidth = targetBtn.ActualWidth;
            }
            catch
            {
                // Fallback before visual tree attachment completes.
            }
        }

        SegmentIndicator.Width = targetWidth;
        if (!animate)
        {
            SegmentSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            SegmentSlideScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SegmentSlideTransform.X = targetX;
            SegmentSlideScale.ScaleX = 1.0;
            return;
        }

        TimeSpan slideDur = TimeSpan.FromMilliseconds(280);
        BeginSplineAnimation(SegmentSlideTransform, TranslateTransform.XProperty, targetX, slideDur);

        var stretch = new DoubleAnimationUsingKeyFrames();
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(slideDur))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 }
        });
        SegmentSlideScale.BeginAnimation(ScaleTransform.ScaleXProperty, stretch, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimateLibraryContentTransition(int direction)
    {
        double startX = direction >= 0 ? 26.0 : -26.0;
        TimeSpan dur = TimeSpan.FromMilliseconds(260);
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        LibraryContentTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        LibraryContentTranslate.X = startX;
        BeginSplineAnimation(LibraryContentTranslate, TranslateTransform.XProperty, 0.0, dur);

        LibraryContentViewport.BeginAnimation(OpacityProperty, null);
        LibraryContentViewport.Opacity = 0.25;
        LibraryContentViewport.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = fadeEase },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimatePlaylistContentTransition(int direction)
    {
        ShaderAccelerationService.Instance.NotifyUserInteraction(400);
        double startX = direction >= 0 ? 22.0 : -22.0;
        TimeSpan slideDur = TimeSpan.FromMilliseconds(240);
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        SongListTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        SongListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        SongListTranslate.X = startX;
        SongListTranslate.Y = 0.0;
        BeginSplineAnimation(SongListTranslate, TranslateTransform.XProperty, 0.0, slideDur);

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = fadeEase };
        ShaderAccelerationService.ConfigureTimeline(fadeIn);
        SongListTransitionHost.BeginAnimation(OpacityProperty, null);
        SongListTransitionHost.Opacity = 0.22;
        SongListTransitionHost.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnPlaylistSongsAddedRequested(object? sender, EventArgs e)
    {
        ShaderAccelerationService.Instance.NotifyUserInteraction(400);
        TimeSpan dur = TimeSpan.FromMilliseconds(240);
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        SongListTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        SongListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        SongListTranslate.X = 0.0;
        SongListTranslate.Y = 12.0;
        BeginSplineAnimation(SongListTranslate, TranslateTransform.YProperty, 0.0, dur);

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = fadeEase };
        ShaderAccelerationService.ConfigureTimeline(fadeIn);
        SongListTransitionHost.BeginAnimation(OpacityProperty, null);
        SongListTransitionHost.Opacity = 0.50;
        SongListTransitionHost.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimatePlaylistPicker(bool open, bool animate)
    {
        int version = ++_pickerAnimVersion;

        if (!animate)
        {
            PlaylistPickerScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PlaylistPickerScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PlaylistPickerTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            PlaylistPickerPanel.BeginAnimation(OpacityProperty, null);

            PlaylistPickerScale.ScaleX = open ? 1.0 : 0.93;
            PlaylistPickerScale.ScaleY = open ? 1.0 : 0.93;
            PlaylistPickerTranslate.Y = open ? 0.0 : 18.0;
            PlaylistPickerPanel.Opacity = open ? 1.0 : 0.0;
            PlaylistPickerPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            PlaylistPickerPanel.IsHitTestVisible = open;
            PlaylistPickerBackdrop.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            PlaylistPickerBackdrop.IsHitTestVisible = open;
            return;
        }

        if (open)
        {
            ShaderAccelerationService.Instance.NotifyUserInteraction(500);
            bool wasCollapsed = PlaylistPickerPanel.Visibility != Visibility.Visible;
            if (wasCollapsed)
            {
                PlaylistPickerPanel.Opacity = 0.0;
                PlaylistPickerScale.ScaleX = 0.93;
                PlaylistPickerScale.ScaleY = 0.93;
                PlaylistPickerTranslate.Y = 18.0;
            }

            PlaylistPickerBackdrop.Visibility = Visibility.Visible;
            PlaylistPickerBackdrop.IsHitTestVisible = true;
            PlaylistPickerPanel.Visibility = Visibility.Visible;
            PlaylistPickerPanel.IsHitTestVisible = true;

            TimeSpan openDuration = TimeSpan.FromMilliseconds(260);
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

            BeginSplineAnimation(PlaylistPickerScale, ScaleTransform.ScaleXProperty, 1.0, openDuration);
            BeginSplineAnimation(PlaylistPickerScale, ScaleTransform.ScaleYProperty, 1.0, openDuration);
            BeginSplineAnimation(PlaylistPickerTranslate, TranslateTransform.YProperty, 0.0, openDuration);

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = fadeEase };
            ShaderAccelerationService.ConfigureTimeline(fadeIn);
            PlaylistPickerPanel.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            PlaylistPickerPanel.IsHitTestVisible = false;
            PlaylistPickerBackdrop.IsHitTestVisible = false;

            TimeSpan closeDuration = TimeSpan.FromMilliseconds(180);
            var closeEase = new CubicEase { EasingMode = EasingMode.EaseIn };

            var scaleXOut = new DoubleAnimation(0.95, closeDuration) { EasingFunction = closeEase };
            var scaleYOut = new DoubleAnimation(0.95, closeDuration) { EasingFunction = closeEase };
            var slideOut = new DoubleAnimation(12.0, closeDuration) { EasingFunction = closeEase };
            var fadeOut = new DoubleAnimation(0.0, closeDuration) { EasingFunction = closeEase };
            ShaderAccelerationService.ConfigureTimeline(scaleXOut);
            ShaderAccelerationService.ConfigureTimeline(scaleYOut);
            ShaderAccelerationService.ConfigureTimeline(slideOut);
            ShaderAccelerationService.ConfigureTimeline(fadeOut);

            fadeOut.Completed += (_, _) =>
            {
                if (version == _pickerAnimVersion)
                {
                    PlaylistPickerPanel.Visibility = Visibility.Collapsed;
                    PlaylistPickerBackdrop.Visibility = Visibility.Collapsed;
                    if (DataContext is LibraryViewModel vm)
                    {
                        vm.ClearPickerItemsIfClosed();
                    }
                }
            };

            PlaylistPickerScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXOut, HandoffBehavior.SnapshotAndReplace);
            PlaylistPickerScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYOut, HandoffBehavior.SnapshotAndReplace);
            PlaylistPickerTranslate.BeginAnimation(TranslateTransform.YProperty, slideOut, HandoffBehavior.SnapshotAndReplace);
            PlaylistPickerPanel.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void AnimateArtistSongsEntrance()
    {
        TimeSpan dur = TimeSpan.FromMilliseconds(200);
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        ArtistSongsTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ArtistSongsTranslate.X = 14.0;
        BeginSplineAnimation(ArtistSongsTranslate, TranslateTransform.XProperty, 0.0, dur);

        ArtistSongsCard.BeginAnimation(OpacityProperty, null);
        ArtistSongsCard.Opacity = 0.45;
        ArtistSongsCard.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(1.0, dur) { EasingFunction = fadeEase },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && WindowDragHelper.CanDragFromSource(e.OriginalSource))
        {
            DragWindowRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => MinimizeRequested?.Invoke(this, EventArgs.Empty);

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
        => MaximizeRequested?.Invoke(this, EventArgs.Empty);

    private void OnCloseClick(object sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnArtistItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe &&
            fe.DataContext is ArtistGroup artist &&
            DataContext is LibraryViewModel vm)
        {
            vm.SelectArtistCommand.Execute(artist);
        }
    }

    private void OnScrollToSongRequested(object? sender, LibrarySong song)
    {
        if (DataContext is not LibraryViewModel vm)
            return;

        if (vm.IsTwoColumnLayout)
        {
            SongRowPair? row = vm.DisplayedSongRows.FirstOrDefault(r =>
                ReferenceEquals(r.Left, song) || ReferenceEquals(r.Right, song));
            if (row != null)
            {
                UiScrollHelper.ScrollItemToCenter(SongsListBox, vm.DisplayedSongRows, row);
            }
            return;
        }

        UiScrollHelper.ScrollItemToCenter(SongsListBox, vm.DisplayedSongs, song);
    }

    private void OnSongCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe ||
            fe.DataContext is not LibrarySong song ||
            DataContext is not LibraryViewModel vm)
        {
            return;
        }

        if (vm.IsMultiSelectMode)
        {
            vm.ToggleSongSelection(song);
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2)
        {
            vm.PlaySongAndReturnCommand.Execute(song);
            e.Handled = true;
        }
    }

    private void OnPickerBackdropMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is LibraryViewModel vm && vm.IsPlaylistPickerOpen)
        {
            vm.ClosePlaylistPickerCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPickerRowMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe &&
            fe.DataContext is PlaylistPickerItem item &&
            DataContext is LibraryViewModel vm)
        {
            vm.TogglePickerItem(item);
            e.Handled = true;
        }
    }

    private void OnBatchAddToPlaylistClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button || DataContext is not LibraryViewModel vm)
            return;

        if (!vm.HasSelectedSongs)
            return;

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("GlowContextMenuStyle"),
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top
        };

        var itemStyle = (Style)FindResource("GlowMenuItemStyle");
        if (vm.Playlists.Count == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = Services.LocalizationService.Instance.GetString("StrCommon_NoCustomPlaylist"),
                IsEnabled = false,
                Style = itemStyle
            });
            var createItem = new MenuItem
            {
                Header = Services.LocalizationService.Instance.GetString("StrCommon_NewPlaylistEllipsis"),
                Style = itemStyle
            };
            createItem.Click += (_, _) =>
            {
                vm.ExitMultiSelectMode();
                vm.BeginCreatePlaylistCommand.Execute(null);
            };
            menu.Items.Add(createItem);
        }
        else
        {
            foreach (CustomPlaylist playlist in vm.Playlists)
            {
                CustomPlaylist targetPlaylist = playlist;
                var sub = new MenuItem
                {
                    Header = $"{playlist.Name}（{playlist.SongPaths.Count}）",
                    Style = itemStyle
                };
                sub.Click += (_, _) => vm.AddSelectedSongsToPlaylist(targetPlaylist);
                menu.Items.Add(sub);
            }
        }

        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void OnArtistSongsDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.ListBox lb &&
            lb.SelectedItem is LibrarySong song &&
            DataContext is LibraryViewModel vm)
        {
            vm.PlaySongAndReturnCommand.Execute(song);
        }
    }

    private void OnNewPlaylistKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm)
            return;

        if (e.Key == Key.Enter)
        {
            vm.ConfirmCreatePlaylistCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelCreatePlaylistCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPresetNameKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm)
            return;

        if (e.Key == Key.Enter)
        {
            vm.SettingsPanel.ConfirmSaveCustomPresetCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.SettingsPanel.CancelSaveCustomPresetCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSongRowContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement row ||
            row.DataContext is not LibrarySong song ||
            DataContext is not LibraryViewModel vm ||
            row.ContextMenu is not ContextMenu menu)
        {
            return;
        }

        MenuItem? multiSelectItem = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(m => string.Equals(m.Tag?.ToString(), "MultiSelect", StringComparison.Ordinal));
        if (multiSelectItem != null)
        {
            multiSelectItem.Header = Services.LocalizationService.Instance.GetString(vm.IsMultiSelectMode ? "StrMenu_ExitMultiSelect" : "StrMenu_MultiSelect");
        }

        MenuItem? deleteItem = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(m => string.Equals(m.Tag?.ToString(), "DeleteSong", StringComparison.Ordinal));
        if (deleteItem != null)
        {
            bool batch = vm.IsMultiSelectMode && song.IsMultiSelected && vm.SelectedSongCount > 1;
            string baseText = Services.LocalizationService.Instance.GetString(vm.IsInPlaylistView ? "StrMenu_RemoveFromPlaylist" : "StrMenu_DeleteSong");
            deleteItem.Header = batch ? Services.LocalizationService.Instance.Format("StrMenu_DeleteBatchFmt", baseText, vm.SelectedSongCount) : baseText;
            deleteItem.ToolTip = vm.MultiSelectDeleteTooltip;
        }

        MenuItem? addToPlaylistItem = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(m => string.Equals(m.Tag?.ToString(), "AddToPlaylist", StringComparison.Ordinal));
        if (addToPlaylistItem == null)
            return;

        addToPlaylistItem.Items.Clear();
        if (vm.Playlists.Count == 0)
        {
            var emptyItem = new MenuItem
            {
                Header = Services.LocalizationService.Instance.GetString("StrCommon_NoCustomPlaylist"),
                IsEnabled = false,
                Style = (Style)FindResource("GlowMenuItemStyle")
            };
            addToPlaylistItem.Items.Add(emptyItem);
            return;
        }

        var itemStyle = (Style)FindResource("GlowMenuItemStyle");
        foreach (CustomPlaylist playlist in vm.Playlists)
        {
            var sub = new MenuItem
            {
                Header = playlist.Name,
                Style = itemStyle
            };
            CustomPlaylist targetPlaylist = playlist;
            sub.Click += (_, _) =>
            {
                if (vm.IsMultiSelectMode && song.IsMultiSelected && vm.SelectedSongCount > 1)
                {
                    vm.AddSelectedSongsToPlaylist(targetPlaylist);
                }
                else
                {
                    vm.AddSongToPlaylist(targetPlaylist, song);
                }
            };
            addToPlaylistItem.Items.Add(sub);
        }
    }
}
