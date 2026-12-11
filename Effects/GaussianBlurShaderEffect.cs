using System.Windows;
using System.Windows.Media.Effects;
using Brush = System.Windows.Media.Brush;

namespace WatchiM.Effects;

/// <summary>
/// Single-pass ps_2_0 GPU Poisson-Gaussian blur effect replacing software BlurEffect passes in UltraTilt lyrics.
/// </summary>
public sealed class GaussianBlurShaderEffect : ShaderEffect
{
    private static readonly PixelShader SharedPixelShader = CreateShader();

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(nameof(Input), typeof(GaussianBlurShaderEffect), 0);

    public static readonly DependencyProperty BlurRadiusProperty =
        DependencyProperty.Register(
            nameof(BlurRadius),
            typeof(double),
            typeof(GaussianBlurShaderEffect),
            new UIPropertyMetadata(2.0, OnBlurRadiusChanged));

    public static readonly DependencyProperty StrengthProperty =
        DependencyProperty.Register(
            nameof(Strength),
            typeof(double),
            typeof(GaussianBlurShaderEffect),
            new UIPropertyMetadata(1.0, PixelShaderConstantCallback(1)));

    public GaussianBlurShaderEffect()
    {
        PixelShader = SharedPixelShader;
        DdxUvDdyUvRegisterIndex = 2;
        UpdatePadding(BlurRadius);
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(BlurRadiusProperty);
        UpdateShaderValue(StrengthProperty);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public double BlurRadius
    {
        get => (double)GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    public double Strength
    {
        get => (double)GetValue(StrengthProperty);
        set => SetValue(StrengthProperty, value);
    }

    private static void OnBlurRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is GaussianBlurShaderEffect effect)
        {
            effect.UpdatePadding(e.NewValue is double r && double.IsFinite(r) ? r : 0.0);
        }
        PixelShaderConstantCallback(0)(d, e);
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
            UriSource = new Uri("/Watchi M;component/Shaders/SoftGaussianBlur.ps", UriKind.Relative)
        };
        if (shader.CanFreeze)
        {
            shader.Freeze();
        }
        return shader;
    }
}
