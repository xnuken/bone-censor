using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace BoneCensor;

/// A triangle on screen, with each corner's view depth in metres.
internal readonly record struct ScreenTri(Vector2 A, Vector2 B, Vector2 C, float Za, float Zb, float Zc);

/// Triangles on screen, each coordinate in its own array, so ArmMask can
/// look at 16 of them at a time through AVX-512, or 8 through AVX2.
internal sealed class ScreenTris : IEnumerable<ScreenTri>
{
    public float[] Ax = Array.Empty<float>(), Ay = Array.Empty<float>();
    public float[] Bx = Array.Empty<float>(), By = Array.Empty<float>();
    public float[] Cx = Array.Empty<float>(), Cy = Array.Empty<float>();
    public float[] Za = Array.Empty<float>(), Zb = Array.Empty<float>(), Zc = Array.Empty<float>();
    public int Count;

    public void Clear() => Count = 0;

    public void Add(in ScreenTri t)
        => Add(t.A.X, t.A.Y, t.B.X, t.B.Y, t.C.X, t.C.Y, t.Za, t.Zb, t.Zc);

    public void Add(float ax, float ay, float bx, float by, float cx, float cy, float za, float zb, float zc)
    {
        if (Count == Ax.Length) Grow();
        var i = Count++;
        Ax[i] = ax; Ay[i] = ay; Bx[i] = bx; By[i] = by; Cx[i] = cx; Cy[i] = cy;
        Za[i] = za; Zb[i] = zb; Zc[i] = zc;
    }

    public void AddRange(IEnumerable<ScreenTri> tris)
    {
        foreach (var t in tris) Add(t);
    }

    public ScreenTri this[int i]
        => new(new(Ax[i], Ay[i]), new(Bx[i], By[i]), new(Cx[i], Cy[i]), Za[i], Zb[i], Zc[i]);

    public IEnumerator<ScreenTri> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void Grow()
    {
        var n = Math.Max(Ax.Length * 2, 256);
        Array.Resize(ref Ax, n); Array.Resize(ref Ay, n);
        Array.Resize(ref Bx, n); Array.Resize(ref By, n);
        Array.Resize(ref Cx, n); Array.Resize(ref Cy, n);
        Array.Resize(ref Za, n); Array.Resize(ref Zb, n); Array.Resize(ref Zc, n);
    }
}

/// Where a character's arm is what shows on screen, inside a region that was
/// just censored, so it can be painted back from the game frame. The area is
/// cut into a grid of cells; a cell is arm when an arm triangle covers its
/// middle nearer the camera than any other part of the character there.
/// Only cells whose every neighbour is arm too are kept: centre sampling
/// can't tell where in a cell the arm's edge is, and the posed model can be
/// off by a little, so the arm's edge stays censored. The result is a set of
/// rectangles (runs of cells, merged down the rows). Built in two steps, so
/// the rest of the body is only posed when an arm is there: FindArms, then
/// Finish. Pure maths, so it can be tested.
internal sealed class ArmMask
{
    /// Cells per area by default, beyond which cells grow instead.
    public const int MaxCells = 16384;

    /// Smallest cell, in pixels.
    public const float MinCell = 2f;

    /// How much nearer the camera than the rest of the body (metres) an arm
    /// has to be to show, so an arm resting on the body still counts as
    /// touching it and stays censored there.
    public const float InFront = 0.01f;

    /// Triangles over at most this many cell middles across and down are
    /// drawn 16 or 8 at a time in RasterAll; bigger ones go to Raster.
    private const int Small = 3;

    public Vector2 Origin;
    public float Cell;
    public int W, H;

    /// The cells to paint back, W * H, row by row.
    public bool[] On = Array.Empty<bool>();

    /// What to paint back: rectangles with no rounding, not overlapping.
    public readonly List<Blob> Rects = new();

    private float[] arm = Array.Empty<float>();
    private float[] body = Array.Empty<float>();

    // Per cell, 1 where the arm shows, in a grid one cell bigger all round
    // whose border is 1 (outside nothing holds the arm's edge back); and
    // each of its rows shrunk sideways, for the shrink down the columns.
    private byte[] shows = Array.Empty<byte>();
    private byte[] across = Array.Empty<byte>();

