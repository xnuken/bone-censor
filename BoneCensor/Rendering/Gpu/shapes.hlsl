// Blob fills on the GPU: one quad over a blob's box, cut per pixel to the
// blob's rounded box and faded towards its edge when feathered (as
// CensorMath.EdgeAlpha). ps_pixelate: each pixel finds its cell on the grid
// and takes the frame's colour at the cell's sample point (or the average
// of four), as EffectPainter.Pixelate's quads did per cell on the CPU.
// ps_fill: a texture at UvAt + position * UvPerPx times Colour, as
// EffectPainter.FillFaded did with a polygon a piece of the fade; ps_solid
// the same with no texture. ps_noise, ps_bars, ps_grid and ps_glitch draw
// their patterns with no texture, one quad a blob instead of a polygon a
// stripe, line or band. ps_screen: the stylised looks (ASCII, halftone
// and the rest) read from the frame capture, one Mode each.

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
    float Mode;          // ps_screen: which look, as EffectPainter.ScreenMode
    float Amount;        // ps_screen: the look's main strength (see each)
    float Time;          // ps_screen: seconds, wrapped; ps_noise: the update's seed (whole, under 2^24)
    float Mono;          // ps_screen: 1 = Colour as ink instead of the image's colours; ps_noise: 1 = grey
    float4 Back;         // ps_screen: straight alpha, behind glyphs, dots and lines
};

// ps_pixelate: the frame capture, with our point sampler. ps_fill: its
// texture, with Dalamud's sampler (left bound), as ImGui would draw it.
Texture2D Frame : register(t0);
Texture2D Mask : register(t1);
Texture2D Glyphs : register(t2);   // ps_screen: AsciiGlyphs, emptiest to fullest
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

// Grain Cell px square from GridOrigin, each cell its own random value
// hashed from (cell, Time), so each update is fresh grain rather than one
// texture moved about; times Colour, as ps_fill.
uint3 Pcg3(uint3 v)
{
    v = v * 1664525u + 1013904223u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    v ^= v >> 16u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    return v;
}

float4 ps_noise(VSOut i) : SV_Target
{
    float2 p = i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos;
    int2 g = (int2)floor((p - GridOrigin) / max(Cell, 1));
    uint3 h = Pcg3(uint3(asuint(g.x), asuint(g.y), (uint)Time));
    float3 n = float3(Mono > 0.5 ? h.xxx : h) * (1.0 / 4294967295.0);
    float4 c = float4(n, 1) * Colour;
    return float4(c.rgb, c.a * EdgeAlpha(p) * MaskAt(i.pos));
}

// ps_bars: Mode stripes Cell px apart, across GridX (a unit vector), the
// first starting GridY.x px along it; each Amount px wide, in Colour.
float4 ps_bars(VSOut i) : SV_Target
{
    float2 p = i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos;
    float d = dot(p, GridX) - GridY.x;
    float k = floor(d / Cell);
    float off = abs(d - (k + 0.5) * Cell);
    // Pixel-wide anti-aliased edges, as ImGui's polygons have.
    float cov = (k >= 0 && k < Mode) ? saturate(Amount * 0.5 - off + 0.5) : 0;
    return float4(Colour.rgb, Colour.a * cov * EdgeAlpha(p) * MaskAt(i.pos));
}

// ps_grid: Mosaic's lines, a pixel wide on every multiple of Cell px of
// the display, so neighbouring blobs share one grid; in Colour.
float4 ps_grid(VSOut i) : SV_Target
{
    float2 p = i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos;
    float2 off = abs(p - round(p / Cell) * Cell);
    float2 cov = saturate(1 - off);
    return float4(Colour.rgb, Colour.a * max(cov.x, cov.y) * EdgeAlpha(p) * MaskAt(i.pos));
}

// ps_glitch: Mode bands across the region (top GridY.y, Cell px from its
// middle to its edge), each with a random height and shift (up to Amount
// px) from the update's seed (Time): a grey slab, then the blob's shape
// moved by the shift in red and back by 0.6 of it in cyan, layered as
// EffectPainter.Glitch drew them. Coloured shapes, never the image moved:
// the frame capture is uncensored, so a moved band of it would show it.
float4 Over(float4 acc, float3 rgb, float a)
{
    // acc: premultiplied colour, alpha; one straight-alpha layer on top.
    return float4(rgb * a + acc.rgb * (1 - a), a + acc.a * (1 - a));
}

