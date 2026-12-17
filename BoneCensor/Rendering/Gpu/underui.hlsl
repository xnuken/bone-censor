// The censor's draw list replayed into the game's frame before its UI
// (UnderUi): ImGui's own vertex format and shading, so it looks as it does
// on the overlay, and the blur that stands in for Dalamud's AddBlurBehind,
// which only Dalamud's renderer can draw.

cbuffer Params : register(b0)
{
    float2 DisplayPos;   // ImGui's display, which the render target covers (px)
    float2 DisplaySize;
    float2 RectMin;      // blur: the blob (display px)
    float2 RectMax;
    float2 TexelSize;    // blur: 1 / the render target's size
    float2 Direction;    // blur: one texel along the pass's axis
    float4 Tint;         // blur: straight alpha
    float Sigma;         // blur: Gaussian sigma (texels)
    float Rounding;      // blur: corner radius (display px)
    float Grain;         // blur: noise opacity
    float PxScale;       // display px per render target px
    float Masked;        // 1: fade by the silhouette mask's coverage (t1)
    float3 MaskPad;
};

Texture2D Tex : register(t0);
Texture2D Mask : register(t1);   // a silhouette's coverage, 0..1, the render target's size
SamplerState Smp : register(s0);

// How much of this pixel the current silhouette covers; 1 outside one.
float MaskAt(float4 pos)
{
    return Masked > 0.5 ? Mask.Load(int3(pos.xy, 0)).r : 1.0;
}

// ---- ImGui ----------------------------------------------------------------

struct VsIn  { float2 pos : POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0; };
struct VsOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float4 col : COLOR0; };

VsOut vs_imgui(VsIn i)
{
    VsOut o;
    o.pos = float4((i.pos - DisplayPos) / DisplaySize * float2(2, -2) + float2(-1, 1), 0, 1);
    o.uv = i.uv;
    o.col = i.col;
    return o;
}

float4 ps_imgui(VsOut i) : SV_Target
{
    float4 c = i.col * Tex.Sample(Smp, i.uv);
    return float4(c.rgb, c.a * MaskAt(i.pos));
}

// A silhouette's triangles into its mask (4x MSAA, resolved to coverage).
float4 ps_mask(VsOut i) : SV_Target
{
    return 1.0;
}

// ---- blur -------------------------------------------------------------------

struct QuadOut { float4 pos : SV_Position; };

// A triangle strip over RectMin..RectMax; no vertex buffer.
QuadOut vs_quad(uint id : SV_VertexID)
{
    float2 corner = float2(id & 1, id >> 1);
    float2 px = lerp(RectMin, RectMax, corner);
    QuadOut o;
    o.pos = float4((px - DisplayPos) / DisplaySize * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

// One axis of a Gaussian, two texels a tap through the linear sampler, out
// to three sigma or 48 taps, whichever is nearer.
float3 Gauss(float2 px)
{
    float2 uv = px * TexelSize;
    float sigma = max(Sigma, 0.5);
    float reach = min(sigma * 3.0, 96.0);
    float step = max(reach / 48.0, 1.0);
    float3 sum = Tex.SampleLevel(Smp, uv, 0).rgb;
    float total = 1.0;
    [loop]
    for (float d = step; d <= reach; d += step)
    {
        float w = exp(-0.5 * d * d / (sigma * sigma));
        sum += (Tex.SampleLevel(Smp, uv + Direction * d, 0).rgb +
                Tex.SampleLevel(Smp, uv - Direction * d, 0).rgb) * w;
        total += 2.0 * w;
    }
    return sum / total;
}

float4 ps_blur_h(QuadOut i) : SV_Target
{
    return float4(Gauss(i.pos.xy), 1);
}

float Hash(float2 p)
{
    p = frac(p * float2(443.897, 441.423));
    p += dot(p, p.yx + 19.19);
    return frac((p.x + p.y) * p.x);
}

// The second axis, cut to the blob's rounded box, tinted, with grain.
float4 ps_blur_v(QuadOut i) : SV_Target
{
    float3 col = Gauss(i.pos.xy);

    float2 p = i.pos.xy * PxScale + DisplayPos;
    float2 centre = (RectMin + RectMax) * 0.5;
    float2 half_ = (RectMax - RectMin) * 0.5;
    float r = min(Rounding, min(half_.x, half_.y));
    float2 q = abs(p - centre) - (half_ - r);
    float dist = length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
    float edge = saturate(0.5 - dist) * MaskAt(i.pos);

    col = lerp(col, Tint.rgb, saturate(Tint.a));
    col += (Hash(i.pos.xy) - 0.5) * Grain * 0.25;
    return float4(col, edge);
}
