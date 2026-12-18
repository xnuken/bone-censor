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
    float FadeW;         // blur: feather width (display px); under 0.75 a hard edge
    float2 MaskPad;
    float4 ArmDepth;     // arm mask: x, y: the depth buffer's d -> view depth y / (d - x);
                         // z: how far (m) the arm may be from what the game drew; w: 1 = read ViewPosition
    float2 DepthScale;   // arm mask: depth texture px per render target px
    float2 ArmPad;
};

Texture2D Tex : register(t0);
Texture2D Mask : register(t1);   // a silhouette's coverage, 0..1, the render target's size
Texture2D Depth : register(t2);  // arm mask: the game's depth buffer (r), or its ViewPosition (z < 0 ahead)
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

// The same for the copy of the game's frame (the arm pass's paint-back):
// the frame is opaque, whatever its alpha holds (the game's isn't 1).
float4 ps_scene(VsOut i) : SV_Target
{
    float4 c = i.col * float4(Tex.Sample(Smp, i.uv).rgb, 1.0);
    return float4(c.rgb, c.a * MaskAt(i.pos));
}

// A silhouette's triangles into its mask (4x MSAA, resolved to coverage).
float4 ps_mask(VsOut i) : SV_Target
{
    return 1.0;
}

// The posed arms into the arm mask, only where the game drew something at
// the arm's own depth there: there, the arm is what's on screen. In front
// of it is something else; far behind it, the posed arm is off from the
// real one (or this is past its edge) and what shows is what's behind.
// uv.x is 1 / the corner's view depth, which is linear across the screen.
// The game's view depth (m) under this pixel; 0 where there's none (sky).
float SceneDepth(float4 pos)
{
    float4 s = Depth.Load(int3(pos.xy * DepthScale, 0));
    if (ArmDepth.w > 0.5)
        return max(-s.z, 0.0);
    float den = s.r - ArmDepth.x;
    return abs(den) < 1e-12 ? 0.0 : max(ArmDepth.y / den, 0.0);
}

float4 ps_arm_mask(VsOut i) : SV_Target
{
    float arm = 1.0 / i.uv.x;
    float scene = SceneDepth(i.pos);
    if (!(scene > 0.0) || abs(scene - arm) > ArmDepth.z)
        discard;
    return 1.0;
}

// ---- posed meshes (arms, legs, head, other people) into an arm mask ---------
// The bind-pose corners live on the GPU (UnderUi.Mesh); each frame brings
// only one matrix a bone: InvBind x live x the camera, five float4 a bone in
// Bones from BoneBase (four rows, then x = 1 if the skeleton has the bone).
// Corners are mixed by weight as the game skins them, over the bones it has,
// and dropped when those hold under half the weight.

cbuffer Mesh : register(b1)
{
    uint BoneBase;       // this mesh's first bone in Bones
    float MinDepth;      // nearer than this (m) is clipped away
    float Grow;          // silhouette: each triangle pushed out this far from its middle (display px)
    float MeshPad;
    float4 Ndc;          // game clip x / w, y / w -> the render target's: xy * Ndc.xy + Ndc.zw
};

Buffer<float4> Bones : register(t3);

struct MeshIn  { float3 pos : POSITION; uint4 bone : BLENDINDICES; float4 weight : BLENDWEIGHT; };
struct MeshOut { float4 pos : SV_Position; float depth : TEXCOORD0; };

MeshOut vs_mesh(MeshIn i)
{
    float4 acc = 0;
    float sum = 0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        uint b = (BoneBase + i.bone[k]) * 5;
        float w = i.weight[k] * Bones.Load(b + 4).x;
        float4x4 m = float4x4(Bones.Load(b), Bones.Load(b + 1), Bones.Load(b + 2), Bones.Load(b + 3));
        acc += w * mul(float4(i.pos, 1), m);
        sum += w;
    }

    MeshOut o;
    if (sum < 0.5)
    {
        o.pos = float4(0, 0, -1, 1);    // outside the clip volume: dropped
        o.depth = 0;
        return o;
    }

    acc /= sum;
    // Linear in the clip position, so the GPU clips at the near plane and
    // interpolates depth (the view depth, w) perspective-correctly.
    o.pos = float4(acc.x * Ndc.x + acc.w * Ndc.z, acc.y * Ndc.y + acc.w * Ndc.w, acc.w - MinDepth, acc.w);
    o.depth = acc.w;
    return o;
}

