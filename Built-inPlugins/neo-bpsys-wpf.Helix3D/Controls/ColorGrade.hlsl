sampler2D inputTexture : register(s0);
float exposure : register(c0);
float contrast : register(c1);
float saturation : register(c2);
float temperature : register(c3);
float tint : register(c4);
float vignette : register(c5);
float grain : register(c6);
float pixelate : register(c7);
float invert : register(c8);
float sepia : register(c9);
float scanline : register(c10);
float gamma : register(c11);
float phase : register(c12);

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 p = uv;
    if (pixelate > 0.001)
    {
        float cells = lerp(360.0, 42.0, saturate(pixelate));
        p = (floor(p * cells) + 0.5) / cells;
    }
    float4 c = tex2D(inputTexture, p);
    c.rgb *= pow(2.0, exposure);
    c.rgb = (c.rgb - 0.5) * contrast + 0.5;
    float l = dot(c.rgb, float3(0.2126, 0.7152, 0.0722));
    c.rgb = lerp(float3(l, l, l), c.rgb, saturation);
    c.r += temperature * 0.18 * (1.0 + l);
    c.b -= temperature * 0.22 * (1.0 + l);
    c.g += tint * 0.18;
    c.r -= tint * 0.08;
    float3 warm = float3(l * 1.07, l * 0.97, l * 0.78);
    c.rgb = lerp(c.rgb, warm, saturate(sepia));
    c.rgb = lerp(c.rgb, 1.0 - c.rgb, saturate(invert));
    float2 q = (uv - 0.5) * float2(1.0, 0.75);
    float vig = smoothstep(0.28, 0.78, length(q));
    c.rgb *= 1.0 - saturate(vignette) * vig * 0.75;
    float noise = frac(sin(dot(uv * 715.0 + phase, float2(12.9898, 78.233))) * 43758.5453) - 0.5;
    c.rgb += noise * grain * 0.22;
    c.rgb *= 1.0 - scanline * (0.5 + 0.5 * sin(uv.y * 720.0));
    c.rgb = pow(saturate(c.rgb), 1.0 / max(0.2, gamma));
    return float4(saturate(c.rgb), c.a);
}
