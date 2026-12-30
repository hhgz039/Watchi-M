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
    private readonly IReadOnlyList<GuideStep> _steps;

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

        _steps =
        [
            // --- Act 1: Import & Library Setup ---
            new GuideStep(
                "播放器界面",
                "点击黑胶进入音乐库",
                "欢迎使用 Watchi M！先点击左侧的黑胶唱片，即可打开音乐库浏览和管理你的本地歌曲。",
                GuideSurface.Player,
                "vinyl",
                s => s.ShowPlayerView(revealControls: false)),

            new GuideStep(
                "音乐库",
                "导入你的音乐",
                "点击顶栏蓝色的「+ 添加文件夹」按钮，选择电脑里的音乐文件夹即可批量导入歌曲；也可以直接把音频文件拖进来。",
                GuideSurface.Library,
                "lib-import",
                s => s.ShowLibraryMain()),

            new GuideStep(
                "音乐库",
                "切换软件主题",
                "点击顶栏的「云璃 / 墨璃」按钮，可以在浅色和深色主题之间一键切换；托盘菜单和播放器按钮也会一起跟随变化。",
                GuideSurface.Library,
                "lib-theme",
                s => s.ShowLibraryMain()),

            new GuideStep(
                "音乐库 · 设置",
                "调整音乐库排列",
                "进入「音乐库设置」后，可以在下方切换「单列列表 / 双列卡片」排列方式，也能调整字体大小和软件透明度。",
                GuideSurface.Library,
                "lib-settings-layout",
                s => s.ShowLibrarySettings(tabIndex: 0)),

            new GuideStep(
                "音乐库 · 软件设置",
                "加速、更新与项目地址",
                "在「软件设置」里，你可以开启/关闭「着色器显卡加速」、点击「检查更新」获取新版，还能在「项目地址」打开仓库位置。",
                GuideSurface.Library,
                "lib-settings-software",
                s => s.ShowLibrarySettings(tabIndex: 2)),

            // --- Act 2: Player Daily Controls & Shortcuts ---
            new GuideStep(
                "播放器界面",
                "播放控制与播放模式",
                "回到播放器界面，鼠标移到歌词下方控制区即可看到：上一曲、播放 / 暂停、下一曲，以及切换「顺序播放 / 列表循环 / 单曲循环 / 随机播放」的按钮；右侧还可调音量，下方可拖动进度条。",
                GuideSurface.Player,
                "player-controls",
                s => s.ShowPlayerView(revealControls: true)),

            new GuideStep(
                "播放器界面",
                "右键黑胶打开快捷选项",
                "在黑胶唱片上点击鼠标右键，可以弹出快捷菜单：切换 3D 模型、窗口置顶、隐藏歌词、最小化到托盘或退出程序。",
                GuideSurface.Player,
                "vinyl",
                s => s.ShowPlayerView(revealControls: false)),

            new GuideStep(
                "播放器界面",
                "打开快捷设置",
                "点击控制区右侧的滑杆图标（或在右键菜单点「音效与设置」），就能随时打开快捷设置面板。",
                GuideSurface.Player,
                "player-controls",
                s => s.ShowPlayerView(revealControls: true)),

            // --- Act 3: Audio & Visual Customization ---
            new GuideStep(
                "快捷设置 · 音效与输出",
                "自定义你的音效",
                "在「音效与输出」页，可以选择输出设备、切换 WASAPI 共享/独占模式，并通过 10 段均衡器和预设自定义音效。",
                GuideSurface.QuickPanel,
                "panel-eq",
                s => s.ShowQuickPanelTab(tabIndex: 1, playerScrollTarget: null)),

            new GuideStep(
                "快捷设置 · 播放器设置",
                "调整歌词显示与黑边",
                "在「播放器设置」的「歌词显示」卡片里，可以切换经典 / 超倾斜 / 3D / 隐藏模式，调整歌词大小、上下间距和歌词黑边。",
                GuideSurface.QuickPanel,
                "panel-lyrics",
                s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "top")),

            new GuideStep(
                "快捷设置 · 黑胶显示",
                "切换黑胶显示效果",
                "往下滑到「黑胶显示」，可以把黑胶改成经典、3D 倾斜、律动效果，或者直接切换成「大肥鱼 / miku」3D 角色模型。",
                GuideSurface.QuickPanel,
                "panel-vinyl",
                s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "vinyl")),

            new GuideStep(
                "快捷设置 · 黑胶显示",
                "修改黑胶转速",
                "拖动「黑胶转速」滑杆，就能自由控制唱片每转一圈的时间，慢速优雅或动感旋转都可以。",
                GuideSurface.QuickPanel,
                "panel-speed",
                s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "speed")),

            new GuideStep(
                "快捷设置 · 黑胶显示",
                "设置黑胶中心轴孔",
                "在「中心轴孔」里可以选择「静止小圆盖 / 极简小孔 / 隐藏轴孔」，还可以开启智能避让，防止挡住封面中间的图案。",
                GuideSurface.QuickPanel,
                "panel-spindle",
                s => s.ShowQuickPanelTab(tabIndex: 2, playerScrollTarget: "spindle")),

            // --- Act 4: Closing Gesture ---
            new GuideStep(
                "播放器界面",
                "滚轮缩放播放器大小",
                "最后，把鼠标放在黑胶或模型上滚动滚轮，就能随时把播放器界面放大或缩小！之后随时可以在「软件设置 → 新手指引」里重新打开本指引。",
                GuideSurface.Player,
                "vinyl",
                s => s.ShowPlayerView(revealControls: false))
        ];

        _mainWindow.LocationChanged += OnAnchorMovedOrResized;
        _mainWindow.SizeChanged += OnAnchorMovedOrResized;
        _panelWindow.LocationChanged += OnAnchorMovedOrResized;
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