    // The cells the arm covers and its farthest depth, from FindArms. The
    // rest of the body only matters there, and only nearer than that.
    private int ax0, ay0, ax1, ay1;
    private float armFar;
    private readonly Dictionary<(int X0, int X1), int> above = new();
    private readonly Dictionary<(int X0, int X1), int> row = new();

    /// Starts the mask over [lo, hi], clamped to the view, with the arms,
    /// of one character or several, in at most `maxCells` cells (MaxCells
    /// when 0). False when no arm lands there; then there's nothing to
    /// paint back.
    public bool FindArms(Vector2 lo, Vector2 hi, IReadOnlyList<ScreenTris> arms, Vector2 viewMin, Vector2 viewMax,
                         int maxCells = 0)
    {
        Rects.Clear();
        W = H = 0;

        var count = 0;
        foreach (var a in arms) count += a.Count;

        lo = Vector2.Max(lo, viewMin);
        hi = Vector2.Min(hi, viewMax);
        if (!(hi.X - lo.X >= 1f && hi.Y - lo.Y >= 1f) || count == 0) return false;     // also NaN

        var size = hi - lo;
        Cell = MathF.Max(MinCell, MathF.Sqrt(size.X * size.Y / (maxCells > 0 ? maxCells : MaxCells)));
        W = Math.Max((int)MathF.Ceiling(size.X / Cell), 1);
        H = Math.Max((int)MathF.Ceiling(size.Y / Cell), 1);
        Origin = lo;

        var n = W * H;
        if (arm.Length < n)
        {
            arm = new float[n];
            body = new float[n];
        }

        var padded = (W + 2) * (H + 2);
        if (shows.Length < padded)
        {
            shows = new byte[padded];
            across = new byte[padded];
        }

        if (On.Length != n) On = new bool[n];

        Array.Fill(arm, float.PositiveInfinity, 0, n);
        foreach (var a in arms) RasterAll(a, arm, 0, 0, W - 1, H - 1, float.PositiveInfinity);

        ax0 = ay0 = int.MaxValue;
        ax1 = ay1 = -1;
        armFar = 0f;
        for (var y = 0; y < H; y++)
        {
            if (!ArmInRow(arm.AsSpan(y * W, W), out var first, out var last, out var far)) continue;
            ax0 = Math.Min(ax0, first); ax1 = Math.Max(ax1, last);
            ay0 = Math.Min(ay0, y); ay1 = y;
            armFar = MathF.Max(armFar, far);
        }

        return ax1 >= 0;
    }

    /// Finishes the mask with what can be in front of the arms, after
    /// FindArms found one. False when none of them shows.
    public bool Finish(IReadOnlyList<ScreenTris> rest)
    {
        Rects.Clear();
        if (ax1 < 0 || W == 0) return false;

        var n = W * H;
        Array.Fill(body, float.PositiveInfinity, 0, n);

        // Anything at least InFront behind the arm's farthest point can't
        // be in front of it anywhere.
        foreach (var r in rest) RasterAll(r, body, ax0, ay0, ax1, ay1, armFar + InFront);

        // Where the arm shows, then shrunk by a cell: sideways along each
        // row, then down the columns. An infinite arm (none) never shows.
        var pw = W + 2;
        shows.AsSpan(0, pw).Fill(1);
        shows.AsSpan((H + 1) * pw, pw).Fill(1);
        across.AsSpan(0, pw).Fill(1);
        across.AsSpan((H + 1) * pw, pw).Fill(1);
        for (var y = 0; y < H; y++)
        {
            var row = shows.AsSpan((y + 1) * pw, pw);
            row[0] = row[W + 1] = 1;
            InFrontOf(arm.AsSpan(y * W, W), body.AsSpan(y * W, W), row.Slice(1, W));
            And3(row, row.Slice(1), row.Slice(2), across.AsSpan((y + 1) * pw, W));
        }

        var on = MemoryMarshal.AsBytes(On.AsSpan());
        for (var y = 0; y < H; y++)
            And3(across.AsSpan(y * pw), across.AsSpan((y + 1) * pw), across.AsSpan((y + 2) * pw), on.Slice(y * W, W));

        BuildRects();
        return Rects.Count > 0;
    }

    /// Both steps at once, for one set of arms and one of the rest.
    public bool Build(Vector2 lo, Vector2 hi, ScreenTris arms, ScreenTris rest, Vector2 viewMin, Vector2 viewMax)
        => FindArms(lo, hi, new[] { arms }, viewMin, viewMax) && Finish(new[] { rest });

