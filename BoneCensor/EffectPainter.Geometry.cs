using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using static BoneCensor.CensorMath;

namespace BoneCensor;

/// Shape outlines, clipped fills and feathering.
internal sealed partial class EffectPainter
{
    // ================= geometry =================

    /// The blob's outline as a convex polygon in shapePts; returns its size.
    private int Shape(in Blob b)
    {
        var half = b.Half;
        var r = Math.Clamp(b.Rounding, 0f, MathF.Min(half.X, half.Y));
        if (r < 0.5f)
        {
            shapePts[0] = b.Min;
            shapePts[1] = new Vector2(b.Max.X, b.Min.Y);
            shapePts[2] = b.Max;
            shapePts[3] = new Vector2(b.Min.X, b.Max.Y);
            return 4;
        }

        return Arcs(shapePts, b.Min, b.Max, r);
    }

    // ================= feathering =================

    /// Feathering for the fills that follow, over `feather` of the blob's
    /// radius. Off when that comes to under a pixel.
    private void SetFade(in Blob b, float feather)
    {
        var minHalf = MathF.Min(b.Half.X, b.Half.Y);
        fadeW = Math.Clamp(feather, 0f, 1f) * minHalf;
        fadeOn = fadeW >= 0.75f;
        if (!fadeOn) return;

        fadeBlob = b;
        fadeR = Math.Clamp(b.Rounding, 0f, minHalf);
        white = ImGui.GetFontTexUvWhitePixel();
        Arcs(fadeOuter, b.Min, b.Max, fadeR);
        Arcs(fadeInner, b.Min + new Vector2(fadeW), b.Max - new Vector2(fadeW), MathF.Max(fadeR - fadeW, 0f));
    }

    /// Fills the convex polygon src[..n], fading out towards the edge of the
    /// SetFade blob. The polygon is cut to the blob's solid middle and to
    /// each quad of its rim, so wherever the fade bends there is a vertex
    /// to carry it. Texture coordinates are uvAt + position * uvPerPx.
    private void FillFaded(ImDrawListPtr dl, Vector2[] src, int n, uint col, Vector2 uvAt, Vector2 uvPerPx)
    {
        if (n < 3) return;

        var lo = src[0];
        var hi = src[0];
        for (var i = 1; i < n; i++)
        {
            lo = Vector2.Min(lo, src[i]);
            hi = Vector2.Max(hi, src[i]);
        }

        var piece = ClipConvex(src, n, fadeInner, ShapeMax, fadeBlob.Centre, out var m);
        Emit(dl, piece, m, col, uvAt, uvPerPx);

        for (var k = 0; k < ShapeMax; k++)
        {
            var k1 = (k + 1) % ShapeMax;
            fadeQuad[0] = fadeOuter[k];
            fadeQuad[1] = fadeOuter[k1];
            fadeQuad[2] = fadeInner[k1];
            fadeQuad[3] = fadeInner[k];

            // Corners of an unrounded blob collapse to slivers; skip them.
            var d1 = fadeQuad[2] - fadeQuad[0];
            var d2 = fadeQuad[3] - fadeQuad[1];
            if (MathF.Abs(d1.X * d2.Y - d1.Y * d2.X) < 0.02f) continue;

            var qlo = Vector2.Min(Vector2.Min(fadeQuad[0], fadeQuad[1]), Vector2.Min(fadeQuad[2], fadeQuad[3]));
            var qhi = Vector2.Max(Vector2.Max(fadeQuad[0], fadeQuad[1]), Vector2.Max(fadeQuad[2], fadeQuad[3]));
            if (qhi.X < lo.X || qlo.X > hi.X || qhi.Y < lo.Y || qlo.Y > hi.Y) continue;

            var inside = (fadeQuad[0] + fadeQuad[1] + fadeQuad[2] + fadeQuad[3]) * 0.25f;
            piece = ClipConvex(src, n, fadeQuad, 4, inside, out m);
            Emit(dl, piece, m, col, uvAt, uvPerPx);
        }
    }

    /// src[..n] cut to the convex polygon poly[..pn]; `inside` is any point
    /// inside poly. The result is in one of the fade scratch arrays.
    private Vector2[] ClipConvex(Vector2[] src, int n, Vector2[] poly, int pn, Vector2 inside, out int m)
    {
        Array.Copy(src, fadeA, n);
        var cur = fadeA;
        var next = fadeB;
        m = n;

        for (var i = 0; i < pn && m >= 3; i++)
        {
            var a = poly[i];
            var edge = poly[(i + 1) % pn] - a;
            if (edge.LengthSquared() < 1e-6f) continue;

            var nrm = new Vector2(-edge.Y, edge.X);
            if (Vector2.Dot(inside - a, nrm) < 0f) nrm = -nrm;
            m = ClipHalf(cur, m, next, nrm, Vector2.Dot(nrm, a));
            (cur, next) = (next, cur);
        }

        return cur;
    }

    /// A convex polygon as a fan, each vertex faded by its own distance to
    /// the SetFade blob's edge, drawn with the draw list's current texture.
    private void Emit(ImDrawListPtr dl, Vector2[] pts, int m, uint col, Vector2 uvAt, Vector2 uvPerPx)
    {
        if (m < 3) return;

        dl.PrimReserve(3 * (m - 2), 3 * (m - 2));
        for (var i = 1; i + 1 < m; i++)
        {
            FadedVtx(dl, pts[0], col, uvAt, uvPerPx);
            FadedVtx(dl, pts[i], col, uvAt, uvPerPx);
            FadedVtx(dl, pts[i + 1], col, uvAt, uvPerPx);
        }
    }

    private void FadedVtx(ImDrawListPtr dl, Vector2 p, uint col, Vector2 uvAt, Vector2 uvPerPx)
        => dl.PrimVtx(p, uvAt + p * uvPerPx, Faded(col, EdgeAlpha(fadeBlob, fadeR, fadeW, p)));

    /// Fills the part of the shape (shapePts[..n]) whose projection on
    /// `axis` lies in [lo, hi], moved by `offset`.
    private void FillBand(ImDrawListPtr dl, int n, Vector2 axis, float lo, float hi, Vector2 offset, uint col)
    {
        var m = ClipHalf(shapePts, n, clipA, axis, lo);
        m = ClipHalf(clipA, m, clipB, -axis, -hi);
        if (m < 3) return;

        if (offset != Vector2.Zero)
            for (var i = 0; i < m; i++) clipB[i] += offset;

        if (fadeOn) FillFaded(dl, clipB, m, col, white, Vector2.Zero);
        else dl.AddConvexPolyFilled(ref clipB[0], m, col);
    }
}
