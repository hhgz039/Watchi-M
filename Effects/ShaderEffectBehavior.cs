using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using WatchiM.Services;
using Color = System.Windows.Media.Color;

namespace WatchiM.Effects;

/// <summary>
/// Manages GPU ps_2_0 ShaderEffect attachment with automatic Tier &lt; 2 software fallback
/// and zero-allocation null bypass when disabled or radius is zero.
/// </summary>
public static class ShaderEffectBehavior
{
    private static readonly Color DefaultGlowColor = Color.FromArgb(0xEC, 0x04, 0x06, 0x0B);

    public static readonly DependencyProperty UseGpuShaderProperty =
        DependencyProperty.RegisterAttached(
            "UseGpuShader",
            typeof(bool),
            typeof(ShaderEffectBehavior),
            new PropertyMetadata(false, OnEffectPropertyChanged));

    public static readonly DependencyProperty UseSoftwareFallbackProperty =
        DependencyProperty.RegisterAttached(
            "UseSoftwareFallback",
            typeof(bool),
            typeof(ShaderEffectBehavior),
            new PropertyMetadata(false, OnEffectPropertyChanged));

    public static readonly DependencyProperty GlowRadiusProperty =
        DependencyProperty.RegisterAttached(
            "GlowRadius",
            typeof(double),
            typeof(ShaderEffectBehavior),
            new PropertyMetadata(0.0, OnEffectPropertyChanged));

    public static readonly DependencyProperty GlowIntensityProperty =
        DependencyProperty.RegisterAttached(
            "GlowIntensity",
            typeof(double),
            typeof(ShaderEffectBehavior),
            new PropertyMetadata(0.0, OnEffectPropertyChanged));

    public static readonly DependencyProperty BlurRadiusProperty =
        DependencyProperty.RegisterAttached(
            "BlurRadius",
            typeof(double),
            typeof(ShaderEffectBehavior),
            new PropertyMetadata(0.0, OnEffectPropertyChanged));

    public static readonly DependencyProperty RadiusMultiplierProperty =
        DependencyProperty.RegisterAttached(
            "RadiusMultiplier",
            typeof(double),
            typeof(ShaderEffectBehavior),
            new PropertyMetadata(1.0, OnEffectPropertyChanged));

    public static bool GetUseGpuShader(DependencyObject obj) => (bool)obj.GetValue(UseGpuShaderProperty);
    public static void SetUseGpuShader(DependencyObject obj, bool value) => obj.SetValue(UseGpuShaderProperty, value);

    public static bool GetUseSoftwareFallback(DependencyObject obj) => (bool)obj.GetValue(UseSoftwareFallbackProperty);
    public static void SetUseSoftwareFallback(DependencyObject obj, bool value) => obj.SetValue(UseSoftwareFallbackProperty, value);

    public static double GetGlowRadius(DependencyObject obj) => (double)obj.GetValue(GlowRadiusProperty);
    public static void SetGlowRadius(DependencyObject obj, double value) => obj.SetValue(GlowRadiusProperty, value);

    public static double GetGlowIntensity(DependencyObject obj) => (double)obj.GetValue(GlowIntensityProperty);
    public static void SetGlowIntensity(DependencyObject obj, double value) => obj.SetValue(GlowIntensityProperty, value);

    public static double GetBlurRadius(DependencyObject obj) => (double)obj.GetValue(BlurRadiusProperty);
    public static void SetBlurRadius(DependencyObject obj, double value) => obj.SetValue(BlurRadiusProperty, value);

    public static double GetRadiusMultiplier(DependencyObject obj) => (double)obj.GetValue(RadiusMultiplierProperty);
    public static void SetRadiusMultiplier(DependencyObject obj, double value) => obj.SetValue(RadiusMultiplierProperty, value);

    private static void OnEffectPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;

        double multiplier = GetRadiusMultiplier(element);
        if (!double.IsFinite(multiplier) || multiplier <= 0.1)
            multiplier = 1.0;

        double blurRadius = GetBlurRadius(element);
        double glowRadius = GetGlowRadius(element);
        double glowIntensity = GetGlowIntensity(element);
        bool useGpu = GetUseGpuShader(element) && ShaderAccelerationService.Instance.IsHardwareShaderTierSupported;
        bool useSwFallback = GetUseSoftwareFallback(element);

        if (glowRadius > 0.01 && glowIntensity > 0.01)
        {
            ApplyGlowEffect(element, glowRadius * multiplier, glowIntensity, useGpu, useSwFallback);
            return;
        }

        if (blurRadius > 0.01)
        {
            ApplyBlurEffect(element, blurRadius * multiplier, useGpu, useSwFallback);
            return;
        }

        if (element.Effect != null)
        {
            element.Effect = null;
        }
    }

    private static double GetDpiScaledGpuRadius(UIElement element, double dipRadius)
    {
        double scale = VisualTreeHelper.GetDpi(element).DpiScaleX;
        if (!double.IsFinite(scale) || scale <= 0.1)
            scale = 1.0;
        return dipRadius * scale;
    }

    private static void ApplyGlowEffect(UIElement element, double radius, double intensity, bool useGpu, bool useSwFallback)
    {
        if (useGpu)
        {
            double gpuRadius = GetDpiScaledGpuRadius(element, radius);
            if (element.Effect is LyricGlowShaderEffect existing)
            {
                existing.BlurRadius = gpuRadius;
                existing.Intensity = intensity;
            }
            else
            {
                element.Effect = new LyricGlowShaderEffect
                {
                    GlowColor = DefaultGlowColor,
                    BlurRadius = gpuRadius,
                    Intensity = intensity
                };
            }
            return;
        }

        if (useSwFallback)
        {
            if (element.Effect is DropShadowEffect sw)
            {
                sw.BlurRadius = radius;
                sw.Opacity = intensity;
            }
            else
            {
                element.Effect = new DropShadowEffect
                {
                    Color = DefaultGlowColor,
                    ShadowDepth = 0,
                    BlurRadius = radius,
                    Opacity = intensity,
                    RenderingBias = RenderingBias.Performance
                };
            }
            return;
        }

        if (element.Effect != null)
        {
            element.Effect = null;
        }
    }

    private static void ApplyBlurEffect(UIElement element, double radius, bool useGpu, bool useSwFallback)
    {
        if (useGpu)
        {
            double gpuRadius = GetDpiScaledGpuRadius(element, radius);
            if (element.Effect is GaussianBlurShaderEffect existing)
            {
                existing.BlurRadius = gpuRadius;
                existing.Strength = 1.0;
            }
            else
            {
                element.Effect = new GaussianBlurShaderEffect
                {
                    BlurRadius = gpuRadius,
                    Strength = 1.0
                };
            }
            return;
        }

        if (useSwFallback)
        {
            if (element.Effect is BlurEffect sw)
            {
                sw.Radius = radius;
            }
            else
            {
                element.Effect = new BlurEffect
                {
                    Radius = radius,
                    RenderingBias = RenderingBias.Performance
                };
            }
            return;
        }

        if (element.Effect != null)
        {
            element.Effect = null;
        }
    }
}