// As ps_arm_mask, the depth from the vertex shader.
float4 ps_arm_mesh(MeshOut i) : SV_Target
{
    float scene = SceneDepth(i.pos);
    if (!(scene > 0.0) || abs(scene - i.depth) > ArmDepth.z)
        discard;
    return 1.0;
}

// As ps_arm_debug.
float4 ps_arm_mesh_debug(MeshOut i) : SV_Target
{
    float scene = SceneDepth(i.pos);
    float3 c = !(scene > 0.0) || !(scene < 1e6) ? float3(1, 1, 0)
             : abs(scene - i.depth) <= ArmDepth.z ? float3(0, 1, 0)
             : scene > i.depth ? float3(0.2, 0.4, 1) : float3(1, 0.1, 0.1);
    return float4(c, 0.5);
}

// A silhouette's triangles grown as on the CPU (UnderUi.BeginMask): each
// corner pushed Grow display px away from its triangle's middle, so
// neighbours overlap instead of leaving hairline seams. A triangle with a
// corner that couldn't be posed, or at or behind the camera plane, is left
// out, as on the CPU. Out as ImGui's vertices, for ps_mask.
[maxvertexcount(3)]
void gs_grow(triangle MeshOut i[3], inout TriangleStream<VsOut> s)
{
    if (!(i[0].depth >= MinDepth) || !(i[1].depth >= MinDepth) || !(i[2].depth >= MinDepth))
        return;

    float2 half_ = DisplaySize * 0.5;
    float2 q[3];
    [unroll]
    for (int j = 0; j < 3; j++) q[j] = i[j].pos.xy / i[j].pos.w * half_;
    float2 mid = (q[0] + q[1] + q[2]) / 3.0;

    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float2 d = q[k] - mid;
        float len = length(d);
        float2 p = len > 1e-3 ? q[k] + d * (Grow / len) : q[k];
        VsOut o;
        o.pos = float4(p / half_, 0, 1);
        o.uv = 0;
        o.col = 1;
        s.Append(o);
    }
}

// A hole in an arm mask: what someone else's region censors stays censored.
float4 ps_hole(VsOut i) : SV_Target
{
    return 0.0;
}

// Debug: the arm triangles over the frame, coloured by what ps_arm_mask
// finds. Green: kept. Blue: the game drew something farther back than the
// arm. Red: something in front of it. Yellow: no depth read (0 or not finite).
float4 ps_arm_debug(VsOut i) : SV_Target
{
    float arm = 1.0 / i.uv.x;
    float scene = SceneDepth(i.pos);
    float3 c = !(scene > 0.0) || !(scene < 1e6) ? float3(1, 1, 0)
             : abs(scene - arm) <= ArmDepth.z ? float3(0, 1, 0)
             : scene > arm ? float3(0.2, 0.4, 1) : float3(1, 0.1, 0.1);
    return float4(c, 0.5);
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

// The second axis, cut to the blob's rounded box (faded over FadeW), tinted,
// with grain.
float4 ps_blur_v(QuadOut i) : SV_Target
{
    float3 col = Gauss(i.pos.xy);

    float2 p = i.pos.xy * PxScale + DisplayPos;
    float2 centre = (RectMin + RectMax) * 0.5;
    float2 half_ = (RectMax - RectMin) * 0.5;
    float r = min(Rounding, min(half_.x, half_.y));
    float2 q = abs(p - centre) - (half_ - r);
    float dist = length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
    float edge = (FadeW >= 0.75 ? saturate(-dist / FadeW) : saturate(0.5 - dist)) * MaskAt(i.pos);

    col = lerp(col, Tint.rgb, saturate(Tint.a));
    col += (Hash(i.pos.xy) - 0.5) * Grain * 0.25;
    return float4(col, edge);
}

// One axis of a minimum over Sigma texels either way: shrinks the arm mask,
// so the posed arm's edge, which can be off from the real one, stays censored.
float4 ps_erode(QuadOut i) : SV_Target
{
    int2 axis = int2(Direction.x > 0.0 ? 1 : 0, Direction.y > 0.0 ? 1 : 0);
    int2 p = int2(i.pos.xy);
    int reach = min((int)Sigma, 32);
    float m = Tex.Load(int3(p, 0)).r;
    [loop]
    for (int k = 1; k <= reach; k++)
        m = min(m, min(Tex.Load(int3(p + axis * k, 0)).r, Tex.Load(int3(p - axis * k, 0)).r));
    return m;
}