float4 ps_glitch(VSOut i) : SV_Target
{
    float2 p = i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos;
    float4 acc = 0;
    uint seed = (uint)Time;

    [loop]
    for (uint k = 0; k < (uint)Mode; k++)
    {
        float3 r = float3(Pcg3(uint3(seed, k, 0x9E37u))) * (1.0 / 4294967295.0);
        float y = GridY.y + r.x * 2 * Cell;
        float h = Cell * (0.03 + 0.12 * r.y);
        if (p.y < y || p.y >= y + h) continue;

        float dx = (r.z * 2 - 1) * Amount;
        float grey = float(Pcg3(uint3(seed, k, 0x7F4Au)).x) * (1.0 / 4294967295.0);
        acc = Over(acc, grey.xxx, 0.35 * Opacity * EdgeAlpha(p));
        acc = Over(acc, float3(1, 0.1, 0.3), 0.55 * Opacity * EdgeAlpha(p - float2(dx, 0)));
        acc = Over(acc, float3(0.1, 1, 1), 0.5 * Opacity * EdgeAlpha(p + float2(dx * 0.6, 0)));
    }

    float3 rgb = acc.a > 1e-4 ? acc.rgb / acc.a : 0;
    return float4(rgb, acc.a * MaskAt(i.pos));
}

// ---- ps_screen ---------------------------------------------------------------
// Frame is sampled linearly with clamping here (GpuShapes binds its own
// sampler). Grid modes use GridOrigin/GridX/GridY/Cell as ps_pixelate.

#define GLYPHS 10.0
#define TAU 6.2831853

float Lum(float3 c) { return dot(c, float3(0.299, 0.587, 0.114)); }

float3 FrameAt(float2 px)
{
    return Frame.SampleLevel(Smp, saturate((px - ViewPos) / ViewSize), 0).rgb;
}

float2 GridAt(float2 p)
{
    float2 d = p - GridOrigin;
    return float2(dot(d, GridX), dot(d, GridY)) / Cell;
}

// A cell's colour: four samples averaged, so it doesn't flicker.
float3 CellColour(float2 cell)
{
    return (At(cell + float2(0.25, 0.25)) + At(cell + float2(0.75, 0.25)) +
            At(cell + float2(0.25, 0.75)) + At(cell + float2(0.75, 0.75))) * 0.25;
}

float2 Hash2(float2 p)
{
    float3 q = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    q += dot(q, q.yzx + 33.33);
    return frac((q.xx + q.yz) * q.zy);
}

// `ink` (straight alpha, coverage cov) over Back.
float4 OverBack(float3 ink, float inkAlpha, float cov)
{
    float a = cov * inkAlpha;
    float outA = a + Back.a * (1 - a);
    float3 rgb = outA > 1e-4 ? (ink * a + Back.rgb * Back.a * (1 - a)) / outA : 0;
    return float4(rgb, outA);
}

// The image's colour at full strength, for coloured glyphs and dots.
float3 Vivid(float3 c)
{
    return saturate(c / max(max(c.r, max(c.g, c.b)), 0.08));
}

// 0: ASCII. Each cell's brightness (times Amount) picks a glyph.
float4 Ascii(float2 p)
{
    float2 g = GridAt(p);
    float2 cell = floor(g);
    float3 c = CellColour(cell);
    float l = saturate(Lum(c) * Amount);
    float idx = min(floor(l * GLYPHS), GLYPHS - 1);

    // Clamped half a texel in, so a glyph never picks up its neighbour.
    float2 t = clamp((g - cell) * 8.0, 0.5, 7.5);
    float ink = Glyphs.SampleLevel(Smp, float2((idx * 8.0 + t.x) / (8.0 * GLYPHS), t.y / 8.0), 0).r;
    ink = smoothstep(0.25, 0.75, ink);

    return Mono > 0.5 ? OverBack(Colour.rgb, Colour.a, ink)
                      : OverBack(saturate(c * max(Amount, 1.0)), 1, ink);
}

// 1: halftone. A dot a cell, sized by darkness (ink) or brightness (colour).
float4 Halftone(float2 p)
{
    float2 g = GridAt(p);
    float2 cell = floor(g);
    float3 c = CellColour(cell);
    float l = saturate(Lum(c) * Amount);
    float r = (Mono > 0.5 ? sqrt(1 - l) : sqrt(l)) * 0.7071;
    float d = length(g - cell - 0.5);
    float cov = saturate((r - d) * Cell + 0.5);

    return Mono > 0.5 ? OverBack(Colour.rgb, Colour.a, cov) : OverBack(Vivid(c), 1, cov);
}

// 2: crystallize. Voronoi cells around a jittered point a grid cell, each
// the colour at its point; Amount darkens the seams.
float4 Crystallize(float2 p)
{
    float2 g = GridAt(p);
    float2 base = floor(g);
    float d1 = 1e9, d2 = 1e9;
    float2 site = 0;

    [unroll]
    for (int y = -1; y <= 1; y++)
    [unroll]
    for (int x = -1; x <= 1; x++)
    {
        float2 n = base + float2(x, y);
        float2 s = n + 0.5 + (Hash2(n) - 0.5) * 0.85;
        float d = length(g - s);
        if (d < d1) { d2 = d1; d1 = d; site = s; }
        else if (d < d2) d2 = d;
    }

    float3 c = At(site);
    float seam = 1 - saturate((d2 - d1) * Cell * 0.5 - 0.5);
    return float4(c * (1 - seam * Amount), 1);
}

