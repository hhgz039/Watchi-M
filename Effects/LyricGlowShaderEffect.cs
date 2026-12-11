using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace WatchiM.Effects;

/// <summary>
/// Single-pass ps_2_0 GPU shader effect rendering an isotropic glow/outline shadow behind text or visuals.
/// Replaces software-heavy DropShadowEffect while preserving visual parity and full DPI/3D scaling via DdxUvDdyUv.
/// </summary>
public sealed class LyricGlowShaderEffect : ShaderEffect
{
    private static readonly PixelShader SharedPixelShader = CreateShader();

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(nameof(Input), typeof(LyricGlowShaderEffect), 0);

    public static readonly DependencyProperty GlowColorProperty =
        DependencyProperty.Register(
            nameof(GlowColor),
            typeof(Color),
            typeof(LyricGlowShaderEffect),
            new UIPropertyMetadata(Color.FromArgb(0xEC, 0x04, 0x06, 0x0B), PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty BlurRadiusProperty =
        DependencyProperty.Register(
            nameof(BlurRadius),
            typeof(double),
            typeof(LyricGlowShaderEffect),
            new UIPropertyMetadata(3.8, OnBlurRadiusChanged));

    public static readonly DependencyProperty IntensityProperty =
        DependencyProperty.Register(
            nameof(Intensity),
            typeof(double),
            typeof(LyricGlowShaderEffect),
            new UIPropertyMetadata(0.82, PixelShaderConstantCallback(2)));

    public LyricGlowShaderEffect()
    {
        PixelShader = SharedPixelShader;
        DdxUvDdyUvRegisterIndex = 3;
        UpdatePadding(BlurRadius);
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(GlowColorProperty);
        UpdateShaderValue(BlurRadiusProperty);
        UpdateShaderValue(IntensityProperty);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public Color GlowColor
    {
        get => (Color)GetValue(GlowColorProperty);
        set => SetValue(GlowColorProperty, value);
    }

    public double BlurRadius
    {
        get => (double)GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    public double Intensity
    {
        get => (double)GetValue(IntensityProperty);
        set => SetValue(IntensityProperty, value);
    }

    private static void OnBlurRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LyricGlowShaderEffect effect)
        {
            effect.UpdatePadding(e.NewValue is double r && double.IsFinite(r) ? r : 0.0);
        }
        PixelShaderConstantCallback(1)(d, e);
    }

    private void UpdatePadding(double radius)
    {
        double pad = Math.Clamp(Math.Ceiling(Math.Max(0.0, radius)), 0.0, 20.0);
        PaddingLeft = pad;
        PaddingRight = pad;
        PaddingTop = pad;
        PaddingBottom = pad;
    }

    private static PixelShader CreateShader()
    {
        var shader = new PixelShader
        {
            UriSource = new Uri("/Watchi M;component/Shaders/LyricGlowOutline.ps", UriKind.Relative)
        };
        if (shader.CanFreeze)
        {
            shader.Freeze();
        }
        return shader;
    }
}
