sampler2D implicitInput : register(s0);
float4 GlowColor  : register(c0); // Color DP
float4 BlurRadius : register(c1); // BlurRadius.x (DIP)
float4 Intensity  : register(c2); // Intensity.x (0..1)
float4 DdxDdy     : register(c3); // WPF DdxUvDdyUvRegisterIndex = 3

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 fg = tex2D(implicitInput, uv);
    float r = max(BlurRadius.x, 0.0);
    float intensity = saturate(Intensity.x);

    float2 texel = abs(DdxDdy.xy) + abs(DdxDdy.zw);
    float2 stepOuter = texel * (r * 0.42);
    float2 stepInner = stepOuter * 0.46;

    float aOuter = 0.0;
    aOuter += tex2D(implicitInput, uv + float2( stepOuter.x, 0.0)).a;
    aOuter += tex2D(implicitInput, uv + float2(-stepOuter.x, 0.0)).a;
    aOuter += tex2D(implicitInput, uv + float2(0.0,  stepOuter.y)).a;
    aOuter += tex2D(implicitInput, uv + float2(0.0, -stepOuter.y)).a;
    aOuter += tex2D(implicitInput, uv + float2( stepOuter.x * 0.707,  stepOuter.y * 0.707)).a;
    aOuter += tex2D(implicitInput, uv + float2(-stepOuter.x * 0.707,  stepOuter.y * 0.707)).a;
    aOuter += tex2D(implicitInput, uv + float2( stepOuter.x * 0.707, -stepOuter.y * 0.707)).a;
    aOuter += tex2D(implicitInput, uv + float2(-stepOuter.x * 0.707, -stepOuter.y * 0.707)).a;

    float aInner = 0.0;
    aInner += tex2D(implicitInput, uv + float2( stepInner.x,  stepInner.y)).a;
    aInner += tex2D(implicitInput, uv + float2(-stepInner.x,  stepInner.y)).a;
    aInner += tex2D(implicitInput, uv + float2( stepInner.x, -stepInner.y)).a;
    aInner += tex2D(implicitInput, uv + float2(-stepInner.x, -stepInner.y)).a;

    // Balanced contour halo: crisp readable dark edge around bright desktop lyrics without jagged lobes.
    float shadowCoverage = saturate((aOuter * 0.065 + aInner * 0.135) * 1.28);
    float activeMask = saturate(r * 10.0) * intensity;
    float glowAlpha = saturate(shadowCoverage * GlowColor.a * activeMask);

    float4 glow = float4(GlowColor.rgb * glowAlpha, glowAlpha);
    return fg + glow * (1.0 - fg.a);
}
