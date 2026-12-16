// Pixelate, on the GPU: one quad over a blob's box. Each pixel finds its
// cell on the grid, takes the frame's colour at the cell's sample point (or
// the average of four), and is cut to the blob's rounded box, faded towards
// its edge when feathered. The same maths as EffectPainter.Pixelate's quads,
// worked out per pixel instead of per cell on the CPU.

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
    float Pad;
};

Texture2D Frame : register(t0);
SamplerState Point : register(s0);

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
    return Frame.SampleLevel(Point, uv, 0).rgb;
}

float4 ps_main(VSOut i) : SV_Target
{
    float2 p = i.pos.xy + DisplayPos;
    float2 d = p - GridOrigin;
    float2 cell = floor(float2(dot(d, GridX), dot(d, GridY)) / Cell);

    float3 col = Smooth > 0.5
        ? (At(cell + float2(0.25, 0.25)) + At(cell + float2(0.75, 0.25)) +
           At(cell + float2(0.25, 0.75)) + At(cell + float2(0.75, 0.75))) * 0.25
        : At(cell + 0.5);

    // Signed distance to the rounded box, as CensorMath.EdgeAlpha.
    float2 q = abs(p - BlobCentre) - (BlobHalf - Rounding);
    float dist = length(max(q, 0)) + min(max(q.x, q.y), 0) - Rounding;
    float a = FadeW >= 0.75 ? saturate(-dist / FadeW) : saturate(0.5 - dist);

    return float4(col, a * Opacity);
}
