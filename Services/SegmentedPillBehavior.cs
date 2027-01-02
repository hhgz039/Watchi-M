using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Border = System.Windows.Controls.Border;
using Panel = System.Windows.Controls.Panel;
using Point = System.Windows.Point;
using RadioButton = System.Windows.Controls.RadioButton;

namespace WatchiM.Services;

/// <summary>
/// Attached behavior for segmented pill containers that animates an active indicator pill
/// smoothly between checked RadioButtons.
/// </summary>
public static class SegmentedPillBehavior
{
    private static readonly KeySpline IosDecelSpline = CreateFrozenSpline(0.22, 1.0, 0.36, 1.0);
    private static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(150);

    public static readonly DependencyProperty IsSlideHostProperty =
        DependencyProperty.RegisterAttached(
            "IsSlideHost",
            typeof(bool),
            typeof(SegmentedPillBehavior),
            new PropertyMetadata(false, OnIsSlideHostChanged));

    private static readonly DependencyProperty ControllerProperty =
        DependencyProperty.RegisterAttached(
            "Controller",
            typeof(PillSlideController),
            typeof(SegmentedPillBehavior),
            new PropertyMetadata(null));

    public static bool GetIsSlideHost(DependencyObject obj) => (bool)obj.GetValue(IsSlideHostProperty);

    public static void SetIsSlideHost(DependencyObject obj, bool value) => obj.SetValue(IsSlideHostProperty, value);

    private static KeySpline CreateFrozenSpline(double x1, double y1, double x2, double y2)
    {
        var spline = new KeySpline(x1, y1, x2, y2);
        spline.Freeze();
        return spline;
    }

