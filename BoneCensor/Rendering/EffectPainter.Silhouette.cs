using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Silhouette: the body's own shape filled in one colour, from the posed
/// model's triangles (MeshCover): the skin under the region, or the whole
/// character.
internal sealed partial class EffectPainter
{
    // Whole-body silhouettes drawn this frame, per character and layer, so
    // a style on many regions fills the body once. Cleared in BeginFrame.
    private readonly HashSet<(ulong Owner, CensorEffect Layer)> bodiesDrawn = new();

    /// Widest soft edge (px) a silhouette can have.
    public const float MaxSoftness = 24f;

    /// Most triangles reserved at once, well inside 16-bit indices.
    private const int TriChunk = 4096;

    /// `regionBlobs` are the region's own, `blobs` this layer's.
    private void Silhouette(ImDrawListPtr dl, List<Blob> regionBlobs, List<Blob> blobs, in PaintTarget t,
                            CensorEffect e)
    {
        var col = Colour(e.Color, e.Opacity);
        var tris = e.WholeBody ? t.BodyTris : t.SkinTris;

        // Under the UI: a fill cut to the shape, which gives it an
        // anti-aliased (or soft) edge and one even opacity where the body
        // overlaps itself.
        if (under?.Is(dl) == true)
        {
            var fill = e.Clone();
            fill.Kind = EffectKind.Box;
            fill.OutlineWidth = 0f;
            fill.Shape = e.WholeBody ? LayerShape.BodySilhouette : LayerShape.Silhouette;
            if (Cut(dl, regionBlobs, t, fill, e)) return;
        }

        // Not known yet (models loading, mesh cover off, no skin found):
        // the region's own outline, so it's still covered.
        if (tris == null || tris.Count == 0)
        {
            foreach (var b in blobs) dl.AddRectFilled(b.Min, b.Max, col, b.Rounding);
            return;
        }

        if (e.WholeBody && !bodiesDrawn.Add((t.Owner, e))) return;

        cost.Blobs += tris.Count;
        EmitTris(dl, tris, col, Math.Clamp(e.Grow, 0f, 16f), e.WholeBody ? null : blobs);
    }

    /// Whether `p` is inside one of the blobs, taken as the ellipses that
    /// fit their boxes: the skin is picked a little wider than the region
    /// (MeshCover.SkinTriangles), for cutting to the region's outline.
    private static bool InsideAny(List<Blob> blobs, Vector2 p)
    {
        foreach (var b in blobs)
        {
            var h = b.Half;
            if (h.X < 1e-3f || h.Y < 1e-3f) continue;
            var d = (p - b.Centre) / h;
            if (d.LengthSquared() <= 1f) return true;
        }

        return false;
    }

    /// Every triangle filled in `col`, each corner pushed `grow` pixels
    /// away from its triangle's middle so neighbours overlap instead of
    /// leaving hairline seams. Written straight into what PrimReserve set
    /// aside, as EmitGlyphs does: a body is thousands of triangles.
    /// `within`: only triangles whose middle is inside these blobs.
    private unsafe void EmitTris(ImDrawListPtr dl, ScreenTris tris, uint col, float grow, List<Blob>? within)
    {
        var uv = ImGui.GetFontTexUvWhitePixel();
        for (var start = 0; start < tris.Count; start += TriChunk)
        {
            var n = Math.Min(TriChunk, tris.Count - start);
            dl.PrimReserve(3 * n, 3 * n);

            var list = dl.Handle;
            var vtx = list->VtxWritePtr;
            var idx = list->IdxWritePtr;
            var at = list->VtxCurrentIdx;
            var kept = 0;
            for (var i = start; i < start + n; i++)
            {
                var a = new Vector2(tris.Ax[i], tris.Ay[i]);
                var b = new Vector2(tris.Bx[i], tris.By[i]);
                var c = new Vector2(tris.Cx[i], tris.Cy[i]);
                if (within != null && !InsideAny(within, (a + b + c) / 3f)) continue;
                kept++;
                if (grow > 0f)
                {
                    var mid = (a + b + c) / 3f;
                    a = Out(a, mid, grow);
                    b = Out(b, mid, grow);
                    c = Out(c, mid, grow);
                }

                vtx[0].Pos = a; vtx[0].Uv = uv; vtx[0].Col = col;
                vtx[1].Pos = b; vtx[1].Uv = uv; vtx[1].Col = col;
                vtx[2].Pos = c; vtx[2].Uv = uv; vtx[2].Col = col;
                idx[0] = (ushort)at;
                idx[1] = (ushort)(at + 1);
                idx[2] = (ushort)(at + 2);
                vtx += 3;
                idx += 3;
                at += 3;
            }

            list->VtxWritePtr = vtx;
            list->IdxWritePtr = idx;
            list->VtxCurrentIdx = at;

            // Hand back what the skipped triangles had reserved.
            var unused = 3 * (n - kept);
            if (unused > 0) dl.PrimUnreserve(unused, unused);
        }
    }

    // The box a cut layer is drawn over.
    private readonly List<Blob> cutBlobs = new(1);