    /// Whether the cell under `p` is painted back.
    public bool Covers(Vector2 p)
    {
        if (W == 0) return false;
        var x = (int)MathF.Floor((p.X - Origin.X) / Cell);
        var y = (int)MathF.Floor((p.Y - Origin.Y) / Cell);
        return x >= 0 && x < W && y >= 0 && y < H && On[y * W + x];
    }

    /// Every triangle of `tris` through Raster. Most of a body is elsewhere
    /// on the screen, behind, or small enough to miss every cell middle, so
    /// 16 triangles at a time with AVX-512, or 8 with AVX2, are checked for
    /// that first, and those over a few cell middles (Small) are drawn
    /// there and then, one middle of each at a time. Only bigger ones go to
    /// Raster one by one.
    private void RasterAll(ScreenTris tris, float[] depth, int cx0, int cy0, int cx1, int cy1, float far)
    {
        var inv = 1f / Cell;
        var i = 0;

        if (Vector512.IsHardwareAccelerated)
        {
            var vInv = Vector512.Create(inv);
            var ox = Vector512.Create(Origin.X * inv + 0.5f);
            var oy = Vector512.Create(Origin.Y * inv + 0.5f);
            var vx0 = Vector512.Create((float)cx0); var vx1 = Vector512.Create((float)cx1);
            var vy0 = Vector512.Create((float)cy0); var vy1 = Vector512.Create((float)cy1);
            var vFar = Vector512.Create(far);

            // Hit cells and depths, lane by lane. Outside the loop: stack
            // taken inside one is only given back when the method returns.
            Span<float> lanes = stackalloc float[3 * Vector512<float>.Count];

            for (; i + Vector512<float>.Count <= tris.Count; i += Vector512<float>.Count)
            {
                var ax = Vector512.Create(tris.Ax.AsSpan(i)); var bx = Vector512.Create(tris.Bx.AsSpan(i));
                var cx = Vector512.Create(tris.Cx.AsSpan(i));
                var ay = Vector512.Create(tris.Ay.AsSpan(i)); var by = Vector512.Create(tris.By.AsSpan(i));
                var cy = Vector512.Create(tris.Cy.AsSpan(i));
                var za = Vector512.Create(tris.Za.AsSpan(i)); var zb = Vector512.Create(tris.Zb.AsSpan(i));
                var zc = Vector512.Create(tris.Zc.AsSpan(i));

                // Cell indices whose middles the bounds reach, as in Raster.
                var x0 = Vector512.Max(Vector512.Ceiling(Vector512.FusedMultiplyAdd(Vector512.Min(ax, Vector512.Min(bx, cx)), vInv, -ox)), vx0);
                var x1 = Vector512.Min(Vector512.Floor(Vector512.FusedMultiplyAdd(Vector512.Max(ax, Vector512.Max(bx, cx)), vInv, -ox)), vx1);
                var y0 = Vector512.Max(Vector512.Ceiling(Vector512.FusedMultiplyAdd(Vector512.Min(ay, Vector512.Min(by, cy)), vInv, -oy)), vy0);
                var y1 = Vector512.Min(Vector512.Floor(Vector512.FusedMultiplyAdd(Vector512.Max(ay, Vector512.Max(by, cy)), vInv, -oy)), vy1);

                var behind = Vector512.GreaterThanOrEqual(za, vFar) & Vector512.GreaterThanOrEqual(zb, vFar) &
                             Vector512.GreaterThanOrEqual(zc, vFar);
                var keep = Vector512.LessThanOrEqual(x0, x1) & Vector512.LessThanOrEqual(y0, y1) & ~behind;
                if (keep == Vector512<float>.Zero) continue;

                // Over at most Small x Small cell middles, as most of a dense
                // body is: the whole of Raster for all of them at once, one
                // cell middle of each at a time, then the hits.
                var span = Vector512.Create(Small - 1f);
                var small = keep & Vector512.LessThanOrEqual(x1 - x0, span) & Vector512.LessThanOrEqual(y1 - y0, span);
                if (small != Vector512<float>.Zero)
                {
                    var zero = Vector512<float>.Zero;
                    var area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
                    var ia = Vector512<float>.One / area;
                    small &= Vector512.GreaterThanOrEqual(Vector512.Abs(area), Vector512.Create(1e-6f)) &
                             Vector512.GreaterThan(za, zero) & Vector512.GreaterThan(zb, zero) & Vector512.GreaterThan(zc, zero);

                    for (var dy = 0; dy < Small && small != zero; dy++)
                    {
                        var gy = y0 + Vector512.Create((float)dy);
                        var rowOk = small & Vector512.LessThanOrEqual(gy, y1);
                        if (rowOk == zero) break;
                        var py = (gy + Vector512.Create(0.5f)) * Vector512.Create(Cell) + Vector512.Create(Origin.Y);

                        for (var dx = 0; dx < Small; dx++)
                        {
                            var gx = x0 + Vector512.Create((float)dx);
                            var at = rowOk & Vector512.LessThanOrEqual(gx, x1);
                            if (at == zero) break;

                            var px = (gx + Vector512.Create(0.5f)) * Vector512.Create(Cell) + Vector512.Create(Origin.X);
                            var wa = ((bx - px) * (cy - py) - (by - py) * (cx - px)) * ia;
                            var wb = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) * ia;
                            var wc = Vector512<float>.One - wa - wb;
                            var hit = at & Vector512.GreaterThanOrEqual(wa, zero) & Vector512.GreaterThanOrEqual(wb, zero) &
                                      Vector512.GreaterThanOrEqual(wc, zero);

                            var bits = Vector512.ExtractMostSignificantBits(hit);
                            if (bits == 0) continue;

                            var z = Vector512<float>.One / (wa / za + wb / zb + wc / zc);
                            gx.CopyTo(lanes);
                            gy.CopyTo(lanes.Slice(Vector512<float>.Count));
                            z.CopyTo(lanes.Slice(2 * Vector512<float>.Count));

                            // One by one: two of them can be over the same cell.
                            for (; bits != 0; bits &= bits - 1)
                            {
                                var l = BitOperations.TrailingZeroCount(bits);
                                var k = (int)lanes[Vector512<float>.Count + l] * W + (int)lanes[l];
                                var d = lanes[2 * Vector512<float>.Count + l];
                                if (d < depth[k]) depth[k] = d;
                            }
                        }
                    }
                }

                // Small ones with no area or a corner behind the camera are
                // done with: Raster would skip them as well.
                small = keep & Vector512.LessThanOrEqual(x1 - x0, span) & Vector512.LessThanOrEqual(y1 - y0, span);
                for (var bits = Vector512.ExtractMostSignificantBits(keep & ~small); bits != 0; bits &= bits - 1)
                    Raster(tris, i + BitOperations.TrailingZeroCount(bits), depth, cx0, cy0, cx1, cy1, far);
            }
        }

