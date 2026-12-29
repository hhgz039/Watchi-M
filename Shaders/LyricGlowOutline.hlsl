sampler2D implicitInput : register(s0);
float4 GlowColor  : register(c0); // Color DP
float4 BlurRadius : register(c1); // BlurRadius.x (DIP * DPI)
float4 Intensity  : register(c2); // Intensity.x (0..1)
float4 DdxDdy     : register(c3); // WPF DdxUvDdyUvRegisterIndex = 3

// Smooth 17-tap isotropic 2D Gaussian halo (ps_2_0 compatible, fits comfortably under 64 arith / 32 tex slots).
// Filled inner+outer disk eliminates sparse-ring spiky lobes ("毛边 / 锯齿") while keeping soft smooth falloff.
float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 fg = tex2D(implicitInput, uv);
    float r = max(BlurRadius.x, 0.0);
    float intensity = saturate(Intensity.x);

    float2 texel = max(abs(DdxDdy.xy), abs(DdxDdy.zw));
    float2 s1 = texel * clamp(r * 0.25, 0.0, 1.85);
    float2 d1 = s1 * 1.41421356; // isotropic diagonal ring matching radius 2*s1
    float2 s2 = s1 * 2.0;

    // Inner cardinal + diagonal (8 taps, radius 1.0*s1 and 1.41*s1)
    float a1 =
        tex2D(implicitInput, uv + float2( s1.x, 0.0)).a +
        tex2D(implicitInput, uv - float2( s1.x, 0.0)).a +
        tex2D(implicitInput, uv + float2(0.0,  s1.y)).a +
        tex2D(implicitInput, uv - float2(0.0,  s1.y)).a;

    float a2 =
        tex2D(implicitInput, uv + float2( s1.x,  s1.y)).a +
        tex2D(implicitInput, uv + float2(-s1.x,  s1.y)).a +
        tex2D(implicitInput, uv + float2( s1.x, -s1.y)).a +
        tex2D(implicitInput, uv - float2( s1.x,  s1.y)).a;

    // Outer 8-way circle (radius 2.0*s1, evenly spaced every 45 deg for perfectly round halo!)
    float a3 =
        tex2D(implicitInput, uv + float2( s2.x, 0.0)).a +
        tex2D(implicitInput, uv - float2( s2.x, 0.0)).a +
        tex2D(implicitInput, uv + float2(0.0,  s2.y)).a +
        tex2D(implicitInput, uv - float2(0.0,  s2.y)).a +
        tex2D(implicitInput, uv + float2( d1.x,  d1.y)).a +
        tex2D(implicitInput, uv + float2(-d1.x,  d1.y)).a +
        tex2D(implicitInput, uv + float2( d1.x, -d1.y)).a +
        tex2D(implicitInput, uv - float2( d1.x,  d1.y)).a;

    // Normalized isotropic Gaussian weights (sum = 1.000):
    // center 0.145, inner cardinal 4*0.092 = 0.368, inner diag 4*0.064 = 0.256, outer 8-ring 8*0.028875 = 0.231
    float aSum = fg.a * 0.145 + a1 * 0.092 + a2 * 0.064 + a3 * 0.028875;

    float shadowCoverage = saturate(aSum * 1.48);
    float activeMask = saturate(r * 10.0) * intensity;
    float glowAlpha = saturate(shadowCoverage * GlowColor.a * activeMask);

    float4 glow = float4(GlowColor.rgb * glowAlpha, glowAlpha);
    return fg + glow * (1.0 - fg.a);
}
