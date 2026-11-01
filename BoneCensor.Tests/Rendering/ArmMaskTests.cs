using System;
using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class ArmMaskTests
{
    private static readonly Vector2 ViewMin = Vector2.Zero;
    private static readonly Vector2 ViewMax = new(1920f, 1080f);
    private static readonly Vector2 Lo = new(100f, 100f);
    private static readonly Vector2 Hi = new(300f, 300f);

    /// A screen rectangle as two triangles, all at one depth.
    private static ScreenTris Rect(float x0, float y0, float x1, float y1, float z) => new()
    {
        new(new(x0, y0), new(x1, y0), new(x1, y1), z, z, z),
        new(new(x0, y0), new(x1, y1), new(x0, y1), z, z, z),
    };

    private static readonly ScreenTris None = new();

    // A torso filling the area at 2 m, and an arm strip down its middle.
    private static ScreenTris Body => Rect(50, 50, 350, 350, 2f);
    private static ScreenTris Arm(float z) => Rect(170, 0, 230, 400, z);

    [Fact]
    public void AnArmInFrontShowsButNotItsEdge()
    {
        var m = new ArmMask();
        Assert.True(m.Build(Lo, Hi, Arm(1.5f), Body, ViewMin, ViewMax));

        Assert.True(m.Covers(new Vector2(200, 200)));
        Assert.False(m.Covers(new Vector2(140, 200)));        // torso
        Assert.False(m.Covers(new Vector2(260, 200)));
        Assert.False(m.Covers(new Vector2(171, 200)));        // the arm's edge stays censored
        Assert.False(m.Covers(new Vector2(229, 200)));
    }

    [Fact]
    public void AnArmBehindOrRestingOnTheBodyDoesNotShow()
    {
        var m = new ArmMask();
        Assert.False(m.Build(Lo, Hi, Arm(2.5f), Body, ViewMin, ViewMax));
        Assert.False(m.Build(Lo, Hi, Arm(1.995f), Body, ViewMin, ViewMax));
        Assert.Empty(m.Rects);
    }

    [Fact]
    public void AnArmOverNothingElseOfTheirsShowsUpToTheAreasEdge()
    {
        var m = new ArmMask();
        Assert.True(m.Build(Lo, Hi, Arm(1.5f), None, ViewMin, ViewMax));

        // The area's own edge doesn't hold the arm back.
        Assert.True(m.Covers(new Vector2(200, 101)));
        Assert.True(m.Covers(new Vector2(200, 299)));
        Assert.False(m.Covers(new Vector2(200, 320)));        // outside the area
    }

    [Fact]
    public void DepthAlongASlopedTriangleDecidesWhatIsInFront()
    {
        // The body sloping from 1 m at the left to 3 m at the right, with an
        // arm at 2 m over all of it: in front of the right half only.
        var body = new ScreenTris
        {
            new(new(100, 100), new(300, 100), new(300, 300), 1f, 3f, 3f),
            new(new(100, 100), new(300, 300), new(100, 300), 1f, 3f, 1f),
        };
        var m = new ArmMask();
        Assert.True(m.Build(Lo, Hi, Rect(0, 0, 1920, 1080, 2f), body, ViewMin, ViewMax));

        Assert.False(m.Covers(new Vector2(120, 200)));
        Assert.True(m.Covers(new Vector2(280, 200)));
    }

    [Fact]
    public void FailsWithNoArmOrNoAreaInTheView()
    {
        var m = new ArmMask();
        Assert.False(m.Build(Lo, Hi, None, Body, ViewMin, ViewMax));
        Assert.False(m.Build(Lo, Hi, Rect(500, 500, 600, 600, 1f), Body, ViewMin, ViewMax));
        Assert.False(m.Build(new(-500, -500), new(-100, -100), Arm(1.5f), None, ViewMin, ViewMax));
    }

    [Fact]
    public void ClampsToTheViewAndKeepsTheGridSmall()
    {
        var m = new ArmMask();
        Assert.True(m.Build(new(-5000, -5000), new(5000, 5000), Rect(-5000, -5000, 5000, 5000, 1f), None,
                            ViewMin, ViewMax));

        Assert.True(m.W * m.H <= ArmMask.MaxCells + m.W + m.H + 1);
        foreach (var r in m.Rects)
        {
            Assert.True(r.Min.X >= ViewMin.X - 1e-3f && r.Min.Y >= ViewMin.Y - 1e-3f);
            Assert.True(r.Max.X <= ViewMax.X + m.Cell && r.Max.Y <= ViewMax.Y + m.Cell);
        }
    }

    [Fact]
    public void RectanglesCoverExactlyTheShownCellsWithoutOverlapping()
    {
        var arms = new ScreenTris();
        arms.AddRange(Rect(150, 0, 190, 400, 1f));
        arms.AddRange(Rect(0, 220, 400, 260, 1f));
        var m = new ArmMask();
        Assert.True(m.Build(Lo, Hi, arms, Body, ViewMin, ViewMax));

        var on = 0;
        foreach (var c in m.On) if (c) on++;

        var area = 0f;
        foreach (var r in m.Rects)
        {
            Assert.Equal(0f, r.Rounding);
            area += (r.Max.X - r.Min.X) * (r.Max.Y - r.Min.Y);
        }

        Assert.Equal(on * m.Cell * m.Cell, area, 1f);

        for (var y = 0; y < m.H; y++)
        for (var x = 0; x < m.W; x++)
        {
            var p = m.Origin + new Vector2((x + 0.5f) * m.Cell, (y + 0.5f) * m.Cell);
            var hits = 0;
            foreach (var r in m.Rects)
                if (p.X > r.Min.X && p.X < r.Max.X && p.Y > r.Min.Y && p.Y < r.Max.Y) hits++;
            Assert.Equal(m.On[y * m.W + x] ? 1 : 0, hits);
        }

        // Runs with the same ends down the rows are one rectangle.
        Assert.True(m.Rects.Count < m.H);
    }

    /// Hundreds of random triangles, so the 16- and 8-at-a-time checks run,
    /// against every cell tested against every triangle directly. Run with
    /// DOTNET_PreferredVectorBitWidth=256 or =128 to check the narrower
    /// paths alone.
    [Theory]
    [InlineData(500f, 2f, 62f, 700, 900)]      // a mix
    [InlineData(60f, 1f, 6f, 4000, 5000)]      // dense: mostly one cell middle each, or none
    [InlineData(500f, 60f, 200f, 60, 80)]      // big: rows of 16 cells and more
    public void ManyTrianglesGiveTheSameMaskAsCheckingEveryCell(float span, float minSize, float maxSize, int armCount,
                                                                int bodyCount)
    {
        var rnd = new Random(3);
        ScreenTris RandomTris(int n, float z0, float z1)
        {
            var t = new ScreenTris();
            for (var i = 0; i < n; i++)
            {
                var c = new Vector2(rnd.NextSingle() * span, rnd.NextSingle() * span);
                var s = minSize + rnd.NextSingle() * (maxSize - minSize);
                Vector2 P() => c + new Vector2(rnd.NextSingle() - 0.5f, rnd.NextSingle() - 0.5f) * s;
                float Z() => z0 + rnd.NextSingle() * (z1 - z0);
                t.Add(new ScreenTri(P(), P(), P(), Z(), Z(), Z()));
            }
            return t;
        }

        var arms = RandomTris(armCount, 1.0f, 1.6f);
        var body = RandomTris(bodyCount, 1.2f, 2.2f);
        var m = new ArmMask();
        Assert.True(m.Build(new Vector2(span * 0.1f), new Vector2(span * 0.9f), arms, body, ViewMin, ViewMax));

        // Nearest depth at each cell middle, from every triangle.
        float Nearest(ScreenTris tris, Vector2 p)
        {
            var best = float.PositiveInfinity;
            foreach (var t in tris)
            {
                var area = Cross(t.B - t.A, t.C - t.A);
                if (MathF.Abs(area) < 1e-6f) continue;
                var wa = Cross(t.B - p, t.C - p) / area;
                var wb = Cross(t.C - p, t.A - p) / area;
                var wc = 1f - wa - wb;
                if (wa < 0f || wb < 0f || wc < 0f) continue;
                best = MathF.Min(best, 1f / (wa / t.Za + wb / t.Zb + wc / t.Zc));
            }
            return best;
        }

        var shows = new bool[m.W * m.H];
        for (var y = 0; y < m.H; y++)
        for (var x = 0; x < m.W; x++)
        {
            var p = m.Origin + new Vector2((x + 0.5f) * m.Cell, (y + 0.5f) * m.Cell);
            var a = Nearest(arms, p);
            shows[y * m.W + x] = float.IsFinite(a) && a < Nearest(body, p) - ArmMask.InFront;
        }

        var mismatches = 0;
        for (var y = 0; y < m.H; y++)
        for (var x = 0; x < m.W; x++)
        {
            var on = shows[y * m.W + x];
            for (var dy = -1; dy <= 1 && on; dy++)
            for (var dx = -1; dx <= 1 && on; dx++)
            {
                var xx = x + dx;
                var yy = y + dy;
                on = xx < 0 || xx >= m.W || yy < 0 || yy >= m.H || shows[yy * m.W + xx];
            }

            if (on != m.On[y * m.W + x]) mismatches++;
        }

        // Rounding can flip a cell whose middle sits exactly on an edge.
        Assert.True(mismatches <= m.W * m.H / 1000, $"{mismatches} of {m.W * m.H} cells differ");
        Assert.Contains(true, m.On);
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    [Fact]
    public void ArmsOfSeveralCharactersAllShow()
    {
        // Two people's arms, at different depths, both in front of the body.
        var m = new ArmMask();
        Assert.True(m.FindArms(Lo, Hi, new[] { Rect(120, 0, 160, 400, 1.5f), Rect(240, 0, 280, 400, 1.8f) },
                               ViewMin, ViewMax));
        Assert.True(m.Finish(new[] { Body }));

        Assert.True(m.Covers(new Vector2(140, 200)));
        Assert.True(m.Covers(new Vector2(260, 200)));
        Assert.False(m.Covers(new Vector2(200, 200)));
    }

    [Fact]
    public void WhatIsNearAnyRegionCanHideAnArm()
    {
        // Another region's body, at 1.2 m, is in front of the arm's right
        // half; this region's at 2 m is behind all of it.
        var m = new ArmMask();
        Assert.True(m.FindArms(Lo, Hi, new[] { Rect(150, 0, 250, 400, 1.5f) }, ViewMin, ViewMax));
        Assert.True(m.Finish(new[] { Body, Rect(200, 0, 400, 400, 1.2f) }));

        Assert.True(m.Covers(new Vector2(170, 200)));
        Assert.False(m.Covers(new Vector2(230, 200)));

        // And with nothing near at all, the whole arm shows.
        Assert.True(m.FindArms(Lo, Hi, new[] { Rect(150, 0, 250, 400, 1.5f) }, ViewMin, ViewMax));
        Assert.True(m.Finish(Array.Empty<ScreenTris>()));
        Assert.True(m.Covers(new Vector2(230, 200)));
    }

    [Fact]
    public void ArmBonesAreArmsHandsAndFingersOnly()
    {
        foreach (var b in new[] { "j_ude_a_l", "j_ude_b_r", "j_te_l", "j_oya_a_r", "j_hito_b_l", "j_naka_a_r",
                                  "j_kusu_b_l", "j_ko_a_r", "n_hkata_l", "n_hhiji_r", "n_hte_l" })
            Assert.True(MeshCover.IsArmBone(b), b);

        foreach (var b in new[] { "j_sako_l", "j_mune_l", "j_kosi", "j_kubi", "j_asi_a_l", "j_sebo_c", "iv_ochinko_a" })
            Assert.False(MeshCover.IsArmBone(b), b);
    }
}
