sampler2D implicitInput : register(s0);
float4 BlurRadius : register(c0); // BlurRadius.x (DIP)
float4 Strength   : register(c1); // Strength.x (0..1)
float4 DdxDdy     : register(c2); // WPF DdxUvDdyUvRegisterIndex = 2

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 center = tex2D(implicitInput, uv);
    float2 texel = abs(DdxDdy.xy) + abs(DdxDdy.zw);
    float2 rOuter = texel * (max(BlurRadius.x, 0.0) * 0.55);
    float2 rInner = rOuter * 0.45;

    float4 sum = center * 0.16;

    sum += tex2D(implicitInput, uv + float2( rInner.x,  rInner.y)) * 0.10;
    sum += tex2D(implicitInput, uv + float2(-rInner.x,  rInner.y)) * 0.10;
    sum += tex2D(implicitInput, uv + float2( rInner.x, -rInner.y)) * 0.10;
    sum += tex2D(implicitInput, uv + float2(-rInner.x, -rInner.y)) * 0.10;

    sum += tex2D(implicitInput, uv + float2( rOuter.x, 0.0)) * 0.055;
    sum += tex2D(implicitInput, uv + float2(-rOuter.x, 0.0)) * 0.055;
    sum += tex2D(implicitInput, uv + float2(0.0,  rOuter.y)) * 0.055;
    sum += tex2D(implicitInput, uv + float2(0.0, -rOuter.y)) * 0.055;
    sum += tex2D(implicitInput, uv + float2( rOuter.x * 0.707,  rOuter.y * 0.707)) * 0.055;
    sum += tex2D(implicitInput, uv + float2(-rOuter.x * 0.707,  rOuter.y * 0.707)) * 0.055;
    sum += tex2D(implicitInput, uv + float2( rOuter.x * 0.707, -rOuter.y * 0.707)) * 0.055;
    sum += tex2D(implicitInput, uv + float2(-rOuter.x * 0.707, -rOuter.y * 0.707)) * 0.055;

    return lerp(center, sum, saturate(Strength.x));
}
