using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Application = System.Windows.Application;
using Binding = System.Windows.Data.Binding;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace WatchiM.Services;

/// <summary>
/// Manages dual Liquid Glass themes ("云璃" Light and "墨璃" Dark) with smooth 0.3s color transitions.
/// Uses DataBound SolidColorBrush instances (CanFreeze = false) so WPF never freezes brushes inside Styles/Templates.
/// </summary>
public sealed class ThemeService
{
    private static readonly Duration TransitionDuration = new(TimeSpan.FromMilliseconds(300));
    private static readonly CubicEase ThemeEase = CreateFrozenThemeEase();

    private static CubicEase CreateFrozenThemeEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        ease.Freeze();
        return ease;
    }

    private int _cachedAnimationFps = -1;
    private double _cachedAnimationOpacity = -1.0;
    private double _glassOpacityFactor = 0.70;
    private Dictionary<string, ColorAnimation>? _cachedDarkAnimations;
    private Dictionary<string, ColorAnimation>? _cachedLightAnimations;

    private sealed class ThemeColorSlot : Animatable
    {
        public static readonly DependencyProperty ColorProperty =
            DependencyProperty.Register(nameof(Color), typeof(Color), typeof(ThemeColorSlot));

        public Color Color
        {
            get => (Color)GetValue(ColorProperty);
            set => SetValue(ColorProperty, value);
        }

        protected override Freezable CreateInstanceCore() => new ThemeColorSlot();
    }

    private static readonly Dictionary<string, Color> DarkPalette = new()
    {
        ["GlassBackdropBrush"] = Color.FromArgb(0xEC, 0x0F, 0x13, 0x1C),
        ["GlassCardBrush"] = Color.FromArgb(0xB0, 0x18, 0x1E, 0x2B),
        ["GlassCardHoverBrush"] = Color.FromArgb(0xCC, 0x24, 0x2C, 0x3E),
        ["GlassPillBrush"] = Color.FromArgb(0xA4, 0x20, 0x27, 0x37),
        ["GlassPillActiveBrush"] = Color.FromArgb(0xDE, 0x2E, 0x37, 0x4D),
        ["GlassBorderBrush"] = Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
        ["GlassEdgeStartBrush"] = Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF),
        ["GlassEdgeEndBrush"] = Color.FromArgb(0x18, 0x94, 0xA3, 0xB8),
        ["GlassInnerShadowBrush"] = Color.FromArgb(0x30, 0x00, 0x00, 0x00),
        ["GlassDividerBrush"] = Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF),
        ["TextPrimaryBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
        ["TextBodyBrush"] = Color.FromRgb(0xE2, 0xE8, 0xF0),
        ["TextSecondaryBrush"] = Color.FromRgb(0xA6, 0xB3, 0xC6),
        ["PrimaryBrush"] = Color.FromRgb(0x5B, 0x8D, 0xEF),
        ["PrimaryHoverBrush"] = Color.FromRgb(0x70, 0x9D, 0xF3),
        ["PlayingRowGlowBrush"] = Color.FromArgb(0x32, 0x5B, 0x8D, 0xEF),
        ["DangerBrush"] = Color.FromRgb(0xE0, 0x6C, 0x75),
        ["DangerBgBrush"] = Color.FromArgb(0x22, 0xE0, 0x6C, 0x75),
        ["DangerBorderBrush"] = Color.FromArgb(0x4A, 0xE0, 0x6C, 0x75),
        ["ScrollThumbBrush"] = Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF),
        ["PopupSurfaceBrush"] = Color.FromArgb(0xF5, 0x16, 0x1B, 0x26),
        ["GuideCardSurfaceBrush"] = Color.FromArgb(0xF4, 0x17, 0x1C, 0x28),
        ["SettingsSheetSurfaceBrush"] = Color.FromArgb(0xF4, 0x15, 0x1A, 0x26),
        ["SettingsSheetBorderBrush"] = Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF),
        ["SliderTrackBrush"] = Color.FromArgb(0x55, 0x94, 0xA3, 0xB8),
        ["ControlTrackBrush"] = Color.FromArgb(0xB8, 0x1E, 0x25, 0x35),
        ["SegmentActiveBrush"] = Color.FromArgb(0xEB, 0x33, 0x3E, 0x54),
        ["SliderTrackEmptyBrush"] = Color.FromArgb(0x58, 0x64, 0x74, 0x8B),
        ["ThumbBorderBrush"] = Color.FromRgb(0x47, 0x55, 0x69),
        ["OutlineButtonHoverBrush"] = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
        ["PlayerBtnBgBrush"] = Color.FromArgb(0xCC, 0x18, 0x1C, 0x25),
        ["PlayerBtnHoverBgBrush"] = Color.FromArgb(0xEB, 0x24, 0x2B, 0x3A),
        ["PlayerBtnBorderBrush"] = Color.FromArgb(0x60, 0xCB, 0xD5, 0xE1),
        ["PlayerBtnHoverBorderBrush"] = Color.FromRgb(0xF1, 0xF5, 0xF9),
        ["PlayerBtnFgBrush"] = Color.FromRgb(0xF1, 0xF5, 0xF9),
        ["PlayerBtnSecondaryFgBrush"] = Color.FromRgb(0xCB, 0xD5, 0xE1),
        ["PlayerProgressTrackBrush"] = Color.FromArgb(0x4A, 0xCB, 0xD5, 0xE1),
        ["PlayerProgressThumbFillBrush"] = Color.FromRgb(0xF1, 0xF5, 0xF9)
    };

    private static readonly Dictionary<string, Color> LightPalette = new()
    {
        ["GlassBackdropBrush"] = Color.FromArgb(0xF0, 0xF3, 0xF6, 0xFB),
        ["GlassCardBrush"] = Color.FromArgb(0xD6, 0xFF, 0xFF, 0xFF),
        ["GlassCardHoverBrush"] = Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF),
        ["GlassPillBrush"] = Color.FromArgb(0xC2, 0xFF, 0xFF, 0xFF),
        ["GlassPillActiveBrush"] = Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF),
        ["GlassBorderBrush"] = Color.FromArgb(0x26, 0x0F, 0x17, 0x2A),
        ["GlassEdgeStartBrush"] = Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF),
        ["GlassEdgeEndBrush"] = Color.FromArgb(0x75, 0xCB, 0xD5, 0xE1),
        ["GlassInnerShadowBrush"] = Color.FromArgb(0x12, 0x0F, 0x17, 0x2A),
        ["GlassDividerBrush"] = Color.FromArgb(0x1A, 0x0F, 0x17, 0x2A),
        ["TextPrimaryBrush"] = Color.FromRgb(0x0F, 0x17, 0x2A),
        ["TextBodyBrush"] = Color.FromRgb(0x1E, 0x29, 0x3B),
        ["TextSecondaryBrush"] = Color.FromRgb(0x47, 0x55, 0x69),
        ["PrimaryBrush"] = Color.FromRgb(0x3B, 0x82, 0xF6),
        ["PrimaryHoverBrush"] = Color.FromRgb(0x25, 0x63, 0xEB),
        ["PlayingRowGlowBrush"] = Color.FromArgb(0x26, 0x3B, 0x82, 0xF6),
        ["DangerBrush"] = Color.FromRgb(0xD9, 0x48, 0x54),
        ["DangerBgBrush"] = Color.FromArgb(0x1A, 0xD9, 0x48, 0x54),
        ["DangerBorderBrush"] = Color.FromArgb(0x45, 0xD9, 0x48, 0x54),
        ["ScrollThumbBrush"] = Color.FromArgb(0x3A, 0x0F, 0x17, 0x2A),
        ["PopupSurfaceBrush"] = Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF),
        ["GuideCardSurfaceBrush"] = Color.FromArgb(0xF8, 0xFA, 0xFC, 0xFF),
        ["SettingsSheetSurfaceBrush"] = Color.FromArgb(0xF6, 0xF9, 0xFB, 0xFE),
        ["SettingsSheetBorderBrush"] = Color.FromArgb(0x38, 0x0F, 0x17, 0x2A),
        ["SliderTrackBrush"] = Color.FromArgb(0x48, 0x64, 0x74, 0x8B),
        ["ControlTrackBrush"] = Color.FromArgb(0xE8, 0xE5, 0xE9, 0xF0),
        ["SegmentActiveBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
        ["SliderTrackEmptyBrush"] = Color.FromArgb(0xD8, 0xCB, 0xD5, 0xE1),
        ["ThumbBorderBrush"] = Color.FromRgb(0xD1, 0xD5, 0xDB),
        ["OutlineButtonHoverBrush"] = Color.FromArgb(0x14, 0x0F, 0x17, 0x2A),
        ["PlayerBtnBgBrush"] = Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF),
        ["PlayerBtnHoverBgBrush"] = Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF),
        ["PlayerBtnBorderBrush"] = Color.FromArgb(0x45, 0x0F, 0x17, 0x2A),
        ["PlayerBtnHoverBorderBrush"] = Color.FromRgb(0x3B, 0x82, 0xF6),
        ["PlayerBtnFgBrush"] = Color.FromRgb(0x0F, 0x17, 0x2A),
        ["PlayerBtnSecondaryFgBrush"] = Color.FromRgb(0x33, 0x41, 0x55),
        ["PlayerProgressTrackBrush"] = Color.FromArgb(0x70, 0x47, 0x55, 0x69),
        ["PlayerProgressThumbFillBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF)
    };

    private readonly Dictionary<string, ThemeColorSlot> _slots = new();
    private readonly Dictionary<string, SolidColorBrush> _boundBrushes = new();
    private readonly LinearGradientBrush _edgeGradientBrush;
    private readonly List<WeakReference<ResourceDictionary>> _attachedDictionaries = [];
    private double _libBodyFontSize = 13.0;
    private double _libTitleFontSize = 15.0;
    private double _libMetaFontSize = 11.0;
    private double _libControlHeight = 30.0;
    private double _libThumbSize = 40.0;
    private double _libAlbumCardWidth = 166.0;
    private double _libAlbumCoverSize = 144.0;
    private bool _appResourcesAttached;

    public bool IsDarkTheme { get; private set; }
    public double GlassOpacityPercent => Math.Round(_glassOpacityFactor * 100.0);

    public ThemeService()
    {
        foreach ((string key, Color color) in LightPalette)
        {
            var slot = new ThemeColorSlot { Color = ApplySurfaceAlpha(key, color) };
            var brush = new SolidColorBrush();
            BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new Binding(nameof(ThemeColorSlot.Color))
            {
                Source = slot,
                Mode = BindingMode.OneWay
            });

            _slots[key] = slot;
            _boundBrushes[key] = brush;
        }

        _edgeGradientBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        _edgeGradientBrush.GradientStops.Add(CreateBoundStop("GlassEdgeStartBrush", 0.0));
        _edgeGradientBrush.GradientStops.Add(CreateBoundStop("GlassBorderBrush", 0.45));
        _edgeGradientBrush.GradientStops.Add(CreateBoundStop("GlassEdgeEndBrush", 1.0));
    }

    private GradientStop CreateBoundStop(string slotKey, double offset)
    {
        var stop = new GradientStop { Offset = offset };
        BindingOperations.SetBinding(stop, GradientStop.ColorProperty, new Binding(nameof(ThemeColorSlot.Color))
        {
            Source = _slots[slotKey],
            Mode = BindingMode.OneWay
        });
        return stop;
    }

    public void AttachToElement(FrameworkElement element)
    {
        ApplyToDictionary(element.Resources);
        EnsureAppResourcesAttached();
    }

    public void DetachFromElement(FrameworkElement element)
    {
        ResourceDictionary target = element.Resources;
        for (int i = _attachedDictionaries.Count - 1; i >= 0; i--)
        {
            if (!_attachedDictionaries[i].TryGetTarget(out ResourceDictionary? dict) || ReferenceEquals(dict, target))
            {
                _attachedDictionaries.RemoveAt(i);
            }
        }
    }

    private void EnsureAppResourcesAttached()
    {
        if (_appResourcesAttached || Application.Current?.Resources is not ResourceDictionary appRes)
            return;

        ApplyToDictionary(appRes);
        _appResourcesAttached = true;
    }

    private void ApplyToDictionary(ResourceDictionary resources)
    {
        bool alreadyTracked = false;
        for (int i = _attachedDictionaries.Count - 1; i >= 0; i--)
        {
            if (!_attachedDictionaries[i].TryGetTarget(out ResourceDictionary? existing))
            {
                _attachedDictionaries.RemoveAt(i);
            }
            else if (ReferenceEquals(existing, resources))
            {
                alreadyTracked = true;
            }
        }
        if (!alreadyTracked)
        {
            _attachedDictionaries.Add(new WeakReference<ResourceDictionary>(resources));
        }

        foreach ((string key, SolidColorBrush brush) in _boundBrushes)
        {
            resources[key] = brush;
        }
        resources["GlassEdgeGradientBrush"] = _edgeGradientBrush;
        resources["LibBodyFontSize"] = _libBodyFontSize;
        resources["LibTitleFontSize"] = _libTitleFontSize;
        resources["LibMetaFontSize"] = _libMetaFontSize;
        resources["LibControlHeight"] = _libControlHeight;
        resources["LibThumbSize"] = _libThumbSize;
        resources["LibAlbumCardWidth"] = _libAlbumCardWidth;
        resources["LibAlbumCoverSize"] = _libAlbumCoverSize;
    }

    public void ApplyLibraryTypographyAndScale(double bodyFontSize, double windowScale)
    {
        double scale = Math.Clamp(windowScale, 0.88, 1.75);
        // Round natively to 0.5 DIP steps so Display-formatted text always snaps crisply to screen pixels.
        double nextBody = Math.Round(Math.Clamp(bodyFontSize * scale, 11.0, 28.0) * 2.0) / 2.0;
        double nextTitle = Math.Round((nextBody + 2.0 * scale) * 2.0) / 2.0;
        double nextMeta = Math.Round(Math.Max(10.0, nextBody - 2.0 * scale) * 2.0) / 2.0;
        double nextControl = Math.Round(Math.Clamp(Math.Max(30.0 * scale, nextBody + 14.0), 26.0, 54.0));
        double nextThumb = Math.Round(Math.Clamp(40.0 * scale, 34.0, 70.0));
        double nextCard = Math.Round(Math.Clamp(166.0 * scale, 148.0, 270.0));
        double nextCover = Math.Round(nextCard - 22.0);

        // Skip touching ResourceDictionaries if none of the computed token values actually changed
        if (Math.Abs(nextBody - _libBodyFontSize) < 0.01 &&
            Math.Abs(nextTitle - _libTitleFontSize) < 0.01 &&
            Math.Abs(nextMeta - _libMetaFontSize) < 0.01 &&
            Math.Abs(nextControl - _libControlHeight) < 0.01 &&
            Math.Abs(nextThumb - _libThumbSize) < 0.01 &&
            Math.Abs(nextCard - _libAlbumCardWidth) < 0.01 &&
            Math.Abs(nextCover - _libAlbumCoverSize) < 0.01)
        {
            return;
        }

        _libBodyFontSize = nextBody;
        _libTitleFontSize = nextTitle;
        _libMetaFontSize = nextMeta;
        _libControlHeight = nextControl;
        _libThumbSize = nextThumb;
        _libAlbumCardWidth = nextCard;
        _libAlbumCoverSize = nextCover;

        EnsureAppResourcesAttached();
        for (int i = _attachedDictionaries.Count - 1; i >= 0; i--)
        {
            if (!_attachedDictionaries[i].TryGetTarget(out ResourceDictionary? dict))
            {
                _attachedDictionaries.RemoveAt(i);
                continue;
            }
            UpdateResourceIfChanged(dict, "LibBodyFontSize", _libBodyFontSize);
            UpdateResourceIfChanged(dict, "LibTitleFontSize", _libTitleFontSize);
            UpdateResourceIfChanged(dict, "LibMetaFontSize", _libMetaFontSize);
            UpdateResourceIfChanged(dict, "LibControlHeight", _libControlHeight);
            UpdateResourceIfChanged(dict, "LibThumbSize", _libThumbSize);
            UpdateResourceIfChanged(dict, "LibAlbumCardWidth", _libAlbumCardWidth);
            UpdateResourceIfChanged(dict, "LibAlbumCoverSize", _libAlbumCoverSize);
        }
    }

    private static void UpdateResourceIfChanged(ResourceDictionary dict, string key, double value)
    {
        if (dict[key] is not double current || Math.Abs(current - value) >= 0.01)
        {
            dict[key] = value;
        }
    }

    public void SetGlassOpacity(double percent)
    {
        double clamped = double.IsFinite(percent) ? Math.Clamp(percent, 35.0, 100.0) : 70.0;
        double nextFactor = clamped / 100.0;
        if (Math.Abs(nextFactor - _glassOpacityFactor) < 0.002)
            return;

        _glassOpacityFactor = nextFactor;
        EnsureAppResourcesAttached();
        Dictionary<string, Color> basePalette = IsDarkTheme ? DarkPalette : LightPalette;
        foreach (string key in SurfaceOpacityKeys)
        {
            if (basePalette.TryGetValue(key, out Color baseColor) &&
                _slots.TryGetValue(key, out ThemeColorSlot? slot))
            {
                slot.BeginAnimation(ThemeColorSlot.ColorProperty, null);
                slot.Color = ApplySurfaceAlpha(key, baseColor);
            }
        }
    }

    private static readonly string[] SurfaceOpacityKeys =
    [
        "GlassBackdropBrush",
        "GlassCardBrush",
        "GlassCardHoverBrush",
        "GlassPillBrush",
        "GlassPillActiveBrush",
        "PopupSurfaceBrush",
        "SettingsSheetSurfaceBrush",
        "ControlTrackBrush",
        "SegmentActiveBrush",
        "PlayerBtnBgBrush"
    ];

    private Color ApplySurfaceAlpha(string key, Color baseColor)
    {
        double f = _glassOpacityFactor;
        double scale = key switch
        {
            "GlassBackdropBrush" => f,
            "GlassCardBrush" => Math.Pow(f, 1.25),
            "GlassCardHoverBrush" => Math.Clamp(0.25 + 0.75 * f, 0.25, 1.0),
            "GlassPillBrush" => Math.Pow(f, 1.15),
            "GlassPillActiveBrush" => Math.Clamp(0.45 + 0.55 * f, 0.45, 1.0),
            "SegmentActiveBrush" => Math.Clamp(0.50 + 0.50 * f, 0.50, 1.0),
            "ControlTrackBrush" => Math.Pow(f, 1.05),
            "PopupSurfaceBrush" => Math.Clamp(0.68 + 0.32 * f, 0.68, 1.0),
            "SettingsSheetSurfaceBrush" => Math.Clamp(0.24 + 0.76 * f, 0.24, 1.0),
            "PlayerBtnBgBrush" => Math.Clamp(0.55 + 0.45 * f, 0.55, 1.0),
            _ => 1.0
        };

        byte alpha = (byte)Math.Clamp(Math.Round(baseColor.A * scale), 0, 255);
        return Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
    }

    public void ApplyTheme(bool isDark, bool animate = true)
    {
        IsDarkTheme = isDark;
        EnsureAppResourcesAttached();

        Dictionary<string, Color> target = isDark ? DarkPalette : LightPalette;
        Dictionary<string, ColorAnimation>? animations = animate ? GetOrBuildThemeAnimations(isDark) : null;

        foreach ((string key, Color targetColor) in target)
        {
            if (!_slots.TryGetValue(key, out ThemeColorSlot? slot))
                continue;

            if (animations != null && animations.TryGetValue(key, out ColorAnimation? anim))
            {
                slot.BeginAnimation(ThemeColorSlot.ColorProperty, anim);
            }
            else
            {
                slot.BeginAnimation(ThemeColorSlot.ColorProperty, null);
                slot.Color = ApplySurfaceAlpha(key, targetColor);
            }
        }
    }

    private Dictionary<string, ColorAnimation> GetOrBuildThemeAnimations(bool isDark)
    {
        int desiredFps = ShaderAccelerationService.Instance.DesiredAnimationFrameRate;
        if (_cachedAnimationFps != desiredFps ||
            Math.Abs(_cachedAnimationOpacity - _glassOpacityFactor) >= 0.002 ||
            _cachedDarkAnimations == null ||
            _cachedLightAnimations == null)
        {
            _cachedDarkAnimations = BuildFrozenAnimations(DarkPalette, desiredFps);
            _cachedLightAnimations = BuildFrozenAnimations(LightPalette, desiredFps);
            _cachedAnimationFps = desiredFps;
            _cachedAnimationOpacity = _glassOpacityFactor;
        }

        return isDark ? _cachedDarkAnimations : _cachedLightAnimations;
    }

    private Dictionary<string, ColorAnimation> BuildFrozenAnimations(Dictionary<string, Color> palette, int desiredFps)
    {
        var dict = new Dictionary<string, ColorAnimation>(palette.Count, StringComparer.Ordinal);
        foreach ((string key, Color baseColor) in palette)
        {
            Color targetColor = ApplySurfaceAlpha(key, baseColor);
            var anim = new ColorAnimation(targetColor, TransitionDuration)
            {
                EasingFunction = ThemeEase
            };
            Timeline.SetDesiredFrameRate(anim, desiredFps);
            anim.Freeze();
            dict[key] = anim;
        }
        return dict;
    }
}
