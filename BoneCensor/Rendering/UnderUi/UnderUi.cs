using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Globalization;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using KernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace BoneCensor;

/// Censoring drawn into the game's frame before its nameplates and UI, so
/// they stay on top of it.
///
/// While it's on, the censor isn't drawn in UiBuilder.Draw at all: GameRender
/// calls Record on the main thread right after the game has recorded the
/// world, so the camera and skeletons are this frame's, and the painter
/// draws into a draw list of ours instead of ImGui's background list. (Drawn
/// in UiBuilder.Draw, a frame later, it trailed the image, in game
/// 2026-12-17.) The list is then copied into a frame (vertices, indices,
/// commands, and the GPU blobs, blurs and masks it calls for) and handed
/// over; the render thread replays it at GameRender's callback, into
/// RenderTargetManager+0x370 (the tonemapped image the nameplates and UI then
/// draw into), with ImGui's shading. Dalamud's blur is a callback only its
/// own renderer can draw, so blurs here are our own shader (underui.hlsl).
/// Pixelate and the arm pass read a copy of the frame taken there, which has
/// no UI in it. Silhouette shapes cut a layer to the body with a coverage
/// mask: BeginMask's triangles are drawn into it at 4x MSAA and resolved
/// (so its edge is anti-aliased), blurred when the layer has a soft edge,
/// and every draw until EndMask is faded by it (`Masked`, t1).
///
/// The main thread records frame N while the render thread still runs N-1,
/// so each callback carries the number of the frame recorded with it, and
/// the render thread draws exactly that one: frames wait in `ready` until
/// their callback comes, then go back to `pool`. Every texture a frame uses is AddRef'd when it's filled and released
/// when it's filled again, so a sticker freed meanwhile can't be drawn freed.
internal sealed unsafe class UnderUi : IDisposable
{
    /// Stands for the frame as it was before the UI (and before censoring)
    /// wherever a texture goes: Pixelate's and the arm pass's reads.
    public const nint SceneTexture = 1;

    private enum CmdKind : byte { Draw, Reset, Shape, Blur, MaskBegin, MaskEnd }

    private struct Cmd
    {
        public CmdKind Kind;
        public Vector4 Clip;
        public nint Tex;
        public uint VtxOffset, IdxOffset, ElemCount;
        public int Data;
    }

    private struct BlurCmd
    {
        public Vector2 Min, Max;
        public float Strength, Rounding, Grain, Fade;
        public Vector4 Tint;
    }

    /// One mask: its runs of triangles, the box it matters in (display px)
    /// and its softness (px). An arm mask (Arm) keeps only what the game
    /// drew at the arm's depth, then shrinks by Erode px.
    private struct MaskInfo
    {
        public int RunStart, RunCount;
        /// An arm mask's holes, drawn after its triangles: runs of their own.
        public int HoleRunStart, HoleRunCount;
        public Vector2 Lo, Hi;
        public float Soft;
        public bool Arm, Debug;
        public float Erode;
        public Vector4 Depth;
        /// Posed meshes drawn into an arm mask (Frame.Meshes), and the
        /// game's clip space onto the render target's for them.
        public int MeshStart, MeshCount;
        public Vector4 Ndc;
        /// A silhouette posed on the GPU: how far (px) its triangles grow.
        public float Grow;
    }

    /// A posed mesh in an arm mask: the mesh, and its first bone in the
    /// frame's Bones (five float4 a bone, PinnedTris.GpuBones).
    private readonly record struct MeshDraw(PinnedTris Mesh, int BoneBase);

    /// Matches the vertex input of vs_mesh: 36 bytes.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MeshVertex
    {
        public Vector3 Pos;
        public ushort B0, B1, B2, B3;
        public Vector4 Weight;
    }

    /// Matches cbuffer Mesh in underui.hlsl.
    [StructLayout(LayoutKind.Sequential)]
    private struct MeshParams
    {
        public uint BoneBase;
        public float MinDepth;
        public float Grow;
        public float Pad;
        public Vector4 Ndc;
    }

    /// A mesh's corners and triangles on the GPU, made the first time a
    /// frame draws it and kept while frames do. Render thread only.
    private sealed class GpuMesh
    {
        public ID3D11Buffer* Vb, Ib;
        public uint IndexCount;
        public long LastUsed;
    }

    /// A mask as recorded: corners maskPts[Start..] (and their view depths
    /// in maskDepth, for an arm mask), Count triangles; then, for an arm
    /// mask, HoleCount triangles cut out of it.
    private readonly record struct PendingMask(int Start, int Count, float Soft, Vector2 Lo, Vector2 Hi, bool Arm,
                                               float Erode, Vector4 Depth, bool Debug = false, int HoleCount = 0,
                                               int MeshStart = 0, int MeshCount = 0, Vector4 Ndc = default,
                                               float Grow = 0f);

    private sealed class Frame
    {
        public ImDrawVert[] Vtx = new ImDrawVert[4096];
        public ushort[] Idx = new ushort[8192];
        public Cmd[] Cmds = new Cmd[256];
        public GpuShapes.Params[] Shapes = new GpuShapes.Params[64];
        public BlurCmd[] Blurs = new BlurCmd[64];

        /// Mask triangles, in runs that each fit 16-bit indices; a
        /// MaskBegin command's Data is its entry in Masks.
        public (uint VtxOffset, uint IdxOffset, uint ElemCount)[] MaskRuns = new (uint, uint, uint)[16];
        public MaskInfo[] Masks = new MaskInfo[16];
        public MeshDraw[] Meshes = new MeshDraw[16];
        public Vector4[] Bones = new Vector4[1024];
        public int VtxCount, IdxCount, CmdCount, ShapeCount, BlurCount, MaskRunCount, MaskCount, MeshCount, BoneCount;
        public Vector2 DisplayPos, DisplaySize;
        public bool UsesScene, UsesDepth;
        public long Stamp, Seq;
        public readonly List<nint> Refs = new();

        public void Clear()
        {
            foreach (var r in Refs) ((IUnknown*)r)->Release();
            Refs.Clear();
            Array.Clear(Meshes, 0, MeshCount);      // let go of the meshes
            VtxCount = IdxCount = CmdCount = ShapeCount = BlurCount = MaskRunCount = MaskCount = MeshCount = BoneCount = 0;
            UsesScene = UsesDepth = false;
        }
    }

