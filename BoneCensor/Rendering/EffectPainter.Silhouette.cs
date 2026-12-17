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

    /// Most triangles reserved at once, well inside 16-bit indices.
    private const int TriChunk = 4096;

    private void Silhouette(ImDrawListPtr dl, List<Blob> blobs, in PaintTarget t, CensorEffect e)
    {
        var col = Colour(e.Color, e.Opacity);
        var tris = e.WholeBody ? t.BodyTris : t.SkinTris;

        // Not known yet (models loading, mesh cover off, no skin found):
        // the region's own outline, so it's still covered.
        if (tris == null || tris.Count == 0)
        {
            foreach (var b in blobs) dl.AddRectFilled(b.Min, b.Max, col, b.Rounding);
            return;
        }

        if (e.WholeBody && !bodiesDrawn.Add((t.Owner, e))) return;

        cost.Blobs += tris.Count;
        EmitTris(dl, tris, col, Math.Clamp(e.Grow, 0f, 16f));
    }

    /// Every triangle filled in `col`, each corner pushed `grow` pixels
    /// away from its triangle's middle so neighbours overlap instead of
    /// leaving hairline seams. Written straight into what PrimReserve set
    /// aside, as EmitGlyphs does: a body is thousands of triangles.
    private unsafe void EmitTris(ImDrawListPtr dl, ScreenTris tris, uint col, float grow)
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
            for (var i = start; i < start + n; i++)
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
        }
    }

    // The box a cut layer is drawn over.
    private readonly List<Blob> cutBlobs = new(1);

    /// A layer cut to a silhouette shape: drawn over the box around the
    /// triangles, inside a stencil of them (UnderUi). False when it can't
    /// be (not under the UI, or the triangles aren't known yet): the layer
    /// is then drawn over the region with a plain outline.
    private bool Cut(ImDrawListPtr dl, in PaintTarget t, CensorEffect e)
    {
        var body = e.CutToBody;
        if (!body && !e.CutToSkin(t.Shape)) return false;
        if (under?.Is(dl) != true) return false;

        var tris = body ? t.BodyTris : t.SkinTris;
        if (tris == null || tris.Count == 0) return false;

        // The whole body once per character, however many regions have it.
        if (body && !bodiesDrawn.Add((t.Owner, e))) return true;

        // Triangles reaching past the screen don't need covering there.
        var lo = new Vector2(float.MaxValue);
        var hi = new Vector2(float.MinValue);
        for (var i = 0; i < tris.Count; i++)
        {
            lo = Vector2.Min(lo, Vector2.Min(new Vector2(tris.Ax[i], tris.Ay[i]),
                                             Vector2.Min(new Vector2(tris.Bx[i], tris.By[i]), new Vector2(tris.Cx[i], tris.Cy[i]))));
            hi = Vector2.Max(hi, Vector2.Max(new Vector2(tris.Ax[i], tris.Ay[i]),
                                             Vector2.Max(new Vector2(tris.Bx[i], tris.By[i]), new Vector2(tris.Cx[i], tris.Cy[i]))));
        }

        var grow = Math.Clamp(e.Grow, 0f, 16f);
        lo = Vector2.Max(lo - new Vector2(grow + 1f), Projection.ViewMin);
        hi = Vector2.Min(hi + new Vector2(grow + 1f), Projection.ViewMax);
        if (hi.X - lo.X < 1f || hi.Y - lo.Y < 1f) return true;

        // The layer square over the box, and flat: a feather would fade at
        // the box, not at the body.
        var flat = e.Clone();
        flat.Shape = LayerShape.Square;
        flat.Size = 1f;
        flat.Feather = 0f;

        cutBlobs.Clear();
        cutBlobs.Add(new Blob(lo, hi, 0f));
        var half = (hi - lo) * 0.5f;
        under.BeginMask(dl, tris, grow);
        PaintOne(dl, cutBlobs, t with { Origin = (lo + hi) * 0.5f, Extent = MathF.Max(half.X, half.Y) }, flat);
        under.EndMask(dl);
        return true;
    }

    private static Vector2 Out(Vector2 p, Vector2 mid, float grow)
    {
        var d = p - mid;
        var len = d.Length();
        return len > 1e-3f ? p + d * (grow / len) : p;
    }
}
