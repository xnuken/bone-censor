using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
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
    /// Cells per area, beyond which cells grow instead.
    public const int MaxCells = 16384;

    /// Smallest cell, in pixels.
    public const float MinCell = 2f;

    /// How much nearer the camera than the rest of the body (metres) an arm
    /// has to be to show, so an arm resting on the body still counts as
    /// touching it and stays censored there.
    public const float InFront = 0.01f;

    public Vector2 Origin;
    public float Cell;
    public int W, H;

    /// The cells to paint back, W * H, row by row.
    public bool[] On = Array.Empty<bool>();

    /// What to paint back: rectangles with no rounding, not overlapping.
    public readonly List<Blob> Rects = new();

    private float[] arm = Array.Empty<float>();
    private float[] body = Array.Empty<float>();
    private bool[] shows = Array.Empty<bool>();

    // The cells the arm covers and its farthest depth, from FindArms. The
    // rest of the body only matters there, and only nearer than that.
    private int ax0, ay0, ax1, ay1;
    private float armFar;
    private readonly Dictionary<(int X0, int X1), int> above = new();
    private readonly Dictionary<(int X0, int X1), int> row = new();

    /// Starts the mask over [lo, hi], clamped to the view, with the arms.
    /// False when no arm lands there; then there's nothing to paint back.
    public bool FindArms(Vector2 lo, Vector2 hi, ScreenTris arms, Vector2 viewMin, Vector2 viewMax)
    {
        Rects.Clear();
        W = H = 0;

        lo = Vector2.Max(lo, viewMin);
        hi = Vector2.Min(hi, viewMax);
        if (!(hi.X - lo.X >= 1f && hi.Y - lo.Y >= 1f) || arms.Count == 0) return false;     // also NaN

        var size = hi - lo;
        Cell = MathF.Max(MinCell, MathF.Sqrt(size.X * size.Y / MaxCells));
        W = Math.Max((int)MathF.Ceiling(size.X / Cell), 1);
        H = Math.Max((int)MathF.Ceiling(size.Y / Cell), 1);
        Origin = lo;

        var n = W * H;
        if (arm.Length < n)
        {
            arm = new float[n];
            body = new float[n];
            shows = new bool[n];
        }

        if (On.Length != n) On = new bool[n];

        Array.Fill(arm, float.PositiveInfinity, 0, n);
        RasterAll(arms, arm, 0, 0, W - 1, H - 1, float.PositiveInfinity);

        ax0 = ay0 = int.MaxValue;
        ax1 = ay1 = -1;
        armFar = 0f;
        for (var y = 0; y < H; y++)
        for (var x = 0; x < W; x++)
        {
            var z = arm[y * W + x];
            if (!float.IsFinite(z)) continue;
            ax0 = Math.Min(ax0, x); ax1 = Math.Max(ax1, x);
            ay0 = Math.Min(ay0, y); ay1 = Math.Max(ay1, y);
            armFar = MathF.Max(armFar, z);
        }

        return ax1 >= 0;
    }

    /// Finishes the mask with the rest of the body, after FindArms found an
    /// arm. False when none of it shows.
    public bool Finish(ScreenTris rest)
    {
        Rects.Clear();
        if (ax1 < 0 || W == 0) return false;

        var n = W * H;
        Array.Fill(body, float.PositiveInfinity, 0, n);

        // Anything at least InFront behind the arm's farthest point can't
        // be in front of it anywhere.
        RasterAll(rest, body, ax0, ay0, ax1, ay1, armFar + InFront);

        for (var i = 0; i < n; i++)
            shows[i] = float.IsFinite(arm[i]) && arm[i] < body[i] - InFront;

        // Shrunk by a cell. Outside the grid nothing was censored, so it
        // doesn't hold an arm's edge back.
        for (var y = 0; y < H; y++)
        for (var x = 0; x < W; x++)
        {
            var on = shows[y * W + x];
            for (var dy = -1; dy <= 1 && on; dy++)
            for (var dx = -1; dx <= 1 && on; dx++)
            {
                var xx = x + dx;
                var yy = y + dy;
                on = xx < 0 || xx >= W || yy < 0 || yy >= H || shows[yy * W + xx];
            }

            On[y * W + x] = on;
        }

        BuildRects();
        return Rects.Count > 0;
    }

    /// Both steps at once.
    public bool Build(Vector2 lo, Vector2 hi, ScreenTris arms, ScreenTris rest, Vector2 viewMin, Vector2 viewMax)
        => FindArms(lo, hi, arms, viewMin, viewMax) && Finish(rest);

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
    /// 16 or 8 triangles at a time are checked for that first, where the CPU
    /// can, and only the rest are drawn one by one.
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

            for (; i + Vector512<float>.Count <= tris.Count; i += Vector512<float>.Count)
            {
                var ax = Vector512.Create(tris.Ax.AsSpan(i)); var bx = Vector512.Create(tris.Bx.AsSpan(i));
                var cx = Vector512.Create(tris.Cx.AsSpan(i));
                var ay = Vector512.Create(tris.Ay.AsSpan(i)); var by = Vector512.Create(tris.By.AsSpan(i));
                var cy = Vector512.Create(tris.Cy.AsSpan(i));

                // Cell indices whose middles the bounds reach, as in Raster.
                var x0 = Vector512.Max(Vector512.Ceiling(Vector512.FusedMultiplyAdd(Vector512.Min(ax, Vector512.Min(bx, cx)), vInv, -ox)), vx0);
                var x1 = Vector512.Min(Vector512.Floor(Vector512.FusedMultiplyAdd(Vector512.Max(ax, Vector512.Max(bx, cx)), vInv, -ox)), vx1);
                var y0 = Vector512.Max(Vector512.Ceiling(Vector512.FusedMultiplyAdd(Vector512.Min(ay, Vector512.Min(by, cy)), vInv, -oy)), vy0);
                var y1 = Vector512.Min(Vector512.Floor(Vector512.FusedMultiplyAdd(Vector512.Max(ay, Vector512.Max(by, cy)), vInv, -oy)), vy1);

                var behind = Vector512.GreaterThanOrEqual(Vector512.Create(tris.Za.AsSpan(i)), vFar) &
                             Vector512.GreaterThanOrEqual(Vector512.Create(tris.Zb.AsSpan(i)), vFar) &
                             Vector512.GreaterThanOrEqual(Vector512.Create(tris.Zc.AsSpan(i)), vFar);
                var keep = Vector512.LessThanOrEqual(x0, x1) & Vector512.LessThanOrEqual(y0, y1) & ~behind;

                for (var bits = Vector512.ExtractMostSignificantBits(keep); bits != 0; bits &= bits - 1)
                    Raster(tris, i + BitOperations.TrailingZeroCount(bits), depth, cx0, cy0, cx1, cy1, far);
            }
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            var vInv = Vector256.Create(inv);
            var ox = Vector256.Create(Origin.X * inv + 0.5f);
            var oy = Vector256.Create(Origin.Y * inv + 0.5f);
            var vx0 = Vector256.Create((float)cx0); var vx1 = Vector256.Create((float)cx1);
            var vy0 = Vector256.Create((float)cy0); var vy1 = Vector256.Create((float)cy1);
            var vFar = Vector256.Create(far);

            for (; i + Vector256<float>.Count <= tris.Count; i += Vector256<float>.Count)
            {
                var ax = Vector256.Create(tris.Ax.AsSpan(i)); var bx = Vector256.Create(tris.Bx.AsSpan(i));
                var cx = Vector256.Create(tris.Cx.AsSpan(i));
                var ay = Vector256.Create(tris.Ay.AsSpan(i)); var by = Vector256.Create(tris.By.AsSpan(i));
                var cy = Vector256.Create(tris.Cy.AsSpan(i));

                var x0 = Vector256.Max(Vector256.Ceiling(Vector256.FusedMultiplyAdd(Vector256.Min(ax, Vector256.Min(bx, cx)), vInv, -ox)), vx0);
                var x1 = Vector256.Min(Vector256.Floor(Vector256.FusedMultiplyAdd(Vector256.Max(ax, Vector256.Max(bx, cx)), vInv, -ox)), vx1);
                var y0 = Vector256.Max(Vector256.Ceiling(Vector256.FusedMultiplyAdd(Vector256.Min(ay, Vector256.Min(by, cy)), vInv, -oy)), vy0);
                var y1 = Vector256.Min(Vector256.Floor(Vector256.FusedMultiplyAdd(Vector256.Max(ay, Vector256.Max(by, cy)), vInv, -oy)), vy1);

                var behind = Vector256.GreaterThanOrEqual(Vector256.Create(tris.Za.AsSpan(i)), vFar) &
                             Vector256.GreaterThanOrEqual(Vector256.Create(tris.Zb.AsSpan(i)), vFar) &
                             Vector256.GreaterThanOrEqual(Vector256.Create(tris.Zc.AsSpan(i)), vFar);
                var keep = Vector256.LessThanOrEqual(x0, x1) & Vector256.LessThanOrEqual(y0, y1) & ~behind;

                for (var bits = Vector256.ExtractMostSignificantBits(keep); bits != 0; bits &= bits - 1)
                    Raster(tris, i + BitOperations.TrailingZeroCount(bits), depth, cx0, cy0, cx1, cy1, far);
            }
        }

        for (; i < tris.Count; i++) Raster(tris, i, depth, cx0, cy0, cx1, cy1, far);
    }

    /// The nearest depth of triangle `i` at each cell middle it covers
    /// within cells [cx0, cx1] x [cy0, cy1], kept in `depth` where nearer
    /// than what's there. A triangle wholly at or beyond `far` is skipped.
    /// Depth is interpolated as 1/z, which is what is linear across the
    /// screen.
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
        for (var x = x0; x <= x1; x++)
        {
            var p = Origin + new Vector2((x + 0.5f) * Cell, (y + 0.5f) * Cell);
            var wa = Cross(b - p, c - p) * ia;
            var wb = Cross(c - p, a - p) * ia;
            var wc = 1f - wa - wb;
            if (wa < 0f || wb < 0f || wc < 0f) continue;

            var z = 1f / (wa / za + wb / zb + wc / zc);
            var k = y * W + x;
            if (z < depth[k]) depth[k] = z;
        }
    }

    /// Runs of cells per row; a run with the same ends as one in the row
    /// above extends that rectangle down instead of starting another.
    private void BuildRects()
    {
        above.Clear();
        for (var y = 0; y < H; y++)
        {
            row.Clear();
            var x = 0;
            while (x < W)
            {
                if (!On[y * W + x]) { x++; continue; }

                var x0 = x;
                while (x < W && On[y * W + x]) x++;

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