    /// Matches cbuffer Params in underui.hlsl.
    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public Vector2 DisplayPos, DisplaySize;
        public Vector2 RectMin, RectMax;
        public Vector2 TexelSize, Direction;
        public Vector4 Tint;
        public float Sigma, Rounding, Grain, PxScale;
        public float Masked, FadeW, MaskPad1, MaskPad2;
        public Vector4 ArmDepth;
        public Vector2 DepthScale, ArmPad;
    }

    private readonly GpuShapes shapes;
    private readonly GameRender render;

    // Main thread: our draw list, and the last frame number.
    private ImDrawList* list;
    private long seq;
    private readonly HashSet<nint> refd = new();
    private readonly List<BlurCmd> blurs = new(64);
    private readonly List<PendingMask> masks = new(16);
    private readonly List<Vector2> maskPts = new(4096);
    private readonly List<float> maskDepth = new(4096);
    private readonly List<MeshDraw> meshDraws = new(16);
    private readonly List<Vector4> meshBones = new(4096);

    private bool active, wanted;

    // The font atlas, as the background list starts on it, taken in Want:
    // Record runs between ImGui frames, where GetBackgroundDrawList reads
    // the current window's viewport, which is null then (crashed the game
    // on loading, 2026-12-17).
    private ImTextureID fontTexture;

    /// The censor's drawing, run by GameRender on the main thread once the
    /// world is recorded, between BeginFrame and EndFrame.
    public Action? Record;

    // Shared, under `gate`: finished frames waiting for their callback, oldest
    // first, and frames free to fill.
    private readonly object gate = new();
    private readonly List<Frame> ready = new(4);
    private readonly Stack<Frame> pool = new();
    private const int MaxReady = 4;

    // Render thread: the frame being drawn, and our D3D11 objects.
    private Frame? drawing;
    private ID3D11Device* device;
    private ID3D11VertexShader* vsImgui, vsQuad;
    private ID3D11PixelShader* psImgui, psScene, psBlurH, psBlurV, psMask, psArmMask, psArmDebug, psErode, psHole;
    private ID3D11VertexShader* vsMesh;
    private ID3D11GeometryShader* gsGrow;
    private ID3D11PixelShader* psArmMesh, psArmMeshDebug;
    private ID3D11InputLayout* meshLayout;
    private ID3D11Buffer* meshConstants, bones;
    private ID3D11ShaderResourceView* bonesSrv;
    private int bonesSize;
    private readonly Dictionary<PinnedTris, GpuMesh> gpuMeshes = new(ReferenceEqualityComparer.Instance);
    private readonly List<PinnedTris> staleMeshes = new();
    private long drawCount;
    private ID3D11InputLayout* layout;
    private ID3D11Buffer* constants, vb, ib;
    private int vbSize, ibSize;
    private ID3D11BlendState* blend, opaque;
    private ID3D11RasterizerState* raster;
    private ID3D11DepthStencilState* noDepth;
    private MaskTargets mask;
    private bool masking;
    private ID3D11SamplerState* linear;
    private Copy scene, blurA, blurB;
    private bool initialised, failed;

    // cimgui, for a draw list that isn't any window's.
    private static delegate* unmanaged<void*> getSharedData;
    private static delegate* unmanaged<void*, ImDrawList*> newList;
    private static delegate* unmanaged<ImDrawList*, void> destroyList;
    private static delegate* unmanaged<ImDrawList*, void> resetList;

    /// Why the last frame wasn't drawn under the UI, or empty, for the Debug tab.
    public string Problem { get; private set; } = string.Empty;

    /// How the arm pass last read the game's depth, for the Debug tab.
    public string ArmStatus { get; private set; } = "not used yet";

    /// Which of the game's textures the arm pass compares depths with: its
    /// depth buffer (RenderTargetManager+0x70), or its ViewPosition (+0x110).
    public bool ArmsReadViewPosition;

    /// Draw the arm triangles over the frame, coloured by the depth test.
    public bool ArmsDebug;

    /// The arm masks and triangles recorded last frame, and the depth line
    /// they used, for the Debug tab. Main thread.
    public string ArmRecorded { get; private set; } = "none yet";
    private int armMasks, armTris;

    public UnderUi(GpuShapes shapes)
    {
        this.shapes = shapes;
        render = new GameRender(RecordFrame, Draw);
    }

    /// Whether the hook is in; without it everything stays on the overlay.
    public bool Available => render.Ok && !failed;

    public string Status => !render.Ok ? render.Status
                          : failed ? "failed, see the log"
                          : !wanted ? "ready (off)"
                          : Problem.Length > 0 ? $"on, but {Problem}"
                          : $"on ({GameRender.Executed} frames drawn)";

    /// While Record runs: the censor goes into our list. That's between
    /// ImGui frames, on the main thread: nothing drawing then may call ImGui
    /// functions that need a current window (Get*DrawList, Begin, ...).
    /// The font, its size and the shared draw data are still the last
    /// frame's, which is what text and fills need.
    public bool Active => active;
    public ImDrawListPtr List => new(list);
    public bool Is(ImDrawListPtr dl) => active && dl.Handle == list;

    // ================= main thread =================

    /// Once a frame, from UiBuilder.Draw: whether the censor is drawn under
    /// the UI from now on (by Record, from the hook). False: draw it there
    /// as an overlay, as before.
    public bool Want(bool want, bool underNameplates)
    {
        wanted = want && Available && EnsureList();
        if (wanted) fontTexture = ImGui.GetBackgroundDrawList().Handle->CmdHeader.TextureId;
        render.UnderNameplates = underNameplates;
        render.Wanted = wanted;
        return wanted;
    }

    private long RecordFrame()
    {
        if (!wanted || Record == null || fontTexture.Handle == 0) return 0;

        BeginFrame();
        try
        {
            Record();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "BoneCensor draw failed");
        }
        finally
        {
            EndFrame();
        }

        return seq;
    }

    private void BeginFrame()
    {
        active = true;

        resetList(list);
        var vp = ImGuiHelpers.MainViewport;
        var dl = List;
        dl.PushClipRect(vp.Pos, vp.Pos + vp.Size);
        // The font atlas, which text and plain fills draw from.
        dl.PushTextureID(fontTexture);
        blurs.Clear();
        masks.Clear();
        maskPts.Clear();
        maskDepth.Clear();
        meshDraws.Clear();
        meshBones.Clear();
        armMasks = armTris = 0;
    }

    /// After the painter: copies the list into a frame for the render thread.
    private void EndFrame()
    {
        active = false;

        Frame f;
        lock (gate) f = pool.Count > 0 ? pool.Pop() : new Frame();
        f.Clear();
        f.Seq = ++seq;
        refd.Clear();
        var vp = ImGuiHelpers.MainViewport;
        f.DisplayPos = vp.Pos;
        f.DisplaySize = vp.Size;
        f.Stamp = Environment.TickCount64;

        var dl = List;
        var vtx = dl.VtxBuffer;
        var idx = dl.IdxBuffer;
        Fit(ref f.Vtx, vtx.Size);
        Fit(ref f.Idx, idx.Size);
        new ReadOnlySpan<ImDrawVert>(vtx.Data, vtx.Size).CopyTo(f.Vtx);
        new ReadOnlySpan<ushort>(idx.Data, idx.Size).CopyTo(f.Idx);
        f.VtxCount = vtx.Size;
        f.IdxCount = idx.Size;

        var shapeCallback = GpuShapes.Callback;
        var blurCallback = (nint)(delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&BlurMarker;
        var maskCallback = (nint)(delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&MaskMarker;
        var reset = (nint)ImDrawCallbackEnum.ResetRenderState;

        Fit(ref f.Meshes, meshDraws.Count);
        meshDraws.CopyTo(f.Meshes);
        f.MeshCount = meshDraws.Count;
        Fit(ref f.Bones, meshBones.Count);
        meshBones.CopyTo(f.Bones);
        f.BoneCount = meshBones.Count;

        var cmds = dl.CmdBuffer;
        Fit(ref f.Cmds, cmds.Size);
        for (var i = 0; i < cmds.Size; i++)
        {
            var c = cmds[i];
            var cb = (nint)c.UserCallback;
            var cmd = new Cmd { Clip = c.ClipRect };

            if (cb == 0)
            {
                if (c.ElemCount == 0) continue;
                cmd.Kind = CmdKind.Draw;
                cmd.Tex = (nint)c.TextureId.Handle;
                cmd.VtxOffset = c.VtxOffset;
                cmd.IdxOffset = c.IdxOffset;
                cmd.ElemCount = c.ElemCount;
                Use(f, cmd.Tex);
            }
            else if (cb == reset)
            {
                cmd.Kind = CmdKind.Reset;
            }
            else if (cb == shapeCallback)
            {
                if (!shapes.TryGetQueued((int)(nint)c.UserCallbackData, out var p)) continue;
                Fit(ref f.Shapes, f.ShapeCount + 1);
                cmd.Kind = CmdKind.Shape;
                cmd.Data = f.ShapeCount;
                f.Shapes[f.ShapeCount++] = p;
                Use(f, p.Frame);
            }
            else if (cb == blurCallback)
            {
                var b = (int)(nint)c.UserCallbackData;
                if ((uint)b >= (uint)blurs.Count) continue;
                Fit(ref f.Blurs, f.BlurCount + 1);
                cmd.Kind = CmdKind.Blur;
                cmd.Data = f.BlurCount;
                f.Blurs[f.BlurCount++] = blurs[b];
            }
            else if (cb == maskCallback)
            {
                var m = (int)(nint)c.UserCallbackData;
                if (m < 0) cmd.Kind = CmdKind.MaskEnd;
                else if (m < masks.Count)
                {
                    var mk = masks[m];
                    var runStart = f.MaskRunCount;
                    var runs = AddMask(f, mk.Start, mk.Count, mk.Arm);
                    var holeStart = f.MaskRunCount;
                    var holeRuns = AddMask(f, mk.Start + 3 * mk.Count, mk.HoleCount, false);
                    Fit(ref f.Masks, f.MaskCount + 1);
                    f.Masks[f.MaskCount] = new MaskInfo
                    {
                        RunStart = runStart, RunCount = (int)runs, HoleRunStart = holeStart, HoleRunCount = (int)holeRuns,
                        MeshStart = mk.MeshStart, MeshCount = mk.MeshCount, Ndc = mk.Ndc, Grow = mk.Grow,
                        Lo = mk.Lo, Hi = mk.Hi, Soft = mk.Soft,
                        Arm = mk.Arm, Erode = mk.Erode, Depth = mk.Depth, Debug = mk.Debug,
                    };
                    f.UsesDepth |= mk.Arm;
                    cmd.Kind = CmdKind.MaskBegin;
                    cmd.Data = f.MaskCount++;
                }
                else continue;
            }
            else continue;    // nobody else's callbacks go in this list

            f.Cmds[f.CmdCount++] = cmd;
        }

        lock (gate)
        {
            ready.Add(f);

            // The render thread has fallen behind or stopped calling: drop the oldest.
            while (ready.Count > MaxReady)
            {
                pool.Push(ready[0]);
                ready.RemoveAt(0);
            }
        }
    }

    /// A blur over [min, max], drawn by our shader at the replay.
    public void AddBlur(ImDrawListPtr dl, Vector2 min, Vector2 max, float strength, float rounding, Vector4 tint,
                        float grain, float fade = 0f)
    {
        var index = blurs.Count;
        blurs.Add(new BlurCmd
        {
            Min = min, Max = max, Strength = strength, Rounding = rounding, Tint = tint, Grain = grain, Fade = fade,
        });
        var cb = (delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&BlurMarker;
        ImGuiNative.AddCallback(dl, (delegate*<ImDrawList*, ImDrawCmd*, void>)cb, (void*)(nint)index);
    }

    // Marks blur commands in our list; never called (the list isn't Dalamud's).
    [UnmanagedCallersOnly]
    private static void BlurMarker(ImDrawList* list, ImDrawCmd* cmd)
    {
    }

    // Marks the start (data = mask) and end (data = -1) of a masked layer.
    [UnmanagedCallersOnly]
    private static void MaskMarker(ImDrawList* list, ImDrawCmd* cmd)
    {
    }

    /// From here to EndMask, what's drawn into `dl` only lands on `tris`,
    /// each pushed `grow` pixels out from its middle, with an anti-aliased
    /// edge that fades over `soft` pixels more.
    public void BeginMask(ImDrawListPtr dl, ScreenTris tris, float grow, float soft)
    {
        var start = maskPts.Count;
        var lo = new Vector2(float.MaxValue);
        var hi = new Vector2(float.MinValue);
        for (var i = 0; i < tris.Count; i++)
        {
            var a = new Vector2(tris.Ax[i], tris.Ay[i]);
            var b = new Vector2(tris.Bx[i], tris.By[i]);
            var c = new Vector2(tris.Cx[i], tris.Cy[i]);
            if (grow > 0f)
            {
                var mid = (a + b + c) / 3f;
                a = Out(a, mid, grow);
                b = Out(b, mid, grow);
                c = Out(c, mid, grow);
            }

            maskPts.Add(a);
            maskPts.Add(b);
            maskPts.Add(c);
            maskDepth.Add(0f);              // in step with maskPts; unused here
            maskDepth.Add(0f);
            maskDepth.Add(0f);
            lo = Vector2.Min(lo, Vector2.Min(a, Vector2.Min(b, c)));
            hi = Vector2.Max(hi, Vector2.Max(a, Vector2.Max(b, c)));
        }

        var index = masks.Count;
        masks.Add(new PendingMask(start, tris.Count, soft, lo, hi, false, 0f, default));
        var cb = (delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&MaskMarker;
        ImGuiNative.AddCallback(dl, (delegate*<ImDrawList*, ImDrawCmd*, void>)cb, (void*)(nint)index);
    }

    /// From here to EndMask, what's drawn into `dl` only lands where one of
    /// `arms` is what the game drew: where its depth matches the game's
    /// within `match` metres. Less `holes` (display px boxes), which stay
    /// censored whatever is there. Then shrunk by `erode` px, so the posed
    /// arm's edge stays censored (and the holes grow by as much). Only
    /// [lo, hi] (display px) is kept right; draw nothing masked outside
    /// it. Leaves out triangles that can't reach it.
    public void BeginArmMask(ImDrawListPtr dl, IReadOnlyList<ScreenTris> arms, Vector2 lo, Vector2 hi, float match,
                             float erode, IReadOnlyList<Blob>? holes = null)
    {
        var start = maskPts.Count;
        var count = 0;
        var reachLo = lo - new Vector2(erode + 1f);
        var reachHi = hi + new Vector2(erode + 1f);
        foreach (var t in arms)
            for (var i = 0; i < t.Count; i++)
            {
                if (MathF.Max(t.Ax[i], MathF.Max(t.Bx[i], t.Cx[i])) < reachLo.X ||
                    MathF.Min(t.Ax[i], MathF.Min(t.Bx[i], t.Cx[i])) > reachHi.X ||
                    MathF.Max(t.Ay[i], MathF.Max(t.By[i], t.Cy[i])) < reachLo.Y ||
                    MathF.Min(t.Ay[i], MathF.Min(t.By[i], t.Cy[i])) > reachHi.Y) continue;

                maskPts.Add(new Vector2(t.Ax[i], t.Ay[i]));
                maskPts.Add(new Vector2(t.Bx[i], t.By[i]));
                maskPts.Add(new Vector2(t.Cx[i], t.Cy[i]));
                maskDepth.Add(t.Za[i]);
                maskDepth.Add(t.Zb[i]);
                maskDepth.Add(t.Zc[i]);
                count++;
            }

        var holeCount = AddHoles(holes, reachLo, reachHi);

        DepthLine(Projection.ViewProj, out var a, out var b);
        armMasks++;
        armTris += count;
        ArmRecorded = string.Create(CultureInfo.InvariantCulture,
                                    $"{armMasks} mask(s), {armTris} arm triangles near regions; depth = {a:G4} + {b:G4} / view depth");
        var index = masks.Count;
        masks.Add(new PendingMask(start, count, 0f, lo, hi, true, MathF.Max(erode, 0f),
                                  new Vector4(a, b, match, ArmsReadViewPosition ? 1f : 0f), ArmsDebug, holeCount));
        var cb = (delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&MaskMarker;
        ImGuiNative.AddCallback(dl, (delegate*<ImDrawList*, ImDrawCmd*, void>)cb, (void*)(nint)index);
    }

    /// As the other BeginArmMask, but the parts are posed on the GPU: each
    /// mesh (blended PinnedTris) with its skeleton `live`, as this frame's
    /// bone matrices, instead of triangles already on screen. The whole
    /// mesh is drawn, cut to [lo, hi] there.
    public void BeginArmMask(ImDrawListPtr dl, IReadOnlyList<(PinnedTris Tris, IReadOnlyDictionary<string, BoneXf> Live)> meshes,
                             Vector2 lo, Vector2 hi, float match, float erode, IReadOnlyList<Blob>? holes = null)
    {
        var start = maskPts.Count;
        var meshStart = meshDraws.Count;
        var vp = Projection.ViewProj;
        var count = 0;
        foreach (var (t, live) in meshes)
        {
            if (!t.Blended || t.Count == 0 || t.BoneNames.Length == 0) continue;
            meshDraws.Add(new MeshDraw(t, meshBones.Count / 5));
            t.GpuBones(live, vp, meshBones);
            count += t.Count;
        }

        var holeCount = AddHoles(holes, lo - new Vector2(erode + 1f), hi + new Vector2(erode + 1f));

        var ndc = GameToTarget();

        DepthLine(vp, out var a, out var b);
        armMasks++;
        armTris += count;
        ArmRecorded = string.Create(CultureInfo.InvariantCulture,
                                    $"{armMasks} mask(s), {armTris} triangles posed on the GPU; depth = {a:G4} + {b:G4} / view depth");
        var index = masks.Count;
        masks.Add(new PendingMask(start, 0, 0f, lo, hi, true, MathF.Max(erode, 0f),
                                  new Vector4(a, b, match, ArmsReadViewPosition ? 1f : 0f), ArmsDebug, holeCount,
                                  meshStart, meshDraws.Count - meshStart, ndc));
        var cb = (delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&MaskMarker;
        ImGuiNative.AddCallback(dl, (delegate*<ImDrawList*, ImDrawCmd*, void>)cb, (void*)(nint)index);
    }

    /// From here to EndMask, what's drawn into `dl` only lands on `mesh`
    /// (blended PinnedTris), posed on the GPU with `live`, each triangle
    /// pushed `grow` pixels out from its middle, with an anti-aliased edge
    /// that fades over `soft` pixels more. As the other BeginMask, but the
    /// box it matters in, [lo, hi] (display px), is given: the soft edge is
    /// only made there.
    public void BeginMask(ImDrawListPtr dl, PinnedTris mesh, IReadOnlyDictionary<string, BoneXf> live, float grow,
                          float soft, Vector2 lo, Vector2 hi)
    {
        var meshStart = meshDraws.Count;
        meshDraws.Add(new MeshDraw(mesh, meshBones.Count / 5));
        mesh.GpuBones(live, Projection.ViewProj, meshBones);

        var index = masks.Count;
        masks.Add(new PendingMask(maskPts.Count, 0, soft, lo, hi, false, 0f, default, false, 0, meshStart, 1,
                                  GameToTarget(), grow));
        var cb = (delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&MaskMarker;
        ImGuiNative.AddCallback(dl, (delegate*<ImDrawList*, ImDrawCmd*, void>)cb, (void*)(nint)index);
    }

    /// The game's clip x / w, y / w (its viewport) onto ours (ImGui's
    /// display): xy * result.xy + result.zw.
    private static Vector4 GameToTarget()
    {
        var display = ImGuiHelpers.MainViewport;
        var vMin = Projection.ViewMin;
        var vSize = Projection.ViewMax - vMin;
        var ds = display.Size;
        return new Vector4(vSize.X / ds.X, vSize.Y / ds.Y,
                           (vMin.X + 0.5f * vSize.X - display.Pos.X) * 2f / ds.X - 1f,
                           1f - (vMin.Y + 0.5f * vSize.Y - display.Pos.Y) * 2f / ds.Y);
    }

    /// Holes (display px boxes) reaching [reachLo, reachHi] into maskPts,
    /// two triangles each. Returns how many triangles.
    private int AddHoles(IReadOnlyList<Blob>? holes, Vector2 reachLo, Vector2 reachHi)
    {
        var holeCount = 0;
        if (holes == null) return 0;
        foreach (var h in holes)
        {
            if (h.Max.X < reachLo.X || h.Min.X > reachHi.X || h.Max.Y < reachLo.Y || h.Min.Y > reachHi.Y) continue;
            var c0 = h.Min;
            var c1 = new Vector2(h.Max.X, h.Min.Y);
            var c2 = h.Max;
            var c3 = new Vector2(h.Min.X, h.Max.Y);
            maskPts.Add(c0); maskPts.Add(c1); maskPts.Add(c2);
            maskPts.Add(c0); maskPts.Add(c2); maskPts.Add(c3);
            for (var k = 0; k < 6; k++) maskDepth.Add(0f);
            holeCount += 2;
        }

        return holeCount;
    }

    /// The depth buffer's value d at view depth w, as d = a + b / w, from
    /// this frame's camera: clip z and clip w are both straight lines in
    /// the world, and for a perspective camera z's runs along w's. (The
    /// game's is reversed and infinite, a = 0, b = the near plane;
    /// Hearthlight's notes.)
    internal static void DepthLine(in Matrix4x4 m, out float a, out float b)
    {
        var g = new Vector3(m.M14, m.M24, m.M34);
        var len2 = g.LengthSquared();
        if (len2 < 1e-12f)
        {
            a = b = 0f;
            return;
        }

        a = Vector3.Dot(new Vector3(m.M13, m.M23, m.M33), g) / len2;
        b = m.M43 - a * m.M44;
    }

    public void EndMask(ImDrawListPtr dl)
    {
        var cb = (delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&MaskMarker;
        ImGuiNative.AddCallback(dl, (delegate*<ImDrawList*, ImDrawCmd*, void>)cb, (void*)(nint)(-1));
    }

    private static Vector2 Out(Vector2 p, Vector2 mid, float grow)
    {
        var d = p - mid;
        var len = d.Length();
        return len > 1e-3f ? p + d * (grow / len) : p;
    }

    /// `count` triangles (corners from maskPts at `start`) appended to the
    /// frame's geometry, in runs of at most 21,845 (65,535 corners). An arm
    /// mask's corners carry 1 / their view depth in uv.x. Returns how many runs.
    private uint AddMask(Frame f, int start, int count, bool arm)
    {
        const int Run = 65535 / 3;
        var runs = 0u;
        for (var done = 0; done < count; done += Run)
        {
            var n = Math.Min(Run, count - done);
            Fit(ref f.Vtx, f.VtxCount + 3 * n);
            Fit(ref f.Idx, f.IdxCount + 3 * n);
            Fit(ref f.MaskRuns, f.MaskRunCount + 1);
            f.MaskRuns[f.MaskRunCount++] = ((uint)f.VtxCount, (uint)f.IdxCount, (uint)(3 * n));

            for (var k = 0; k < 3 * n; k++)
            {
                var at = start + done * 3 + k;
                var uv = arm ? new Vector2(1f / maskDepth[at], 0f) : default;
                f.Vtx[f.VtxCount + k] = new ImDrawVert { Pos = maskPts[at], Uv = uv, Col = 0xFFFFFFFF };
                f.Idx[f.IdxCount + k] = (ushort)k;
            }

            f.VtxCount += 3 * n;
            f.IdxCount += 3 * n;
            runs++;
        }

        return runs;
    }

    private void Use(Frame f, nint tex)
    {
        if (tex == SceneTexture)
        {
            f.UsesScene = true;
            return;
        }

        if (tex == 0 || !refd.Add(tex)) return;
        ((IUnknown*)tex)->AddRef();
        f.Refs.Add(tex);
    }

    private static void Fit<T>(ref T[] a, int n)
    {
        if (a.Length < n) Array.Resize(ref a, Math.Max(n, a.Length * 2));
    }

    private bool EnsureList()
    {
        if (list != null) return true;
        try
        {
            var lib = NativeLibrary.Load("cimgui", typeof(ImGui).Assembly, null);
            getSharedData = (delegate* unmanaged<void*>)NativeLibrary.GetExport(lib, "igGetDrawListSharedData");
            newList = (delegate* unmanaged<void*, ImDrawList*>)NativeLibrary.GetExport(lib, "ImDrawList_ImDrawList");
            destroyList = (delegate* unmanaged<ImDrawList*, void>)NativeLibrary.GetExport(lib, "ImDrawList_destroy");
            resetList = (delegate* unmanaged<ImDrawList*, void>)NativeLibrary.GetExport(lib, "ImDrawList__ResetForNewFrame");
            list = newList(getSharedData());
            return list != null;
        }
        catch (Exception ex)
        {
            failed = true;
            Svc.Log.Warning(ex, "[BoneCensor] Couldn't make a draw list for drawing under the UI; staying on the overlay");
            return false;
        }
    }

    // ================= render thread =================

    /// At frame `seq`'s callback. Draws the frame recorded with it; if that
    /// one was dropped, the newest before it, else the last one drawn, so a
    /// region is never left bare for a frame.
    private void Draw(nint seq)
    {
        lock (gate)
        {
            var pick = -1;
            for (var i = 0; i < ready.Count && ready[i].Seq <= seq; i++) pick = i;
            if (pick >= 0)
            {
                if (drawing != null) pool.Push(drawing);
                drawing = ready[pick];
                for (var i = 0; i < pick; i++) pool.Push(ready[i]);
                ready.RemoveRange(0, pick + 1);
            }
        }

        var f = drawing;

        // Nothing new for a while (censoring went off, or the plugin is
        // going): draw nothing rather than a frozen censor.
        if (f == null || f.CmdCount == 0 || Environment.TickCount64 - f.Stamp > 250) return;

        var ctx = (ID3D11DeviceContext*)KernelDevice.Instance()->D3D11DeviceContext;
        if (ctx == null) return;
        if (!initialised && !Init()) return;

        var target = Final();
        if (target == null) { Problem = "the game's frame isn't there"; return; }
        if (target->MipRenderTargets == null) { Problem = "the game's frame has no render target"; return; }
        var tex = (ID3D11Texture2D*)target->D3D11Texture2D;
        var rtv = (ID3D11RenderTargetView*)target->GetMipRenderTarget(0)->D3D11RenderTargetViewOrDepthStencilView;
        if (tex == null || rtv == null) { Problem = "the game's frame has no render target"; return; }

        var state = default(StateBlock);
        state.Save(ctx);
        try
        {
            Replay(ctx, f, target, tex, rtv);
            Problem = string.Empty;
        }
        catch (Exception ex)
        {
            failed = true;
            Svc.Log.Error(ex, "[BoneCensor] Drawing under the UI failed; back to the overlay");
        }
        finally
        {
            state.Restore(ctx);
        }
    }

    /// RenderTargetManager+0x370: the tonemapped image the UI draws into,
    /// and that list 31 then copies to the back buffer (Hearthlight's frame dumps).
    private static KernelTexture* Final()
    {
        var m = RenderTargetManager.Instance();
        return m == null ? null : *(KernelTexture**)((byte*)m + 0x370);
    }

    private void Replay(ID3D11DeviceContext* ctx, Frame f, KernelTexture* target, ID3D11Texture2D* tex,
                        ID3D11RenderTargetView* rtv)
    {
        var w = target->ActualWidth;
        var h = target->ActualHeight;
        if (w == 0 || h == 0 || f.DisplaySize.X < 1f || f.DisplaySize.Y < 1f) return;
        var scale = new Vector2(w / f.DisplaySize.X, h / f.DisplaySize.Y);

        if (f.UsesScene && !scene.Update(device, ctx, target, tex, false))
        {
            Problem = "couldn't copy the frame";
            return;
        }

        if (f.BlurCount > 0 && (!blurA.Ensure(device, target, tex, false) || !blurB.Ensure(device, target, tex, true)))
        {
            Problem = "couldn't make the blur's textures";
            return;
        }

        if (f.MaskCount > 0 && !mask.Ensure(device, tex))
        {
            Problem = "couldn't make the mask for silhouette shapes";
            return;
        }

        depthSrv = null;
        if (f.UsesDepth) depthSrv = ArmDepth(w, h, out depthScale);

        Upload(ctx, f);
        if (f.BoneCount > 0 && !UploadBones(ctx, f)) f.MeshCount = 0;
        drawCount++;
        if (drawCount % 120 == 0) ForgetMeshes();
        masking = false;

        var viewport = new D3D11_VIEWPORT { Width = w, Height = h, MaxDepth = 1f };
        var p = new Params { DisplayPos = f.DisplayPos, DisplaySize = f.DisplaySize, PxScale = 1f / scale.X };
        SetImgui(ctx, rtv, viewport, p);

        for (var i = 0; i < f.CmdCount; i++)
        {
            ref readonly var c = ref f.Cmds[i];
            var sc = Scissor(c.Clip, f.DisplayPos, scale, w, h);
            switch (c.Kind)
            {
                case CmdKind.Draw:
                {
                    if (sc.left >= sc.right || sc.top >= sc.bottom) break;
                    ctx->RSSetScissorRects(1, &sc);
                    var fromScene = c.Tex == SceneTexture;
                    var srv = fromScene ? scene.Srv : (ID3D11ShaderResourceView*)c.Tex;
                    ctx->PSSetShaderResources(0, 1, &srv);
                    if (fromScene) ctx->PSSetShader(psScene, null, 0);
                    ctx->DrawIndexed(c.ElemCount, c.IdxOffset, (int)c.VtxOffset);
                    if (fromScene) ctx->PSSetShader(psImgui, null, 0);
                    break;
                }

                case CmdKind.Reset:
                    SetImgui(ctx, rtv, viewport, p);
                    break;

                case CmdKind.Shape:
                {
                    var sp = f.Shapes[c.Data];
                    if (sp.Frame == SceneTexture) sp.Frame = (nint)scene.Srv;
                    sp.PxScale = 1f / scale.X;
                    sp.Masked = masking ? 1f : 0f;
                    var s = linear;
                    ctx->PSSetSamplers(0, 1, &s);
                    shapes.DrawOn(ctx, sp, sc);
                    SetImgui(ctx, rtv, viewport, p);
                    break;
                }

                case CmdKind.Blur:
                    Blur(ctx, f.Blurs[c.Data], rtv, tex, viewport, p, scale, sc, w, h);
                    SetImgui(ctx, rtv, viewport, p);
                    break;

                case CmdKind.MaskBegin:
                    // The triangles into the mask; from here on, draws are
                    // faded by it (SetImgui binds it while masking).
                    masking = false;
                    DrawMask(ctx, f, f.Masks[c.Data], viewport, p, scale);
                    if (f.Masks[c.Data].Debug) DrawArmDebug(ctx, f, f.Masks[c.Data], rtv, viewport, p, w, h);
                    masking = true;
                    SetImgui(ctx, rtv, viewport, p);
                    break;

                case CmdKind.MaskEnd:
                    masking = false;
                    SetImgui(ctx, rtv, viewport, p);
                    break;
            }
        }
    }

    // Render thread: the game's depth for this frame's arm masks, null when
    // it can't be read (then they stay empty: no arm shows).
    private ID3D11ShaderResourceView* depthSrv;
    private Vector2 depthScale;
    private nint checkedDepth;
    private bool depthUsable;

    /// The arm pass's depth texture: the game's depth buffer, which the
    /// nameplates are drawn against right after us, or its ViewPosition.
    private ID3D11ShaderResourceView* ArmDepth(uint w, uint h, out Vector2 scale)
    {
        scale = Vector2.One;
        var viewPos = ArmsReadViewPosition;
        var m = RenderTargetManager.Instance();
        var t = m == null ? null : *(KernelTexture**)((byte*)m + (viewPos ? 0x110 : 0x70));
        var name = viewPos ? "ViewPosition" : "depth buffer";
        var srv = t == null ? null : (ID3D11ShaderResourceView*)t->D3D11ShaderResourceView;
        if (srv == null)
        {
            ArmStatus = $"the game's {name} isn't there; no arm shows";
            return null;
        }

        // Load() here reads a single-sampled texture only.
        if (checkedDepth != (nint)srv)
        {
            D3D11_SHADER_RESOURCE_VIEW_DESC d;
            srv->GetDesc(&d);
            depthUsable = d.ViewDimension == D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D;
            checkedDepth = (nint)srv;
            ArmStatus = depthUsable
                ? $"reading the game's {name} ({t->ActualWidth}x{t->ActualHeight}, format {(int)d.Format})"
                : $"the game's {name} is a {d.ViewDimension} view, not a plain texture; no arm shows";
        }

        if (!depthUsable) return null;
        scale = new Vector2((float)t->ActualWidth / w, (float)t->ActualHeight / h);
        return srv;
    }

    private static RECT Scissor(Vector4 clip, Vector2 displayPos, Vector2 scale, uint w, uint h)
        => new((int)Math.Clamp(MathF.Floor((clip.X - displayPos.X) * scale.X), 0, w),
               (int)Math.Clamp(MathF.Floor((clip.Y - displayPos.Y) * scale.Y), 0, h),
               (int)Math.Clamp(MathF.Ceiling((clip.Z - displayPos.X) * scale.X), 0, w),
               (int)Math.Clamp(MathF.Ceiling((clip.W - displayPos.Y) * scale.Y), 0, h));

    private void Upload(ID3D11DeviceContext* ctx, Frame f)
    {
        if (vb == null || vbSize < f.VtxCount)
        {
            if (vb != null) vb->Release();
            vbSize = Math.Max(f.VtxCount + 4096, vbSize * 2);
            vb = MakeBuffer((uint)(vbSize * sizeof(ImDrawVert)), D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER);
        }

        if (ib == null || ibSize < f.IdxCount)
        {
            if (ib != null) ib->Release();
            ibSize = Math.Max(f.IdxCount + 8192, ibSize * 2);
            ib = MakeBuffer((uint)(ibSize * sizeof(ushort)), D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER);
        }

        D3D11_MAPPED_SUBRESOURCE m;
        Check(ctx->Map((ID3D11Resource*)vb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &m));
        f.Vtx.AsSpan(0, f.VtxCount).CopyTo(new Span<ImDrawVert>(m.pData, f.VtxCount));
        ctx->Unmap((ID3D11Resource*)vb, 0);
        Check(ctx->Map((ID3D11Resource*)ib, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &m));
        f.Idx.AsSpan(0, f.IdxCount).CopyTo(new Span<ushort>(m.pData, f.IdxCount));
        ctx->Unmap((ID3D11Resource*)ib, 0);
    }

    private ID3D11Buffer* MakeBuffer(uint bytes, D3D11_BIND_FLAG bind)
    {
        var d = new D3D11_BUFFER_DESC
        {
            ByteWidth = bytes,
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)bind,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* b;
        Check(device->CreateBuffer(&d, null, &b));
        return b;
    }

    private void SetConstants(ID3D11DeviceContext* ctx, in Params p)
    {
        D3D11_MAPPED_SUBRESOURCE m;
        Check(ctx->Map((ID3D11Resource*)constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &m));
        *(Params*)m.pData = p;
        ctx->Unmap((ID3D11Resource*)constants, 0);
    }

    /// ImGui's pipeline over the frame: straight alpha, scissored, no depth.
    private void SetImgui(ID3D11DeviceContext* ctx, ID3D11RenderTargetView* rtv, in D3D11_VIEWPORT viewport,
                          Params p)
    {
        p.Masked = masking ? 1f : 0f;
        SetConstants(ctx, p);
        ctx->OMSetRenderTargets(1, &rtv, null);
        var m = masking ? mask.Srv : null;
        ctx->PSSetShaderResources(1, 1, &m);
        fixed (D3D11_VIEWPORT* v = &viewport) ctx->RSSetViewports(1, v);

        var stride = (uint)sizeof(ImDrawVert);
        var offset = 0u;
        var b = vb;
        ctx->IASetInputLayout(layout);
        ctx->IASetVertexBuffers(0, 1, &b, &stride, &offset);
        ctx->IASetIndexBuffer(ib, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vsImgui, null, 0);
        ctx->PSSetShader(psImgui, null, 0);
        var cb = constants;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var s = linear;
        ctx->PSSetSamplers(0, 1, &s);
        var factor = stackalloc float[4];
        ctx->OMSetBlendState(blend, factor, 0xFFFFFFFF);
        ctx->OMSetDepthStencilState(noDepth, 0);
        ctx->RSSetState(raster);
        ctx->GSSetShader(null, null, 0);
        ctx->HSSetShader(null, null, 0);
        ctx->DSSetShader(null, null, 0);
    }

    /// A separable Gaussian: copy what's under the blob (and as far around
    /// as the blur reaches) out of the frame, blur it across into a second
    /// texture, then down into the frame, cut to the blob, tinted.
    private void Blur(ID3D11DeviceContext* ctx, in BlurCmd b, ID3D11RenderTargetView* rtv, ID3D11Texture2D* tex,
                      in D3D11_VIEWPORT viewport, Params p, Vector2 scale, RECT clip, uint w, uint h)
    {
        p.Masked = masking ? 1f : 0f;

        // Dalamud's strength 1.5 is a light blur, 16 a heavy one.
        var sigma = MathF.Max(b.Strength, 0.25f) * 2.5f * scale.X;
        var reach = MathF.Min(sigma * 3f, 96f) + 2f;

        var lo = (b.Min - p.DisplayPos) * scale;
        var hi = (b.Max - p.DisplayPos) * scale;
        var x0 = (int)Math.Clamp(MathF.Floor(MathF.Max(lo.X, clip.left)), 0, w);
        var y0 = (int)Math.Clamp(MathF.Floor(MathF.Max(lo.Y, clip.top)), 0, h);
        var x1 = (int)Math.Clamp(MathF.Ceiling(MathF.Min(hi.X, clip.right)), 0, w);
        var y1 = (int)Math.Clamp(MathF.Ceiling(MathF.Min(hi.Y, clip.bottom)), 0, h);
        if (x1 - x0 < 1 || y1 - y0 < 1) return;

        var r = (int)MathF.Ceiling(reach);
        var box = new D3D11_BOX
        {
            left = (uint)Math.Max(x0 - 2 * r, 0), top = (uint)Math.Max(y0 - 2 * r, 0),
            right = (uint)Math.Min(x1 + 2 * r, (int)w), bottom = (uint)Math.Min(y1 + 2 * r, (int)h),
            front = 0, back = 1,
        };
        ctx->CopySubresourceRegion((ID3D11Resource*)blurA.Tex, 0, box.left, box.top, 0, (ID3D11Resource*)tex, 0, &box);

        var factor = stackalloc float[4];
        ctx->IASetInputLayout(null);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        ctx->VSSetShader(vsQuad, null, 0);

        // Across, over the blob grown by the reach up and down.
        var nothing = (ID3D11ShaderResourceView*)null;
        ctx->PSSetShaderResources(0, 1, &nothing);
        var rb = blurB.Rtv;
        ctx->OMSetRenderTargets(1, &rb, null);
        ctx->OMSetBlendState(opaque, factor, 0xFFFFFFFF);
        ctx->OMSetDepthStencilState(noDepth, 0);
        var across = new RECT(x0, Math.Max(y0 - r, 0), x1, Math.Min(y1 + r, (int)h));
        ctx->RSSetScissorRects(1, &across);
        p.RectMin = p.DisplayPos + new Vector2(across.left, across.top) / scale;
        p.RectMax = p.DisplayPos + new Vector2(across.right, across.bottom) / scale;
        p.TexelSize = new Vector2(1f / w, 1f / h);
        p.Direction = new Vector2(1f / w, 0f);
        p.Sigma = sigma;
        SetConstants(ctx, p);
        var a = blurA.Srv;
        ctx->PSSetShaderResources(0, 1, &a);
        ctx->PSSetShader(psBlurH, null, 0);
        ctx->Draw(4, 0);

        // Down, into the frame (faded by the mask, in a masked layer).
        ctx->PSSetShaderResources(0, 1, &nothing);
        ctx->OMSetRenderTargets(1, &rtv, null);
        ctx->OMSetBlendState(blend, factor, 0xFFFFFFFF);
        ctx->OMSetDepthStencilState(noDepth, 0);
        var down = new RECT(x0, y0, x1, y1);
        ctx->RSSetScissorRects(1, &down);
        p.RectMin = b.Min;
        p.RectMax = b.Max;
        p.Direction = new Vector2(0f, 1f / h);
        p.Tint = b.Tint;
        p.Rounding = b.Rounding;
        p.Grain = b.Grain;
        p.FadeW = b.Fade;
        SetConstants(ctx, p);
        var bs = blurB.Srv;
        ctx->PSSetShaderResources(0, 1, &bs);
        ctx->PSSetShader(psBlurV, null, 0);
        ctx->Draw(4, 0);
        ctx->PSSetShaderResources(0, 1, &nothing);
    }

    // ================= D3D11 objects =================

    private bool Init()
    {
        if (failed) return false;
        try
        {
            var handle = Svc.Pi.UiBuilder.DeviceHandle;
            if (handle == 0) return false;
            device = (ID3D11Device*)handle;
            device->AddRef();

            var src = ReadShader();
            var vsCode = GpuShapes.Compile(src, "underui.hlsl", "vs_imgui", "vs_4_0");
            var quadCode = GpuShapes.Compile(src, "underui.hlsl", "vs_quad", "vs_4_0");

            ID3D11VertexShader* v;
            fixed (byte* c = vsCode) Check(device->CreateVertexShader(c, (nuint)vsCode.Length, null, &v));
            vsImgui = v;
            fixed (byte* c = quadCode) Check(device->CreateVertexShader(c, (nuint)quadCode.Length, null, &v));
            vsQuad = v;
            psImgui = Pixel(src, "ps_imgui");
            psScene = Pixel(src, "ps_scene");
            psBlurH = Pixel(src, "ps_blur_h");
            psBlurV = Pixel(src, "ps_blur_v");
            psMask = Pixel(src, "ps_mask");
            psArmMask = Pixel(src, "ps_arm_mask");
            psArmDebug = Pixel(src, "ps_arm_debug");
            psErode = Pixel(src, "ps_erode");
            psHole = Pixel(src, "ps_hole");
            psArmMesh = Pixel(src, "ps_arm_mesh");
            psArmMeshDebug = Pixel(src, "ps_arm_mesh_debug");
            var gsCode = GpuShapes.Compile(src, "underui.hlsl", "gs_grow", "gs_4_0");
            ID3D11GeometryShader* g;
            fixed (byte* c = gsCode) Check(device->CreateGeometryShader(c, (nuint)gsCode.Length, null, &g));
            gsGrow = g;
            var meshCode = GpuShapes.Compile(src, "underui.hlsl", "vs_mesh", "vs_4_0");
            fixed (byte* c = meshCode) Check(device->CreateVertexShader(c, (nuint)meshCode.Length, null, &v));
            vsMesh = v;
            var bi = Encoding.ASCII.GetBytes("BLENDINDICES\0");
            var bw = Encoding.ASCII.GetBytes("BLENDWEIGHT\0");
            var mp = Encoding.ASCII.GetBytes("POSITION\0");
            fixed (byte* pPos = mp, pBi = bi, pBw = bw, code = meshCode)
            {
                var elems = stackalloc D3D11_INPUT_ELEMENT_DESC[3]
                {
                    new() { SemanticName = (sbyte*)pPos, Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, AlignedByteOffset = 0 },
                    new() { SemanticName = (sbyte*)pBi, Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UINT, AlignedByteOffset = 12 },
                    new() { SemanticName = (sbyte*)pBw, Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, AlignedByteOffset = 20 },
                };
                ID3D11InputLayout* il;
                Check(device->CreateInputLayout(elems, 3, code, (nuint)meshCode.Length, &il));
                meshLayout = il;
            }

            var pos = Encoding.ASCII.GetBytes("POSITION\0");
            var uv = Encoding.ASCII.GetBytes("TEXCOORD\0");
            var col = Encoding.ASCII.GetBytes("COLOR\0");
            fixed (byte* pPos = pos, pUv = uv, pCol = col, code = vsCode)
            {
                var elems = stackalloc D3D11_INPUT_ELEMENT_DESC[3]
                {
                    new() { SemanticName = (sbyte*)pPos, Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, AlignedByteOffset = 0 },
                    new() { SemanticName = (sbyte*)pUv, Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, AlignedByteOffset = 8 },
                    new() { SemanticName = (sbyte*)pCol, Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, AlignedByteOffset = 16 },
                };
                ID3D11InputLayout* il;
                Check(device->CreateInputLayout(elems, 3, code, (nuint)vsCode.Length, &il));
                layout = il;
            }

            constants = MakeConstantBuffer((uint)((sizeof(Params) + 15) & ~15));
            meshConstants = MakeConstantBuffer((uint)((sizeof(MeshParams) + 15) & ~15));

            var bd = new D3D11_BLEND_DESC();
            bd.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
            {
                BlendEnable = true,
                SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
                DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
                DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
            };
            ID3D11BlendState* bs;
            Check(device->CreateBlendState(&bd, &bs));
            blend = bs;
            bd.RenderTarget[0].BlendEnable = false;
            Check(device->CreateBlendState(&bd, &bs));
            opaque = bs;

            var rd = new D3D11_RASTERIZER_DESC
            {
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
                CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
                ScissorEnable = true,
                DepthClipEnable = true,
            };
            ID3D11RasterizerState* rs;
            Check(device->CreateRasterizerState(&rd, &rs));
            raster = rs;

            var dd = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = false,
                DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL,
                DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
            };
            ID3D11DepthStencilState* ds;
            Check(device->CreateDepthStencilState(&dd, &ds));
            noDepth = ds;

            var sd = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                MaxLOD = float.MaxValue,
            };
            ID3D11SamplerState* smp;
            Check(device->CreateSamplerState(&sd, &smp));
            linear = smp;

            initialised = true;
            return true;
        }
        catch (Exception ex)
        {
            failed = true;
            Svc.Log.Warning(ex, "[BoneCensor] Couldn't set up drawing under the UI; staying on the overlay");
            return false;
        }
    }

    /// A silhouette's coverage into `mask.Srv`: the triangles at 4x MSAA
    /// (where the card has it), resolved, then blurred by its softness.
    /// Leaves the render target and t0/t1 unbound; SetImgui sets them again.
    private void DrawMask(ID3D11DeviceContext* ctx, Frame f, in MaskInfo m, in D3D11_VIEWPORT viewport, Params p,
                          Vector2 scale)
    {
        var nothing = (ID3D11ShaderResourceView*)null;
        ctx->PSSetShaderResources(0, 1, &nothing);
        ctx->PSSetShaderResources(1, 1, &nothing);

        var target = mask.Samples > 1 ? mask.MsRtv : mask.Rtv;
        var clear = stackalloc float[4];
        ctx->ClearRenderTargetView(target, clear);
        p.Masked = 0f;
        p.ArmDepth = m.Depth;
        p.DepthScale = depthScale;
        SetImgui(ctx, target, viewport, p);
        var factor = stackalloc float[4];
        ctx->OMSetBlendState(opaque, factor, 0xFFFFFFFF);
        ctx->PSSetShader(m.Arm ? psArmMask : psMask, null, 0);
        var all = new RECT(0, 0, (int)mask.Width, (int)mask.Height);
        ctx->RSSetScissorRects(1, &all);

        // An arm mask with no depth to compare against stays empty. The
        // game's depth isn't bound as a target now (SetImgui unbound it).
        if (!m.Arm || depthSrv != null)
        {
            var d = m.Arm ? depthSrv : null;
            ctx->PSSetShaderResources(2, 1, &d);
            for (var r = 0; r < m.RunCount; r++)
            {
                var run = f.MaskRuns[m.RunStart + r];
                ctx->DrawIndexed(run.ElemCount, run.IdxOffset, (int)run.VtxOffset);
            }

            // A silhouette posed on the GPU, grown by the geometry shader.
            if (!m.Arm && m.MeshCount > 0)
            {
                DrawMeshes(ctx, f, m, psMask, gsGrow);
                SetImgui(ctx, target, viewport, p);
                ctx->OMSetBlendState(opaque, factor, 0xFFFFFFFF);
                ctx->RSSetScissorRects(1, &all);
            }

            // Posed on the GPU, cut to the box (and as far round as the
            // shrink reads), then ImGui's pipeline again for the holes.
            if (m.Arm && m.MeshCount > 0)
            {
                var margin = (int)MathF.Ceiling(m.Erode * scale.X) + 2;
                var lo = (m.Lo - p.DisplayPos) * scale;
                var hi = (m.Hi - p.DisplayPos) * scale;
                var box = new RECT((int)Math.Clamp(MathF.Floor(lo.X) - margin, 0, mask.Width),
                                   (int)Math.Clamp(MathF.Floor(lo.Y) - margin, 0, mask.Height),
                                   (int)Math.Clamp(MathF.Ceiling(hi.X) + margin, 0, mask.Width),
                                   (int)Math.Clamp(MathF.Ceiling(hi.Y) + margin, 0, mask.Height));
                ctx->RSSetScissorRects(1, &box);
                DrawMeshes(ctx, f, m, psArmMesh, null);
                SetImgui(ctx, target, viewport, p);
                ctx->OMSetBlendState(opaque, factor, 0xFFFFFFFF);
                ctx->RSSetScissorRects(1, &all);
            }

            // Holes: back to nothing, whatever the arms drew there.
            if (m.HoleRunCount > 0)
            {
                ctx->PSSetShader(psHole, null, 0);
                for (var r = 0; r < m.HoleRunCount; r++)
                {
                    var run = f.MaskRuns[m.HoleRunStart + r];
                    ctx->DrawIndexed(run.ElemCount, run.IdxOffset, (int)run.VtxOffset);
                }
            }

            ctx->PSSetShaderResources(2, 1, &nothing);
        }

        if (mask.Samples > 1)
            ctx->ResolveSubresource((ID3D11Resource*)mask.Tex, 0, (ID3D11Resource*)mask.MsTex, 0,
                                    DXGI_FORMAT.DXGI_FORMAT_R8_UNORM);

        if (m.Arm && m.Erode * scale.X >= 0.5f)
            Erode(ctx, m, p, scale);
        else if (m.Soft > 0.05f)
        {
            // The soft edge spans about two sigma either side of the hard one.
            var sigma = MathF.Min(m.Soft * 0.5f * scale.X, 32f);
            var reach = (int)MathF.Ceiling(MathF.Min(sigma * 3f, 96f)) + 2;
            var lo = (m.Lo - p.DisplayPos) * scale;
            var hi = (m.Hi - p.DisplayPos) * scale;
            int Cx(float v) => (int)Math.Clamp(v, 0, mask.Width);
            int Cy(float v) => (int)Math.Clamp(v, 0, mask.Height);

            ctx->IASetInputLayout(null);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
            ctx->VSSetShader(vsQuad, null, 0);
            ctx->PSSetShader(psBlurH, null, 0);
            p.TexelSize = new Vector2(1f / mask.Width, 1f / mask.Height);
            p.Sigma = sigma;

            // Across, into the spare texture, far enough up and down for the
            // second pass to read only what this one wrote.
            var across = new RECT(Cx(MathF.Floor(lo.X) - reach), Cy(MathF.Floor(lo.Y) - 2 * reach),
                                  Cx(MathF.Ceiling(hi.X) + reach), Cy(MathF.Ceiling(hi.Y) + 2 * reach));
            var spare = mask.SpareRtv;
            ctx->OMSetRenderTargets(1, &spare, null);
            ctx->RSSetScissorRects(1, &across);
            p.RectMin = p.DisplayPos + new Vector2(across.left, across.top) / scale;
            p.RectMax = p.DisplayPos + new Vector2(across.right, across.bottom) / scale;
            p.Direction = new Vector2(1f / mask.Width, 0f);
            SetConstants(ctx, p);
            var srv = mask.Srv;
            ctx->PSSetShaderResources(0, 1, &srv);
            ctx->Draw(4, 0);

            // Down, back into the mask.
            ctx->PSSetShaderResources(0, 1, &nothing);
            var down = new RECT(Cx(MathF.Floor(lo.X) - reach), Cy(MathF.Floor(lo.Y) - reach),
                                Cx(MathF.Ceiling(hi.X) + reach), Cy(MathF.Ceiling(hi.Y) + reach));
            var back = mask.Rtv;
            ctx->OMSetRenderTargets(1, &back, null);
            ctx->RSSetScissorRects(1, &down);
            p.RectMin = p.DisplayPos + new Vector2(down.left, down.top) / scale;
            p.RectMax = p.DisplayPos + new Vector2(down.right, down.bottom) / scale;
            p.Direction = new Vector2(0f, 1f / mask.Height);
            SetConstants(ctx, p);
            srv = mask.SpareSrv;
            ctx->PSSetShaderResources(0, 1, &srv);
            ctx->Draw(4, 0);
            ctx->PSSetShaderResources(0, 1, &nothing);
        }

        ctx->OMSetRenderTargets(0, null, null);
    }

    /// Debug: the arm mask's triangles over the frame, half see-through,
    /// coloured by ps_arm_debug.
    private void DrawArmDebug(ID3D11DeviceContext* ctx, Frame f, in MaskInfo m, ID3D11RenderTargetView* rtv,
                              in D3D11_VIEWPORT viewport, Params p, uint w, uint h)
    {
        if (depthSrv == null) return;
        p.Masked = 0f;
        p.ArmDepth = m.Depth;
        p.DepthScale = depthScale;
        SetImgui(ctx, rtv, viewport, p);
        ctx->PSSetShader(psArmDebug, null, 0);
        var all = new RECT(0, 0, (int)w, (int)h);
        ctx->RSSetScissorRects(1, &all);
        var d = depthSrv;
        ctx->PSSetShaderResources(2, 1, &d);
        for (var r = 0; r < m.RunCount; r++)
        {
            var run = f.MaskRuns[m.RunStart + r];
            ctx->DrawIndexed(run.ElemCount, run.IdxOffset, (int)run.VtxOffset);
        }

        if (m.MeshCount > 0) DrawMeshes(ctx, f, m, psArmMeshDebug, null);

        var nothing = (ID3D11ShaderResourceView*)null;
        ctx->PSSetShaderResources(2, 1, &nothing);
    }

    /// The mask's posed meshes through vs_mesh, `gs` (if any) and `ps`,
    /// into whatever render target and scissor are set. Leaves ImGui's
    /// input layout, buffers and shaders replaced; SetImgui puts them back.
    private void DrawMeshes(ID3D11DeviceContext* ctx, Frame f, in MaskInfo m, ID3D11PixelShader* ps,
                            ID3D11GeometryShader* gs)
    {
        ctx->IASetInputLayout(meshLayout);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vsMesh, null, 0);
        ctx->PSSetShader(ps, null, 0);
        var cbs = stackalloc ID3D11Buffer*[2] { constants, meshConstants };
        ctx->VSSetConstantBuffers(0, 2, cbs);
        ctx->GSSetShader(gs, null, 0);
        if (gs != null) ctx->GSSetConstantBuffers(0, 2, cbs);
        var srv = bonesSrv;
        ctx->VSSetShaderResources(3, 1, &srv);

        var stride = (uint)sizeof(MeshVertex);
        var offset = 0u;
        for (var i = m.MeshStart; i < m.MeshStart + m.MeshCount; i++)
        {
            var draw = f.Meshes[i];
            var g = MeshFor(draw.Mesh);
            if (g == null) continue;

            D3D11_MAPPED_SUBRESOURCE map;
            Check(ctx->Map((ID3D11Resource*)meshConstants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &map));
            *(MeshParams*)map.pData = new MeshParams
            {
                BoneBase = (uint)draw.BoneBase, MinDepth = Projection.MinDepth, Ndc = m.Ndc, Grow = m.Grow,
            };
            ctx->Unmap((ID3D11Resource*)meshConstants, 0);

            var vbuf = g.Vb;
            ctx->IASetVertexBuffers(0, 1, &vbuf, &stride, &offset);
            ctx->IASetIndexBuffer(g.Ib, DXGI_FORMAT.DXGI_FORMAT_R32_UINT, 0);
            ctx->DrawIndexed(g.IndexCount, 0, 0);
        }

        var nothing = (ID3D11ShaderResourceView*)null;
        ctx->VSSetShaderResources(3, 1, &nothing);
    }

    /// `t` on the GPU, made now if it isn't yet. Null if it can't be.
    private GpuMesh? MeshFor(PinnedTris t)
    {
        if (gpuMeshes.TryGetValue(t, out var g))
        {
            g.LastUsed = drawCount;
            return g;
        }

        if (t.BindPos == null || t.InfBone == null || t.InfWeight == null || t.Index.Length == 0) return null;

        var n = t.BindPos.Length;
        var verts = new MeshVertex[n];
        for (var v = 0; v < n; v++)
        {
            var at = v * PinnedTris.Influences;
            ushort B(int k) => (ushort)Math.Max((int)t.InfBone[at + k], 0);
            float W(int k) => t.InfBone[at + k] < 0 ? 0f : t.InfWeight[at + k];
            verts[v] = new MeshVertex
            {
                Pos = t.BindPos[v], B0 = B(0), B1 = B(1), B2 = B(2), B3 = B(3),
                Weight = new Vector4(W(0), W(1), W(2), W(3)),
            };
        }

        g = new GpuMesh { IndexCount = (uint)t.Index.Length, LastUsed = drawCount };
        fixed (MeshVertex* pv = verts) g.Vb = MakeStatic(pv, (uint)(n * sizeof(MeshVertex)), D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER);
        fixed (int* pi = t.Index) g.Ib = MakeStatic(pi, (uint)(t.Index.Length * sizeof(int)), D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER);
        gpuMeshes[t] = g;
        return g;
    }

    private ID3D11Buffer* MakeStatic(void* data, uint bytes, D3D11_BIND_FLAG bind)
    {
        var d = new D3D11_BUFFER_DESC
        {
            ByteWidth = bytes,
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)bind,
        };
        var init = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
        ID3D11Buffer* b;
        Check(device->CreateBuffer(&d, &init, &b));
        return b;
    }

    /// Meshes no frame has drawn for a while (an outfit changed, someone
    /// left): their GPU buffers go.
    private void ForgetMeshes()
    {
        staleMeshes.Clear();
        foreach (var (t, g) in gpuMeshes)
            if (drawCount - g.LastUsed > 600) staleMeshes.Add(t);

        foreach (var t in staleMeshes)
        {
            var g = gpuMeshes[t];
            Release(ref g.Vb);
            Release(ref g.Ib);
            gpuMeshes.Remove(t);
        }
    }

    /// The frame's bone matrices into `bones` (t3 in vs_mesh). False if it
    /// couldn't be made.
    private bool UploadBones(ID3D11DeviceContext* ctx, Frame f)
    {
        if (bones == null || bonesSize < f.BoneCount)
        {
            Release(ref bonesSrv);
            Release(ref bones);
            bonesSize = Math.Max(f.BoneCount + 1024, bonesSize * 2);
            var d = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(bonesSize * sizeof(Vector4)),
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            ID3D11Buffer* b;
            if (device->CreateBuffer(&d, null, &b).FAILED) { bonesSize = 0; return false; }
            bones = b;

            var sd = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
                ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_BUFFER,
            };
            sd.Buffer.FirstElement = 0;
            sd.Buffer.NumElements = (uint)bonesSize;
            ID3D11ShaderResourceView* v;
            if (device->CreateShaderResourceView((ID3D11Resource*)bones, &sd, &v).FAILED)
            {
                Release(ref bones);
                bonesSize = 0;
                return false;
            }

            bonesSrv = v;
        }

        D3D11_MAPPED_SUBRESOURCE m;
        Check(ctx->Map((ID3D11Resource*)bones, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &m));
        f.Bones.AsSpan(0, f.BoneCount).CopyTo(new Span<Vector4>(m.pData, f.BoneCount));
        ctx->Unmap((ID3D11Resource*)bones, 0);
        return true;
    }

    /// Shrinks the arm mask by m.Erode px over its box: a minimum across,
    /// into the spare texture, then down, back into the mask; each far
    /// enough out that the second pass reads only what the first wrote.
    private void Erode(ID3D11DeviceContext* ctx, in MaskInfo m, Params p, Vector2 scale)
    {
        var nothing = (ID3D11ShaderResourceView*)null;
        var reach = (int)MathF.Ceiling(MathF.Min(m.Erode * scale.X, 32f));
        var lo = (m.Lo - p.DisplayPos) * scale;
        var hi = (m.Hi - p.DisplayPos) * scale;
        int Cx(float v) => (int)Math.Clamp(v, 0, mask.Width);
        int Cy(float v) => (int)Math.Clamp(v, 0, mask.Height);

        ctx->IASetInputLayout(null);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        ctx->VSSetShader(vsQuad, null, 0);
        ctx->PSSetShader(psErode, null, 0);
        p.Sigma = reach;

        var across = new RECT(Cx(MathF.Floor(lo.X)), Cy(MathF.Floor(lo.Y) - reach),
                              Cx(MathF.Ceiling(hi.X)), Cy(MathF.Ceiling(hi.Y) + reach));
        var spare = mask.SpareRtv;
        ctx->OMSetRenderTargets(1, &spare, null);
        ctx->RSSetScissorRects(1, &across);
        p.RectMin = p.DisplayPos + new Vector2(across.left, across.top) / scale;
        p.RectMax = p.DisplayPos + new Vector2(across.right, across.bottom) / scale;
        p.Direction = new Vector2(1f, 0f);
        SetConstants(ctx, p);
        var srv = mask.Srv;
        ctx->PSSetShaderResources(0, 1, &srv);
        ctx->Draw(4, 0);

        ctx->PSSetShaderResources(0, 1, &nothing);
        var down = new RECT(Cx(MathF.Floor(lo.X)), Cy(MathF.Floor(lo.Y)),
                            Cx(MathF.Ceiling(hi.X)), Cy(MathF.Ceiling(hi.Y)));
        var back = mask.Rtv;
        ctx->OMSetRenderTargets(1, &back, null);
        ctx->RSSetScissorRects(1, &down);
        p.RectMin = p.DisplayPos + new Vector2(down.left, down.top) / scale;
        p.RectMax = p.DisplayPos + new Vector2(down.right, down.bottom) / scale;
        p.Direction = new Vector2(0f, 1f);
        SetConstants(ctx, p);
        srv = mask.SpareSrv;
        ctx->PSSetShaderResources(0, 1, &srv);
        ctx->Draw(4, 0);
        ctx->PSSetShaderResources(0, 1, &nothing);
    }

    /// The silhouette mask's textures, the size of the game's frame texture
    /// (which can be bigger than the part in use), remade with it: R8
    /// coverage, a 4x MSAA one it's drawn into first, and a spare for the
    /// blur's middle step.
    private struct MaskTargets
    {
        public ID3D11Texture2D* MsTex, Tex, Spare;
        public ID3D11RenderTargetView* MsRtv, Rtv, SpareRtv;
        public ID3D11ShaderResourceView* Srv, SpareSrv;
        public uint Width, Height, Samples;
        private nint forTexture;

        public bool Ensure(ID3D11Device* device, ID3D11Texture2D* frame)
        {
            if (Tex != null && forTexture == (nint)frame) return true;
            Release();

            D3D11_TEXTURE2D_DESC fd;
            frame->GetDesc(&fd);
            Width = fd.Width;
            Height = fd.Height;

            uint quality;
            Samples = device->CheckMultisampleQualityLevels(DXGI_FORMAT.DXGI_FORMAT_R8_UNORM, 4, &quality).SUCCEEDED &&
                      quality > 0 ? 4u : 1u;

            if (!Make(device, 1, true, out Tex, out Rtv, out Srv) ||
                !Make(device, 1, true, out Spare, out SpareRtv, out SpareSrv) ||
                (Samples > 1 && !Make(device, Samples, false, out MsTex, out MsRtv, out _)))
            {
                Release();
                return false;
            }

            forTexture = (nint)frame;
            return true;
        }

        private readonly bool Make(ID3D11Device* device, uint samples, bool readable, out ID3D11Texture2D* tex,
                                   out ID3D11RenderTargetView* rtv, out ID3D11ShaderResourceView* srv)
        {
            tex = null;
            rtv = null;
            srv = null;
            var d = new D3D11_TEXTURE2D_DESC
            {
                Width = Width,
                Height = Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC(samples, 0),
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET |
                            (readable ? (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE : 0),
            };
            ID3D11Texture2D* t;
            if (device->CreateTexture2D(&d, null, &t).FAILED || t == null) return false;
            tex = t;
            ID3D11RenderTargetView* r;
            if (device->CreateRenderTargetView((ID3D11Resource*)t, null, &r).FAILED || r == null) return false;
            rtv = r;
            if (!readable) return true;
            ID3D11ShaderResourceView* v;
            if (device->CreateShaderResourceView((ID3D11Resource*)t, null, &v).FAILED || v == null) return false;
            srv = v;
            return true;
        }

        public void Release()
        {
            UnderUi.Release(ref Srv);
            UnderUi.Release(ref SpareSrv);
            UnderUi.Release(ref Rtv);
            UnderUi.Release(ref SpareRtv);
            UnderUi.Release(ref MsRtv);
            UnderUi.Release(ref Tex);
            UnderUi.Release(ref Spare);
            UnderUi.Release(ref MsTex);
            forTexture = 0;
        }
    }

    private ID3D11PixelShader* Pixel(byte[] src, string entry)
    {
        var code = GpuShapes.Compile(src, "underui.hlsl", entry, "ps_4_0");
        ID3D11PixelShader* ps;
        fixed (byte* c = code) Check(device->CreatePixelShader(c, (nuint)code.Length, null, &ps));
        return ps;
    }

    private ID3D11Buffer* MakeConstantBuffer(uint bytes)
    {
        var d = new D3D11_BUFFER_DESC
        {
            ByteWidth = bytes,
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* b;
        Check(device->CreateBuffer(&d, null, &b));
        return b;
    }

    private static byte[] ReadShader()
    {
        using var s = typeof(UnderUi).Assembly.GetManifestResourceStream("BoneCensor.underui.hlsl")
                      ?? throw new FileNotFoundException("underui.hlsl isn't embedded");
        using var m = new MemoryStream();
        s.CopyTo(m);
        var bytes = m.ToArray();
        return bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes;
    }

    private static void Check(HRESULT hr)
    {
        if (hr.FAILED) Marshal.ThrowExceptionForHR(hr.Value);
    }

    public void Dispose()
    {
        // The hook first: after this no render-thread draw is running or can start.
        render.Dispose();

        if (list != null) destroyList(list);
        list = null;
        foreach (var f in ready) f.Clear();
        foreach (var f in pool) f.Clear();
        drawing?.Clear();
        mask.Release();

        scene.Release();
        blurA.Release();
        blurB.Release();
        Release(ref vsImgui);
        Release(ref vsQuad);
        Release(ref psImgui);
        Release(ref psBlurH);
        Release(ref psBlurV);
        Release(ref psMask);
        Release(ref psScene);
        Release(ref psArmMask);
        Release(ref psHole);
        Release(ref psArmMesh);
        Release(ref psArmMeshDebug);
        Release(ref vsMesh);
        Release(ref gsGrow);
        Release(ref meshLayout);
        Release(ref meshConstants);
        Release(ref bonesSrv);
        Release(ref bones);
        foreach (var g in gpuMeshes.Values)
        {
            Release(ref g.Vb);
            Release(ref g.Ib);
        }

        gpuMeshes.Clear();
        Release(ref psArmDebug);
        Release(ref psErode);
        Release(ref layout);
        Release(ref constants);
        Release(ref vb);
        Release(ref ib);
        Release(ref blend);
        Release(ref opaque);
        Release(ref raster);
        Release(ref noDepth);
        Release(ref linear);
        Release(ref device);
    }

    private static void Release<T>(ref T* p) where T : unmanaged
    {
        if (p != null) ((IUnknown*)p)->Release();
        p = null;
    }

    /// A texture shaped like the game's frame that we can read (and, for the
    /// blur's middle step, draw into). Remade when the game remakes its frame.
    private struct Copy
    {
        public ID3D11Texture2D* Tex;
        public ID3D11ShaderResourceView* Srv;
        public ID3D11RenderTargetView* Rtv;
        private nint forTexture;

        /// Copies the whole frame in.
        public bool Update(ID3D11Device* device, ID3D11DeviceContext* ctx, KernelTexture* target,
                           ID3D11Texture2D* tex, bool drawable)
        {
            if (!Ensure(device, target, tex, drawable)) return false;
            ctx->CopyResource((ID3D11Resource*)Tex, (ID3D11Resource*)tex);
            return true;
        }

        public bool Ensure(ID3D11Device* device, KernelTexture* target, ID3D11Texture2D* tex, bool drawable)
        {
            if ((nint)tex == forTexture && Tex != null) return true;
            Release();

            D3D11_TEXTURE2D_DESC desc;
            tex->GetDesc(&desc);
            desc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
            desc.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                             (drawable ? (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET : 0);
            desc.CPUAccessFlags = 0;
            desc.MiscFlags = 0;
            desc.MipLevels = 1;
            desc.ArraySize = 1;
            ID3D11Texture2D* t;
            if (device->CreateTexture2D(&desc, null, &t).FAILED || t == null) return false;

            // The game's frame may be typeless: read and draw through the
            // format of its own view.
            var format = desc.Format;
            var gameSrv = (ID3D11ShaderResourceView*)target->D3D11ShaderResourceView;
            if (gameSrv != null)
            {
                D3D11_SHADER_RESOURCE_VIEW_DESC gd;
                gameSrv->GetDesc(&gd);
                format = gd.Format;
            }

            var sd = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = format,
                ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
            };
            sd.Texture2D.MipLevels = 1;
            ID3D11ShaderResourceView* v;
            if (device->CreateShaderResourceView((ID3D11Resource*)t, &sd, &v).FAILED || v == null)
            {
                t->Release();
                return false;
            }

            ID3D11RenderTargetView* r = null;
            if (drawable)
            {
                var rd = new D3D11_RENDER_TARGET_VIEW_DESC
                {
                    Format = format,
                    ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D,
                };
                if (device->CreateRenderTargetView((ID3D11Resource*)t, &rd, &r).FAILED || r == null)
                {
                    v->Release();
                    t->Release();
                    return false;
                }
            }

            Tex = t;
            Srv = v;
            Rtv = r;
            forTexture = (nint)tex;
            return true;
        }

        public void Release()
        {
            if (Rtv != null) { Rtv->Release(); Rtv = null; }
            if (Srv != null) { Srv->Release(); Srv = null; }
            if (Tex != null) { Tex->Release(); Tex = null; }
            forTexture = 0;
        }
    }
}
