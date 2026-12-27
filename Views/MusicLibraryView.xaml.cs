using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private const double BgMaskMaxOpacity = 0.18;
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

    private Window? _hostWindow;
    private bool _isSettingsButtonPressed;
    private int _settingsAnimVersion;
    private LibrarySegment _lastSegment = LibrarySegment.All;
    private AlbumGroup? _lastSelectedAlbum;

    public MusicLibraryView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private static KeySpline CreateFrozenSpline(double x1, double y1, double x2, double y2)
    {
        var spline = new KeySpline(x1, y1, x2, y2);
        spline.Freeze();
        return spline;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Window? host = Window.GetWindow(this);
        if (!ReferenceEquals(host, _hostWindow))
        {
            DetachHostKeyHook();
            _hostWindow = host;
            if (_hostWindow != null)
            {
                _hostWindow.PreviewKeyDown += OnHostWindowPreviewKeyDown;
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHostKeyHook();
    }

    private void DetachHostKeyHook()
    {
        if (_hostWindow != null)
        {
            _hostWindow.PreviewKeyDown -= OnHostWindowPreviewKeyDown;
            _hostWindow = null;
        }
    }

    private void OnHostWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsVisible || DataContext is not LibraryViewModel vm)
            return;

        if (vm.IsPlaylistPickerOpen)
        {
            vm.ClosePlaylistPickerCommand.Execute(null);
            e.Handled = true;
        }
        else if (vm.IsMultiSelectMode)
        {
            vm.ExitMultiSelectMode();
            e.Handled = true;
        }
        else if (vm.IsSettingsSelected)
        {
            vm.IsSettingsSelected = false;
            e.Handled = true;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is LibraryViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
            oldVm.ScrollToSongRequested -= OnScrollToSongRequested;
        }
        if (e.NewValue is LibraryViewModel newVm)
        {
            newVm.PropertyChanged += OnViewModelPropertyChanged;
            newVm.ScrollToSongRequested += OnScrollToSongRequested;
            _lastSegment = newVm.ActiveSegment;
            _lastSelectedAlbum = newVm.SelectedAlbum;
            AnimateSegmentIndicator(newVm.ActiveSegment, animate: false);
            AnimateSettingsPanel(newVm.IsSettingsSelected, animate: false);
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

    private void AnimateSettingsPanel(bool open, bool animate)
    {
        int version = ++_settingsAnimVersion;

        if (!animate)
        {
            LibraryMainScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            LibraryMainScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SettingsBackdropMask.BeginAnimation(OpacityProperty, null);
            SettingsPanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsPanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SettingsPanelTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SettingsOverlayPanel.BeginAnimation(OpacityProperty, null);

            LibraryMainScale.ScaleX = open ? BgRecedeScale : 1.0;
            LibraryMainScale.ScaleY = open ? BgRecedeScale : 1.0;
            LibraryMainLayer.IsHitTestVisible = !open;

            SettingsBackdropMask.Opacity = open ? BgMaskMaxOpacity : 0.0;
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
                SettingsBackdropMask.Opacity = 0.0;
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

            SettingsBackdropMask.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(BgMaskMaxOpacity, openDuration) { EasingFunction = fadeEase },
                HandoffBehavior.SnapshotAndReplace);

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

            SettingsBackdropMask.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0.0, closeDuration) { EasingFunction = closeInEase },
                HandoffBehavior.SnapshotAndReplace);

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
            2 => [SoftwareSettingsCard1, SoftwareSettingsCard2],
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

    private void AnimateSegmentIndicator(LibrarySegment segment, bool animate)
    {
        double targetX = (int)segment * 72.0;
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
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)))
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
                Header = "（暂无自建歌单）",
                IsEnabled = false,
                Style = itemStyle
            });
            var createItem = new MenuItem
            {
                Header = "+ 新建歌单...",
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

        MenuItem? addToPlaylistItem = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(m => string.Equals(m.Header?.ToString(), "添加到歌单", StringComparison.Ordinal));
        if (addToPlaylistItem == null)
            return;

        addToPlaylistItem.Items.Clear();
        if (vm.Playlists.Count == 0)
        {
            var emptyItem = new MenuItem
            {
                Header = "（暂无自建歌单）",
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
