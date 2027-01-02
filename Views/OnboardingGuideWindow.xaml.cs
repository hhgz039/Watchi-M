using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WatchiM.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace WatchiM.Views;

/// <summary>
/// Lightweight, theme-aware Liquid Glass popup card that guides first-time users step by step.
/// </summary>
public partial class OnboardingGuideWindow : Window
{
    private readonly ThemeService? _themeService;
    private double _currentProgressFraction;

    public event EventHandler? NextRequested;
    public event EventHandler? PreviousRequested;
    public event EventHandler? SkipRequested;

    public OnboardingGuideWindow(ThemeService? themeService = null)
    {
        _themeService = themeService;
        _themeService?.AttachToElement(this);
        InitializeComponent();
        Closed += OnWindowClosed;
    }

    public void DisplayStep(int index, int total, string scope, string title, string description, bool animate)
    {
        StepCounterText.Text = $"{index + 1} / {total}";
        StepScopeText.Text = scope;
        StepTitleText.Text = title;
        StepDescriptionText.Text = description;

        PrevButton.IsEnabled = index > 0;
        PrevButton.Opacity = index > 0 ? 1.0 : 0.42;

        bool isLast = index >= total - 1;
        NextButton.Content = Services.LocalizationService.Instance.GetString(isLast ? "StrGuide_Done" : "StrGuide_Next");
        SkipButton.Visibility = isLast ? Visibility.Collapsed : Visibility.Visible;

        _currentProgressFraction = total > 0 ? Math.Clamp((index + 1) / (double)total, 0.0, 1.0) : 1.0;
        UpdateProgressWidth(animate);

        if (animate && IsVisible)
        {
            ContentStack.BeginAnimation(OpacityProperty, null);
            ContentTranslate.BeginAnimation(TranslateTransform.YProperty, null);

            ContentStack.Opacity = 0.25;
            ContentTranslate.Y = 6.0;

            var fade = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var slide = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            ShaderAccelerationService.ConfigureTimeline(fade);
            ShaderAccelerationService.ConfigureTimeline(slide);

            ContentStack.BeginAnimation(OpacityProperty, fade);
            ContentTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    private void UpdateProgressWidth(bool animate)
    {
        // Card width 320 - outer margin 16 - card padding 32 = 272 track width.
        double trackWidth = CardRoot.ActualWidth > 60 ? Math.Max(100.0, CardRoot.ActualWidth - 32.0) : 272.0;
        double targetW = Math.Max(10.0, trackWidth * _currentProgressFraction);

        if (animate && IsVisible)
        {
            var anim = new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            ShaderAccelerationService.ConfigureTimeline(anim);
            ProgressFill.BeginAnimation(WidthProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            ProgressFill.BeginAnimation(WidthProperty, null);
            ProgressFill.Width = targetW;
        }
    }

    /// <summary>
    /// Anchors the guide card tightly next to the active control/region, accounting for
    /// invisible shadow margins (MainWindow ~16px, PanelWindow ~14px, GuideWindow ~8px)
    /// so the visible gap stays a crisp ~8px.
    /// </summary>
    public void PositionAtAnchor(Rect targetBounds, string anchorZone, Rect? elementBounds = null)
    {
        Rect workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 10 ? ActualWidth : 320.0;
        double h = ActualHeight > 10 ? ActualHeight : 194.0;

        double desiredLeft;
        double desiredTop;

        switch (anchorZone)
        {
            case "vinyl":
                // Sit directly beside/under the actual vinyl element (never cover the disc itself).
                if (elementBounds is Rect vb)
                {
                    if (vb.Right + 6 + w <= workArea.Right)
                    {
                        desiredLeft = vb.Right + 6;
                        desiredTop = vb.Top + (vb.Height - h) * 0.5;
                    }
                    else if (vb.Bottom + 4 + h <= workArea.Bottom)
                    {
                        desiredLeft = vb.Left;
                        desiredTop = vb.Bottom + 4;
                    }
                    else
                    {
                        desiredLeft = vb.Left;
                        desiredTop = vb.Top - h - 4;
                    }
                }
                else
                {
                    desiredLeft = targetBounds.Left + 260;
                    desiredTop = targetBounds.Top + (targetBounds.Height - h) * 0.5;
                }
                break;

            case "player-controls":
                // Hug directly beside or right above the actual transport buttons — NEVER jump far up to the desktop icons!
                if (elementBounds is Rect cb)
                {
                    if (cb.Right + 6 + w <= workArea.Right)
                    {
                        // Right beside the volume/settings buttons, vertically aligned with the control bar.
                        desiredLeft = cb.Right + 6;
                        desiredTop = cb.Bottom - h + 6;
                    }
                    else if (cb.Bottom + 4 + h <= workArea.Bottom)
                    {
                        desiredLeft = cb.Left;
                        desiredTop = cb.Bottom + 4;
                    }
                    else
                    {
                        // Directly above the transport bar with only ~6px gap (right next to the buttons!).
                        desiredLeft = cb.Left;
                        desiredTop = cb.Top - h - 2;
                    }
                }
                else
                {
                    desiredLeft = targetBounds.Left + Math.Max(12, targetBounds.Width - w - 16);
                    desiredTop = targetBounds.Bottom - h - 8;
                }
                break;

            case "lib-import":
                // Directly under the "+ 添加文件夹" button in the top-right header.
                desiredLeft = targetBounds.Right - w - 96;
                desiredTop = targetBounds.Top + 56;
                break;

            case "lib-theme":
                // Directly under the "云璃 / 墨璃" theme toggle in the top header.
                desiredLeft = targetBounds.Right - w - 216;
                desiredTop = targetBounds.Top + 56;
                break;

            case "lib-settings-layout":
                // Keep the entire bottom row ("音乐库排列" + "软件透明度") 100% uncovered and clickable!
                // Place cleanly right above that row on the left/right, or just below the window if there is room.
                if (targetBounds.Bottom + 4 + h <= workArea.Bottom)
                {
                    desiredLeft = targetBounds.Left + 36;
                    desiredTop = targetBounds.Bottom + 4;
                }
                else
                {
                    desiredLeft = targetBounds.Left + (targetBounds.Width - w) * 0.5;
                    desiredTop = targetBounds.Bottom - h - 186;
                }
                break;

            case "lib-settings-software":
                // Snug inside the lower area of the Software Settings sheet (cards are in the upper half).
                desiredLeft = targetBounds.Left + (targetBounds.Width - w) * 0.5;
                desiredTop = targetBounds.Bottom - h - 20;
                break;

            case "panel-eq":
            case "panel-lyrics":
                desiredLeft = targetBounds.Right - 14;
                desiredTop = targetBounds.Top + 82;
                if (desiredLeft + w > workArea.Right)
                    desiredLeft = targetBounds.Left - w + 14;
                break;

            case "panel-vinyl":
                desiredLeft = targetBounds.Right - 14;
                desiredTop = targetBounds.Top + 170;
                if (desiredLeft + w > workArea.Right)
                    desiredLeft = targetBounds.Left - w + 14;
                break;

            case "panel-speed":
                desiredLeft = targetBounds.Right - 14;
                desiredTop = targetBounds.Top + 235;
                if (desiredLeft + w > workArea.Right)
                    desiredLeft = targetBounds.Left - w + 14;
                break;

            case "panel-spindle":
                desiredLeft = targetBounds.Right - 14;
                desiredTop = targetBounds.Top + 290;
                if (desiredLeft + w > workArea.Right)
                    desiredLeft = targetBounds.Left - w + 14;
                break;

            default:
                desiredLeft = targetBounds.Left + (targetBounds.Width - w) * 0.5;
                desiredTop = targetBounds.Bottom - 16;
                break;
        }

        Left = Math.Clamp(desiredLeft, workArea.Left + 4, Math.Max(workArea.Left + 4, workArea.Right - w - 4));
        Top = Math.Clamp(desiredTop, workArea.Top + 4, Math.Max(workArea.Top + 4, workArea.Bottom - h - 4));
    }

    private void OnNextClick(object sender, RoutedEventArgs e) => NextRequested?.Invoke(this, EventArgs.Empty);
    private void OnPrevClick(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke(this, EventArgs.Empty);
    private void OnSkipClick(object sender, RoutedEventArgs e) => SkipRequested?.Invoke(this, EventArgs.Empty);

    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        if (!WindowDragHelper.CanDragFromSource(e.OriginalSource))
            return;

        WindowDragHelper.SafeDragMove(this);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SkipRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Right)
        {
            NextRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Key.Left && PrevButton.IsEnabled)
        {
            PreviousRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _themeService?.DetachFromElement(this);
    }
}