// 3: swirl. Turns the image around GridOrigin by Amount radians at the
// middle, none at Cell px away; a few taps along the arc smear it.
float4 Swirl(float2 p)
{
    float2 d = p - GridOrigin;
    float k = saturate(1 - length(d) / max(Cell, 1));
    float a = Amount * k * k;
    float3 sum = 0;

    [unroll]
    for (int i = 0; i < 4; i++)
    {
        float s, c;
        sincos(a * (1 - i * 0.06), s, c);
        sum += FrameAt(GridOrigin + float2(d.x * c - d.y * s, d.x * s + d.y * c));
    }

    return float4(sum * 0.25, 1);
}

// 4: frosted glass. Every Cell px grain looks Amount px off in a random
// direction, four times, averaged; Colour tints it by its alpha.
float4 Frosted(float2 p)
{
    float2 grain = floor(p / max(Cell, 1));
    float3 sum = 0;

    [unroll]
    for (int i = 0; i < 4; i++)
        sum += FrameAt(p + (Hash2(grain + i * 17.31) - 0.5) * 2 * Amount);

    return float4(lerp(sum * 0.25, Colour.rgb, saturate(Colour.a)), 1);
}

// 5: thermal. Brightness (times Amount) through a heat palette, in cells.
static const float3 Heat[7] =
{
    float3(0.00, 0.00, 0.05), float3(0.15, 0.00, 0.45), float3(0.60, 0.00, 0.60),
    float3(0.95, 0.10, 0.20), float3(1.00, 0.55, 0.00), float3(1.00, 0.95, 0.20),
    float3(1.00, 1.00, 1.00),
};

float4 Thermal(float2 p)
{
    float3 c = CellColour(floor(GridAt(p)));
    float t = saturate(Lum(c) * Amount) * 6;
    int i = min((int)t, 5);
    return float4(lerp(Heat[i], Heat[i + 1], t - i), 1);
}

// 6: sketch. Edges of the image (Sobel, taps Cell px apart, times Amount)
// in Colour on Back.
float4 Sketch(float2 p)
{
    float w = max(Cell, 1);
    float tl = Lum(FrameAt(p + float2(-w, -w))), t = Lum(FrameAt(p + float2(0, -w))), tr = Lum(FrameAt(p + float2(w, -w)));
    float l  = Lum(FrameAt(p + float2(-w,  0))),                                       r  = Lum(FrameAt(p + float2(w,  0)));
    float bl = Lum(FrameAt(p + float2(-w,  w))), b = Lum(FrameAt(p + float2(0,  w))), br = Lum(FrameAt(p + float2(w,  w)));

    float gx = (tr + 2 * r + br) - (tl + 2 * l + bl);
    float gy = (bl + 2 * b + br) - (tl + 2 * t + tr);
    float edge = smoothstep(0.1, 0.6, sqrt(gx * gx + gy * gy) * Amount);
    return OverBack(Colour.rgb, Colour.a, edge);
}

// 7: CRT. Big pixels (Cell) with the colours split Amount px apart,
// red-green-blue stripes, scanlines, and a bright band rolling down.
float4 Crt(float2 p)
{
    float2 g = GridAt(p);
    float2 cell = floor(g);
    float2 f = g - cell;
    float2 split = float2(Amount / Cell, 0);
    float3 c = float3(At(cell + 0.5 - split).r, At(cell + 0.5).g, At(cell + 0.5 + split).b);

    float3 stripe = float3(f.x < 1.0 / 3, f.x >= 1.0 / 3 && f.x < 2.0 / 3, f.x >= 2.0 / 3);
    c *= lerp(0.55, 1.35, stripe) * lerp(0.6, 1.1, sin(f.y * 3.14159));

    float y = (p.y - QuadMin.y) / max(QuadMax.y - QuadMin.y, 1);
    float band = frac(y - Time * 0.25);
    c *= 1 + 0.18 * smoothstep(0.9, 1.0, band) + 0.03 * sin(Time * 50);
    return float4(saturate(c), 1);
}

float4 ps_screen(VSOut i) : SV_Target
{
    float2 p = i.pos.xy * (PxScale > 0 ? PxScale : 1) + DisplayPos;
    float4 c;
    if (Mode < 0.5)      c = Ascii(p);
    else if (Mode < 1.5) c = Halftone(p);
    else if (Mode < 2.5) c = Crystallize(p);
    else if (Mode < 3.5) c = Swirl(p);
    else if (Mode < 4.5) c = Frosted(p);
    else if (Mode < 5.5) c = Thermal(p);
    else if (Mode < 6.5) c = Sketch(p);
    else                 c = Crt(p);

    return float4(c.rgb, c.a * EdgeAlpha(p) * Opacity * MaskAt(i.pos));
}