    /// A layer cut to a silhouette shape: drawn over the box around the
    /// triangles, faded by a mask of them (UnderUi). False when it can't
    /// be (not under the UI, or the triangles aren't known yet): the layer
    /// is then drawn over the region with a plain outline. `key` is the
    /// layer as configured, for drawing a whole body once (e can be a copy).
    private bool Cut(ImDrawListPtr dl, List<Blob> regionBlobs, in PaintTarget t, CensorEffect e,
                     CensorEffect? key = null)
    {
        var body = e.CutToBody;
        if (!body && !e.CutToSkin(t.Shape)) return false;
        if (under?.Is(dl) != true) return false;

        // Posed on the GPU (a mesh and bones), else triangles on screen.
        var tris = body ? t.BodyTris : t.SkinTris;
        var mesh = body ? t.BodyMesh : t.SkinMesh;
        var gpu = mesh is { Blended: true, Count: > 0 } && t.Live != null;
        if (!gpu && (tris == null || tris.Count == 0)) return false;

        // The whole body once per character, however many regions have it.
        if (body && !bodiesDrawn.Add((t.Owner, key ?? e))) return true;

        var grow = Math.Clamp(e.Grow, 0f, 16f);
        var soft = Math.Clamp(e.Softness, 0f, MaxSoftness);

        if (!body)
        {
            // The skin is picked a little wider than the region: across it,
            // the layer stops at the region's outline (with its size and
            // feather), and the mask gives only the body's own edge. A
            // region that is itself a silhouette is taken as a circle.
            var shaped = e.Clone();
            shaped.Shape = t.Shape == RegionShape.Silhouette ? LayerShape.Circle : LayerShape.Region;
            if (gpu)
            {
                // The mask only matters under the layer: the region's
                // outline, at the layer's size, and the soft edge past it.
                var rLo = new Vector2(float.MaxValue);
                var rHi = new Vector2(float.MinValue);
                var size = MathF.Max(Math.Clamp(shaped.Size, 0.1f, 4f), 1f);
                foreach (var b in regionBlobs)
                {
                    rLo = Vector2.Min(rLo, b.Centre - b.Half * size);
                    rHi = Vector2.Max(rHi, b.Centre + b.Half * size);
                }

                var pad = new Vector2(grow + 1.5f * soft + 2f);
                under.BeginMask(dl, mesh!, t.Live!, grow, soft, rLo - pad, rHi + pad);
            }
            else under.BeginMask(dl, tris!, grow, soft);
            PaintOne(dl, regionBlobs, t, shaped);
            under.EndMask(dl);
            return true;
        }

        // Triangles reaching past the screen don't need covering there.
        // Posed on the GPU, the box comes from the bones instead.
        var lo = new Vector2(float.MaxValue);
        var hi = new Vector2(float.MinValue);
        if (gpu) BonesBox(t.Live!, out lo, out hi);
        else
            for (var i = 0; i < tris!.Count; i++)
            {
                lo = Vector2.Min(lo, Vector2.Min(new Vector2(tris.Ax[i], tris.Ay[i]),
                                                 Vector2.Min(new Vector2(tris.Bx[i], tris.By[i]), new Vector2(tris.Cx[i], tris.Cy[i]))));
                hi = Vector2.Max(hi, Vector2.Max(new Vector2(tris.Ax[i], tris.Ay[i]),
                                                 Vector2.Max(new Vector2(tris.Bx[i], tris.By[i]), new Vector2(tris.Cx[i], tris.Cy[i]))));
            }

        var margin = grow + 1.5f * soft + 1f;
        lo = Vector2.Max(lo - new Vector2(margin), Projection.ViewMin);
        hi = Vector2.Min(hi + new Vector2(margin), Projection.ViewMax);
        if (hi.X - lo.X < 1f || hi.Y - lo.Y < 1f) return true;

        // The whole body: the layer square over the box, and flat (a
        // feather would fade at the box, not at the body).
        var flat = e.Clone();
        flat.Shape = LayerShape.Square;
        flat.Size = 1f;
        flat.Feather = 0f;

        cutBlobs.Clear();
        cutBlobs.Add(new Blob(lo, hi, 0f));
        var half = (hi - lo) * 0.5f;
        if (gpu) under.BeginMask(dl, mesh!, t.Live!, grow, soft, lo, hi);
        else under.BeginMask(dl, tris!, grow, soft);
        PaintOne(dl, cutBlobs, t with { Origin = (lo + hi) * 0.5f, Extent = MathF.Max(half.X, half.Y) }, flat);
        under.EndMask(dl);
        return true;
    }

    /// How far (metres) a body's outline can reach past its bones: hair,
    /// skirts, sleeves, a big body's curves.
    private const float BodyPastBones = 0.35f;

    private static readonly Vector3[] BoxAxes = { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };

    /// The screen box a character's body can be in, from its bones and
    /// BodyPastBones; the whole view when a bone is at or behind the camera
    /// plane, where the body can reach anywhere on screen.
    private static void BonesBox(IReadOnlyDictionary<string, BoneXf> live, out Vector2 lo, out Vector2 hi)
    {
        lo = new Vector2(float.MaxValue);
        hi = new Vector2(float.MinValue);
        foreach (var b in live.Values)
        {
            if (!Projection.WorldToScreen(b.Pos, out var s, out var z) || z - BodyPastBones < Projection.MinDepth)
            {
                lo = Projection.ViewMin;
                hi = Projection.ViewMax;
                return;
            }

            // BodyPastBones on screen there, the longest of the three axes.
            var r = 0f;
            foreach (var ax in BoxAxes)
                if (Projection.WorldToScreen(b.Pos + ax * BodyPastBones, out var e, out _))
                    r = MathF.Max(r, Vector2.Distance(s, e));
            lo = Vector2.Min(lo, s - new Vector2(r));
            hi = Vector2.Max(hi, s + new Vector2(r));
        }
    }

    private static Vector2 Out(Vector2 p, Vector2 mid, float grow)
    {
        var d = p - mid;
        var len = d.Length();
        return len > 1e-3f ? p + d * (grow / len) : p;
    }
}
