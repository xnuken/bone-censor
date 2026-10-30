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
    private static List<ScreenTri> Rect(float x0, float y0, float x1, float y1, float z) => new()
    {
        new(new(x0, y0), new(x1, y0), new(x1, y1), z, z, z),
        new(new(x0, y0), new(x1, y1), new(x0, y1), z, z, z),
    };

    private static readonly List<ScreenTri> None = new();

    // A torso filling the area at 2 m, and an arm strip down its middle.
    private static List<ScreenTri> Body => Rect(50, 50, 350, 350, 2f);
    private static List<ScreenTri> Arm(float z) => Rect(170, 0, 230, 400, z);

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
        var body = new List<ScreenTri>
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
        var arms = new List<ScreenTri>();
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