    private static void OnIsSlideHostChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not System.Windows.Controls.Grid grid)
            return;

        if ((bool)e.NewValue)
        {
            if (grid.GetValue(ControllerProperty) is null)
            {
                var controller = new PillSlideController(grid);
                grid.SetValue(ControllerProperty, controller);
                controller.Attach();
            }
        }
        else if (grid.GetValue(ControllerProperty) is PillSlideController existing)
        {
            existing.Detach();
            grid.ClearValue(ControllerProperty);
        }
    }

    private sealed class PillSlideController
    {
        private const int MaxLayoutRetries = 10;

        private readonly System.Windows.Controls.Grid _grid;
        private readonly RoutedEventHandler _checkedHandler;
        private Border? _indicator;
        private TranslateTransform? _translate;
        private RadioButton? _lastRadio;
        private bool _hasPlaced;
        private bool _pendingDispatch;
        private bool _pendingAnimate;
        private bool _detached;
        private int _layoutRetryCount;

        public PillSlideController(System.Windows.Controls.Grid grid)
        {
            _grid = grid;
            _checkedHandler = OnRadioChecked;
        }

        public void Attach()
        {
            _detached = false;
            _grid.Loaded += OnLoaded;
            _grid.IsVisibleChanged += OnIsVisibleChanged;
            _grid.SizeChanged += OnSizeChanged;
            _grid.AddHandler(ToggleButton.CheckedEvent, _checkedHandler);

            if (_grid.IsLoaded)
            {
                EnsureIndicator();
                SyncToCheckedRadio(allowAnimate: false);
            }
        }

        public void Detach()
        {
            _detached = true;
            _pendingDispatch = false;
            _pendingAnimate = false;
            _layoutRetryCount = 0;

            _grid.Loaded -= OnLoaded;
            _grid.IsVisibleChanged -= OnIsVisibleChanged;
            _grid.SizeChanged -= OnSizeChanged;
            _grid.RemoveHandler(ToggleButton.CheckedEvent, _checkedHandler);

            if (_indicator != null)
            {
                _grid.Children.Remove(_indicator);
                _indicator = null;
            }
            _translate = null;
            _lastRadio = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_detached)
                return;

            _layoutRetryCount = 0;
            EnsureIndicator();
            SyncToCheckedRadio(allowAnimate: false);
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_detached)
                return;

            if ((bool)e.NewValue)
            {
                _layoutRetryCount = 0;
                EnsureIndicator();
                RequestSync(allowAnimate: false);
            }
            else
            {
                // Reset placement when host becomes hidden so next reveal snaps cleanly instead of flying from old coords.
                _hasPlaced = false;
                _lastRadio = null;
            }
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_detached)
                return;

            if (_grid.IsVisible)
            {
                _layoutRetryCount = 0;
                SyncToCheckedRadio(allowAnimate: false);
            }
        }

        private void OnRadioChecked(object sender, RoutedEventArgs e)
        {
            if (_detached)
                return;

            if (!_grid.IsVisible)
            {
                _hasPlaced = false;
                return;
            }

            _layoutRetryCount = 0;
            RequestSync(allowAnimate: _hasPlaced);
        }

        private void EnsureIndicator()
        {
            if (_detached || _indicator is not null)
                return;

            foreach (UIElement child in _grid.Children)
            {
                if (child is Panel panel)
                {
                    Panel.SetZIndex(panel, 1);
                }
            }

            _translate = new TranslateTransform();
            _indicator = new Border
            {
                CornerRadius = new CornerRadius(13),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                RenderTransform = _translate,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 6,
                    ShadowDepth = 1,
                    Color = System.Windows.Media.Color.FromRgb(0x04, 0x06, 0x0B),
                    Opacity = 0.14
                }
            };
            _indicator.SetResourceReference(Border.BackgroundProperty, "SegmentActiveBrush");
            Panel.SetZIndex(_indicator, 0);
            _grid.Children.Insert(0, _indicator);
        }

        private void RequestSync(bool allowAnimate)
        {
            if (_detached)
                return;

            _pendingAnimate |= allowAnimate;
            if (_pendingDispatch)
                return;

            _pendingDispatch = true;
            _grid.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_detached)
                    return;

                bool animate = _pendingAnimate;
                _pendingDispatch = false;
                _pendingAnimate = false;
                SyncToCheckedRadio(animate);
            });
        }

        private RadioButton? FindCheckedRadio()
        {
            foreach (UIElement child in _grid.Children)
            {
                if (child is Panel itemsPanel)
                {
                    foreach (UIElement item in itemsPanel.Children)
                    {
                        if (item is RadioButton rb && rb.IsChecked == true)
                        {
                            return rb;
                        }
                    }
                }
                else if (child is RadioButton directRb && directRb.IsChecked == true)
                {
                    return directRb;
                }
            }
            return null;
        }

        private void SyncToCheckedRadio(bool allowAnimate)
        {
            if (_detached)
                return;

            EnsureIndicator();
            if (_indicator is null || _translate is null)
                return;

            RadioButton? target = FindCheckedRadio();
            if (target is null)
            {
                _indicator.Visibility = Visibility.Collapsed;
                _hasPlaced = false;
                _lastRadio = null;
                return;
            }

            if (!_grid.IsVisible || !target.IsVisible || target.ActualWidth <= 0 || target.ActualHeight <= 0)
            {
                if (_grid.IsVisible && _layoutRetryCount < MaxLayoutRetries)
                {
                    _layoutRetryCount++;
                    RequestSync(allowAnimate);
                }
                else
                {
                    _indicator.Visibility = Visibility.Collapsed;
                }
                return;
            }

            _layoutRetryCount = 0;

            Point origin = target.TranslatePoint(new Point(0, 0), _grid);
            double targetX = origin.X;
            double targetW = target.ActualWidth;

            if (double.IsNaN(targetX) || double.IsInfinity(targetX) || targetW <= 0)
                return;

            _indicator.CornerRadius = new CornerRadius(Math.Max(10.0, target.ActualHeight * 0.5));
            _indicator.Visibility = Visibility.Visible;

            bool shouldAnimate = allowAnimate && _hasPlaced && !ReferenceEquals(target, _lastRadio);
            if (!shouldAnimate)
            {
                _translate.BeginAnimation(TranslateTransform.XProperty, null);
                _indicator.BeginAnimation(FrameworkElement.WidthProperty, null);
                _translate.X = targetX;
                _indicator.Width = targetW;
            }
            else
            {
                if (double.IsNaN(_indicator.Width) || _indicator.Width <= 0)
                {
                    _indicator.Width = _indicator.ActualWidth > 0 ? _indicator.ActualWidth : targetW;
                }

                var moveAnim = new DoubleAnimationUsingKeyFrames();
                moveAnim.KeyFrames.Add(new SplineDoubleKeyFrame(targetX, KeyTime.FromTimeSpan(SlideDuration), IosDecelSpline));
                _translate.BeginAnimation(TranslateTransform.XProperty, moveAnim, HandoffBehavior.SnapshotAndReplace);

                var widthAnim = new DoubleAnimationUsingKeyFrames();
                widthAnim.KeyFrames.Add(new SplineDoubleKeyFrame(targetW, KeyTime.FromTimeSpan(SlideDuration), IosDecelSpline));
                _indicator.BeginAnimation(FrameworkElement.WidthProperty, widthAnim, HandoffBehavior.SnapshotAndReplace);
            }

            _hasPlaced = true;
            _lastRadio = target;
        }
    }
}