        if (Vector256.IsHardwareAccelerated && i + Vector256<float>.Count <= tris.Count)
        {
            var vInv = Vector256.Create(inv);
            var ox = Vector256.Create(Origin.X * inv + 0.5f);
            var oy = Vector256.Create(Origin.Y * inv + 0.5f);
            var vx0 = Vector256.Create((float)cx0); var vx1 = Vector256.Create((float)cx1);
            var vy0 = Vector256.Create((float)cy0); var vy1 = Vector256.Create((float)cy1);
            var vFar = Vector256.Create(far);

            // Hit cells and depths, lane by lane. Outside the loop: stack
            // taken inside one is only given back when the method returns.
            Span<float> lanes = stackalloc float[3 * Vector256<float>.Count];

            for (; i + Vector256<float>.Count <= tris.Count; i += Vector256<float>.Count)
            {
                var ax = Vector256.Create(tris.Ax.AsSpan(i)); var bx = Vector256.Create(tris.Bx.AsSpan(i));
                var cx = Vector256.Create(tris.Cx.AsSpan(i));
                var ay = Vector256.Create(tris.Ay.AsSpan(i)); var by = Vector256.Create(tris.By.AsSpan(i));
                var cy = Vector256.Create(tris.Cy.AsSpan(i));
                var za = Vector256.Create(tris.Za.AsSpan(i)); var zb = Vector256.Create(tris.Zb.AsSpan(i));
                var zc = Vector256.Create(tris.Zc.AsSpan(i));

                // Cell indices whose middles the bounds reach, as in Raster.
                var x0 = Vector256.Max(Vector256.Ceiling(Vector256.FusedMultiplyAdd(Vector256.Min(ax, Vector256.Min(bx, cx)), vInv, -ox)), vx0);
                var x1 = Vector256.Min(Vector256.Floor(Vector256.FusedMultiplyAdd(Vector256.Max(ax, Vector256.Max(bx, cx)), vInv, -ox)), vx1);
                var y0 = Vector256.Max(Vector256.Ceiling(Vector256.FusedMultiplyAdd(Vector256.Min(ay, Vector256.Min(by, cy)), vInv, -oy)), vy0);
                var y1 = Vector256.Min(Vector256.Floor(Vector256.FusedMultiplyAdd(Vector256.Max(ay, Vector256.Max(by, cy)), vInv, -oy)), vy1);

                var behind = Vector256.GreaterThanOrEqual(za, vFar) & Vector256.GreaterThanOrEqual(zb, vFar) &
                             Vector256.GreaterThanOrEqual(zc, vFar);
                var keep = Vector256.LessThanOrEqual(x0, x1) & Vector256.LessThanOrEqual(y0, y1) & ~behind;
                if (keep == Vector256<float>.Zero) continue;

                // Over at most Small x Small cell middles: as in the AVX-512 loop.
                var span = Vector256.Create(Small - 1f);
                var small = keep & Vector256.LessThanOrEqual(x1 - x0, span) & Vector256.LessThanOrEqual(y1 - y0, span);
                if (small != Vector256<float>.Zero)
                {
                    var zero = Vector256<float>.Zero;
                    var area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
                    var ia = Vector256<float>.One / area;
                    small &= Vector256.GreaterThanOrEqual(Vector256.Abs(area), Vector256.Create(1e-6f)) &
                             Vector256.GreaterThan(za, zero) & Vector256.GreaterThan(zb, zero) & Vector256.GreaterThan(zc, zero);

                    for (var dy = 0; dy < Small && small != zero; dy++)
                    {
                        var gy = y0 + Vector256.Create((float)dy);
                        var rowOk = small & Vector256.LessThanOrEqual(gy, y1);
                        if (rowOk == zero) break;
                        var py = (gy + Vector256.Create(0.5f)) * Vector256.Create(Cell) + Vector256.Create(Origin.Y);

                        for (var dx = 0; dx < Small; dx++)
                        {
                            var gx = x0 + Vector256.Create((float)dx);
                            var at = rowOk & Vector256.LessThanOrEqual(gx, x1);
                            if (at == zero) break;

                            var px = (gx + Vector256.Create(0.5f)) * Vector256.Create(Cell) + Vector256.Create(Origin.X);
                            var wa = ((bx - px) * (cy - py) - (by - py) * (cx - px)) * ia;
                            var wb = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) * ia;
                            var wc = Vector256<float>.One - wa - wb;
                            var hit = at & Vector256.GreaterThanOrEqual(wa, zero) & Vector256.GreaterThanOrEqual(wb, zero) &
                                      Vector256.GreaterThanOrEqual(wc, zero);

                            var bits = Vector256.ExtractMostSignificantBits(hit);
                            if (bits == 0) continue;

                            var z = Vector256<float>.One / (wa / za + wb / zb + wc / zc);
                            gx.CopyTo(lanes);
                            gy.CopyTo(lanes.Slice(Vector256<float>.Count));
                            z.CopyTo(lanes.Slice(2 * Vector256<float>.Count));

                            // One by one: two of them can be over the same cell.
                            for (; bits != 0; bits &= bits - 1)
                            {
                                var l = BitOperations.TrailingZeroCount(bits);
                                var k = (int)lanes[Vector256<float>.Count + l] * W + (int)lanes[l];
                                var d = lanes[2 * Vector256<float>.Count + l];
                                if (d < depth[k]) depth[k] = d;
                            }
                        }
                    }
                }

                small = keep & Vector256.LessThanOrEqual(x1 - x0, span) & Vector256.LessThanOrEqual(y1 - y0, span);
                for (var bits = Vector256.ExtractMostSignificantBits(keep & ~small); bits != 0; bits &= bits - 1)
                    Raster(tris, i + BitOperations.TrailingZeroCount(bits), depth, cx0, cy0, cx1, cy1, far);
            }
        }

        for (; i < tris.Count; i++) Raster(tris, i, depth, cx0, cy0, cx1, cy1, far);
    }

    /// The nearest depth of triangle `i` at each cell middle it covers
    /// within cells [cx0, cx1] x [cy0, cy1], kept in `depth` where nearer
    /// than what's there. A triangle wholly at or beyond `far` is skipped.
    /// Depth is interpolated as 1/z, which is what is linear across the
    /// screen. Along a row, 16 or 8 cells at a time where the CPU can.
    private void Raster(ScreenTris tris, int i, float[] depth, int cx0, int cy0, int cx1, int cy1, float far)
    {
        float za = tris.Za[i], zb = tris.Zb[i], zc = tris.Zc[i];
        if (za >= far && zb >= far && zc >= far) return;

        var a = new Vector2(tris.Ax[i], tris.Ay[i]);
        var b = new Vector2(tris.Bx[i], tris.By[i]);
        var c = new Vector2(tris.Cx[i], tris.Cy[i]);

        // Cell indices whose middles the triangle's bounds reach.
        var inv = 1f / Cell;
        var lx = (MathF.Min(a.X, MathF.Min(b.X, c.X)) - Origin.X) * inv - 0.5f;
        var hx = (MathF.Max(a.X, MathF.Max(b.X, c.X)) - Origin.X) * inv - 0.5f;
        var ly = (MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) - Origin.Y) * inv - 0.5f;
        var hy = (MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) - Origin.Y) * inv - 0.5f;
        if (!(hx >= cx0 && lx <= cx1 && hy >= cy0 && ly <= cy1)) return;          // also NaN

        var x0 = Math.Max((int)MathF.Ceiling(lx), cx0);
        var y0 = Math.Max((int)MathF.Ceiling(ly), cy0);
        var x1 = Math.Min((int)MathF.Floor(hx), cx1);
        var y1 = Math.Min((int)MathF.Floor(hy), cy1);
        if (x0 > x1 || y0 > y1) return;                     // small, between cell middles

        var area = Cross(b - a, c - a);
        if (MathF.Abs(area) < 1e-6f) return;
        if (!(za > 0f && zb > 0f && zc > 0f)) return;

        var ia = 1f / area;

        for (var y = y0; y <= y1; y++)
        {
            var py = Origin.Y + (y + 0.5f) * Cell;
            var x = x0;

            if (Vector512.IsHardwareAccelerated)
                for (; x + Vector512<float>.Count - 1 <= x1; x += Vector512<float>.Count)
                    RowCells512(a, b, c, za, zb, zc, ia, x, py, depth.AsSpan(y * W + x, Vector512<float>.Count));

            if (Vector256.IsHardwareAccelerated)
                for (; x + Vector256<float>.Count - 1 <= x1; x += Vector256<float>.Count)
                    RowCells256(a, b, c, za, zb, zc, ia, x, py, depth.AsSpan(y * W + x, Vector256<float>.Count));

            for (; x <= x1; x++)
            {
                var p = new Vector2(Origin.X + (x + 0.5f) * Cell, py);
                var wa = Cross(b - p, c - p) * ia;
                var wb = Cross(c - p, a - p) * ia;
                var wc = 1f - wa - wb;
                if (wa < 0f || wb < 0f || wc < 0f) continue;

                var z = 1f / (wa / za + wb / zb + wc / zc);
                var k = y * W + x;
                if (z < depth[k]) depth[k] = z;
            }
        }
    }

    /// Raster's inner loop for 16 cells of a row from cell `x`.
    private void RowCells512(Vector2 a, Vector2 b, Vector2 c, float za, float zb, float zc, float ia, int x, float py,
                            Span<float> depth)
    {
        var px = (Vector512.Create((float)x) + Vector512<float>.Indices + Vector512.Create(0.5f)) * Vector512.Create(Cell) +
                 Vector512.Create(Origin.X);
        var vy = Vector512.Create(py);
        var wa = ((Vector512.Create(b.X) - px) * (Vector512.Create(c.Y) - vy) -
                  (Vector512.Create(b.Y) - vy) * (Vector512.Create(c.X) - px)) * Vector512.Create(ia);
        var wb = ((Vector512.Create(c.X) - px) * (Vector512.Create(a.Y) - vy) -
                  (Vector512.Create(c.Y) - vy) * (Vector512.Create(a.X) - px)) * Vector512.Create(ia);
        var wc = Vector512<float>.One - wa - wb;
        var zero = Vector512<float>.Zero;
        var inside = Vector512.GreaterThanOrEqual(wa, zero) & Vector512.GreaterThanOrEqual(wb, zero) &
                     Vector512.GreaterThanOrEqual(wc, zero);
        if (inside == zero) return;

        var z = Vector512<float>.One / (wa / Vector512.Create(za) + wb / Vector512.Create(zb) + wc / Vector512.Create(zc));
        var d = Vector512.Create(depth);
        Vector512.ConditionalSelect(inside & Vector512.LessThan(z, d), z, d).CopyTo(depth);
    }

    /// Raster's inner loop for 8 cells of a row from cell `x`.
    private void RowCells256(Vector2 a, Vector2 b, Vector2 c, float za, float zb, float zc, float ia, int x, float py,
                            Span<float> depth)
    {
        var px = (Vector256.Create((float)x) + Vector256<float>.Indices + Vector256.Create(0.5f)) * Vector256.Create(Cell) +
                 Vector256.Create(Origin.X);
        var vy = Vector256.Create(py);
        var wa = ((Vector256.Create(b.X) - px) * (Vector256.Create(c.Y) - vy) -
                  (Vector256.Create(b.Y) - vy) * (Vector256.Create(c.X) - px)) * Vector256.Create(ia);
        var wb = ((Vector256.Create(c.X) - px) * (Vector256.Create(a.Y) - vy) -
                  (Vector256.Create(c.Y) - vy) * (Vector256.Create(a.X) - px)) * Vector256.Create(ia);
        var wc = Vector256<float>.One - wa - wb;
        var zero = Vector256<float>.Zero;
        var inside = Vector256.GreaterThanOrEqual(wa, zero) & Vector256.GreaterThanOrEqual(wb, zero) &
                     Vector256.GreaterThanOrEqual(wc, zero);
        if (inside == zero) return;

        var z = Vector256<float>.One / (wa / Vector256.Create(za) + wb / Vector256.Create(zb) + wc / Vector256.Create(zc));
        var d = Vector256.Create(depth);
        Vector256.ConditionalSelect(inside & Vector256.LessThan(z, d), z, d).CopyTo(depth);
    }

    // ================= grid passes =================

    /// Whether any cell of `row` has an arm (a finite depth), and where the
    /// first and last are and the farthest depth. 16 or 8 cells at a time.
    private static bool ArmInRow(ReadOnlySpan<float> row, out int first, out int last, out float far)
    {
        first = int.MaxValue;
        last = -1;
        far = 0f;
        var x = 0;

        if (Vector512.IsHardwareAccelerated)
        {
            var inf = Vector512.Create(float.PositiveInfinity);
            var farV = Vector512<float>.Zero;
            for (; x + Vector512<float>.Count <= row.Length; x += Vector512<float>.Count)
            {
                var z = Vector512.Create(row.Slice(x));
                var arm = Vector512.LessThan(z, inf);           // NaN isn't an arm either
                var bits = Vector512.ExtractMostSignificantBits(arm);
                if (bits == 0) continue;

                first = Math.Min(first, x + BitOperations.TrailingZeroCount(bits));
                last = x + 63 - BitOperations.LeadingZeroCount(bits);
                farV = Vector512.Max(farV, Vector512.ConditionalSelect(arm, z, Vector512<float>.Zero));
            }

            for (var l = 0; l < Vector512<float>.Count; l++) far = MathF.Max(far, farV[l]);
        }

        if (Vector256.IsHardwareAccelerated)
        {
            var inf = Vector256.Create(float.PositiveInfinity);
            var farV = Vector256<float>.Zero;
            for (; x + Vector256<float>.Count <= row.Length; x += Vector256<float>.Count)
            {
                var z = Vector256.Create(row.Slice(x));
                var arm = Vector256.LessThan(z, inf);
                var bits = Vector256.ExtractMostSignificantBits(arm);
                if (bits == 0) continue;

                first = Math.Min(first, x + BitOperations.TrailingZeroCount(bits));
                last = x + 31 - BitOperations.LeadingZeroCount(bits);
                farV = Vector256.Max(farV, Vector256.ConditionalSelect(arm, z, Vector256<float>.Zero));
            }

            for (var l = 0; l < Vector256<float>.Count; l++) far = MathF.Max(far, farV[l]);
        }

        for (; x < row.Length; x++)
        {
            if (!(row[x] < float.PositiveInfinity)) continue;
            first = Math.Min(first, x);
            last = x;
            far = MathF.Max(far, row[x]);
        }

        return last >= 0;
    }

    /// 1 where the arm is at least InFront nearer than the body, else 0.
    /// 64 cells at a time with AVX-512 (four compares narrowed to bytes),
    /// 32 with AVX2.
    private static void InFrontOf(ReadOnlySpan<float> arm, ReadOnlySpan<float> body, Span<byte> into)
    {
        var x = 0;
        var n = into.Length;

        if (Vector512.IsHardwareAccelerated)
        {
            var off = Vector512.Create(InFront);
            var one = Vector512.Create((byte)1);
            for (; x + 64 <= n; x += 64)
            {
                var lo = Vector512.Narrow(Less512(arm, body, off, x), Less512(arm, body, off, x + 16));
                var hi = Vector512.Narrow(Less512(arm, body, off, x + 32), Less512(arm, body, off, x + 48));
                (Vector512.Narrow(lo, hi).AsByte() & one).CopyTo(into.Slice(x));
            }
        }

        if (Vector256.IsHardwareAccelerated)
        {
            var off = Vector256.Create(InFront);
            var one = Vector256.Create((byte)1);
            for (; x + 32 <= n; x += 32)
            {
                var lo = Vector256.Narrow(Less256(arm, body, off, x), Less256(arm, body, off, x + 8));
                var hi = Vector256.Narrow(Less256(arm, body, off, x + 16), Less256(arm, body, off, x + 24));
                (Vector256.Narrow(lo, hi).AsByte() & one).CopyTo(into.Slice(x));
            }
        }

        for (; x < n; x++) into[x] = arm[x] < body[x] - InFront ? (byte)1 : (byte)0;
    }

    private static Vector512<int> Less512(ReadOnlySpan<float> arm, ReadOnlySpan<float> body, Vector512<float> off, int at)
        => Vector512.LessThan(Vector512.Create(arm.Slice(at)), Vector512.Create(body.Slice(at)) - off).AsInt32();

    private static Vector256<int> Less256(ReadOnlySpan<float> arm, ReadOnlySpan<float> body, Vector256<float> off, int at)
        => Vector256.LessThan(Vector256.Create(arm.Slice(at)), Vector256.Create(body.Slice(at)) - off).AsInt32();

    /// into = a & b & c, 64 bytes at a time with AVX-512, 32 with AVX2.
    private static void And3(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, Span<byte> into)
    {
        var x = 0;
        var n = into.Length;

        if (Vector512.IsHardwareAccelerated)
            for (; x + Vector512<byte>.Count <= n; x += Vector512<byte>.Count)
                (Vector512.Create(a.Slice(x)) & Vector512.Create(b.Slice(x)) & Vector512.Create(c.Slice(x))).CopyTo(into.Slice(x));

        if (Vector256.IsHardwareAccelerated)
            for (; x + Vector256<byte>.Count <= n; x += Vector256<byte>.Count)
                (Vector256.Create(a.Slice(x)) & Vector256.Create(b.Slice(x)) & Vector256.Create(c.Slice(x))).CopyTo(into.Slice(x));

        for (; x < n; x++) into[x] = (byte)(a[x] & b[x] & c[x]);
    }

    /// Runs of cells per row, found with the vectorised IndexOf; a run with
    /// the same ends as one in the row above extends that rectangle down
    /// instead of starting another.
    private void BuildRects()
    {
        var on = MemoryMarshal.AsBytes(On.AsSpan());
        above.Clear();
        for (var y = 0; y < H; y++)
        {
            row.Clear();
            var line = on.Slice(y * W, W);
            var x = 0;
            while (x < W)
            {
                var start = line.Slice(x).IndexOf((byte)1);
                if (start < 0) break;

                var x0 = x + start;
                var len = line.Slice(x0).IndexOf((byte)0);
                x = len < 0 ? W : x0 + len;

                var bottom = Origin.Y + (y + 1) * Cell;
                if (above.TryGetValue((x0, x), out var k))
                {
                    Rects[k] = Rects[k] with { Max = new Vector2(Rects[k].Max.X, bottom) };
                }
                else
                {
                    k = Rects.Count;
                    Rects.Add(new Blob(Origin + new Vector2(x0 * Cell, y * Cell),
                                       new Vector2(Origin.X + x * Cell, bottom), 0f));
                }

                row[(x0, x)] = k;
            }

            above.Clear();
            foreach (var (key, k) in row) above[key] = k;
        }
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
}
