// Blob fills on the GPU: one quad over a blob's box, cut per pixel to the
// blob's rounded box and faded towards its edge when feathered (as
// CensorMath.EdgeAlpha). ps_pixelate: each pixel finds its cell on the grid
// and takes the frame's colour at the cell's sample point (or the average
// of four), as EffectPainter.Pixelate's quads did per cell on the CPU.
// ps_fill: a texture at UvAt + position * UvPerPx times Colour, as
// EffectPainter.FillFaded did with a polygon a piece of the fade; ps_solid
// the same with no texture.

cbuffer Params : register(b0)
{
    float2 DisplayPos;   // ImGui's display, which the render target covers (px)
    float2 DisplaySize;
    float2 QuadMin;      // the box drawn (px)
    float2 QuadMax;
    float2 ViewPos;      // the frame capture's area on screen (px)
    float2 ViewSize;
    float2 BlobCentre;
    float2 BlobHalf;
    float2 GridOrigin;   // a cell corner (px)
    float2 GridX;        // unit vectors along the cells' sides
    float2 GridY;
    float Cell;          // cell size (px)
    float Rounding;      // corner radius, already clamped to the half size
    float FadeW;         // feather width (px); under 0.75 a hard edge
    float Opacity;
    float Smooth;        // 1: average four samples a cell
    float PxScale;       // display px per render target px; 0 = 1
    float4 Colour;       // ps_fill: straight alpha
    float2 UvAt;         // ps_fill: texture coordinates at screen position 0,
    float2 UvPerPx;      //          and their change a pixel
    float Masked;        // 1: fade by the silhouette mask's coverage (t1), under the UI
    float3 MaskPad;
};

// ps_pixelate: the frame capture, with our point sampler. ps_fill: its
// texture, with Dalamud's sampler (left bound), as ImGui would draw it.
Texture2D Frame : register(t0);
Texture2D Mask : register(t1);
SamplerState Smp : register(s0);

float MaskAt(float4 pos)
{
    return Masked > 0.5 ? Mask.Load(int3(pos.xy, 0)).r : 1.0;
}

struct VSOut { float4 pos : SV_Position; };

// A triangle strip of four corners; no vertex buffer.
VSOut vs_main(uint id : SV_VertexID)
{
    float2 corner = float2(id & 1, id >> 1);
    float2 px = lerp(QuadMin, QuadMax, corner);
    VSOut o;
    o.pos = float4((px - DisplayPos) / DisplaySize * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float3 At(float2 grid)
{
    float2 px = GridOrigin + (GridX * grid.x + GridY * grid.y) * Cell;
    float2 uv = saturate((px - ViewPos) / ViewSize);
    return Frame.SampleLevel(Smp, uv, 0).rgb;
}

// How much of the blob is at p: 1 inside, fading to 0 over FadeW at the
// edge, or a one-pixel smooth edge when not feathered.
float EdgeAlpha(float2 p)
{
    float2 q = abs(p - BlobCentre) - (BlobHalf - Rounding);
    float dist = length(max(q, 0)) + min(max(q.x, q.y), 0) - Rounding;
    return FadeW >= 0.75 ? saturate(-dist / FadeW) : saturate(0.5 - dist);
}

float4 ps_pixelate(VSOut i) : SV_Target
{
    float2 p = i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos;
    float2 d = p - GridOrigin;
    float2 cell = floor(float2(dot(d, GridX), dot(d, GridY)) / Cell);

    float3 col = Smooth > 0.5
        ? (At(cell + float2(0.25, 0.25)) + At(cell + float2(0.75, 0.25)) +
           At(cell + float2(0.25, 0.75)) + At(cell + float2(0.75, 0.75))) * 0.25
        : At(cell + 0.5);

    return float4(col, EdgeAlpha(p) * Opacity * MaskAt(i.pos));
}

float4 ps_solid(VSOut i) : SV_Target
{
    return float4(Colour.rgb, Colour.a * EdgeAlpha(i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos) * MaskAt(i.pos));
}

float4 ps_fill(VSOut i) : SV_Target
{
    float2 p = i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos;
    float4 c = Frame.Sample(Smp, UvAt + p * UvPerPx) * Colour;
    return float4(c.rgb, c.a * EdgeAlpha(p) * MaskAt(i.pos));
}
