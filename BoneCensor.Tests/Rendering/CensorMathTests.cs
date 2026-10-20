using System;
using System.Collections.Generic;
using System.Numerics;
using Xunit;
using static BoneCensor.CensorMath;

namespace BoneCensor.Tests;

public class CensorMathTests
{
    [Fact]
    public void RandIsDeterministicAndInRange()
    {
        for (var i = 0; i < 1000; i++)
        {
            var a = Rand(i, i * 7L, 3);
            Assert.Equal(a, Rand(i, i * 7L, 3));
            Assert.InRange(a, 0f, 0.99999994f);
        }

        Assert.NotEqual(Rand(1, 0, 0), Rand(2, 0, 0));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(40)]
    public void ShuffledShowsEveryOptionOncePerRoundAndNeverRepeatsBackToBack(int n)
    {
        for (var seed = 0; seed < 25; seed++)
        {
            var prev = -1;
            for (var round = 0; round < 12; round++)
            {
                var seen = new HashSet<int>();
                for (var pos = 0; pos < n; pos++)
                {
                    var pick = Shuffled(seed, round * (long)n + pos, n);
                    Assert.InRange(pick, 0, n - 1);
                    Assert.True(seen.Add(pick), $"option {pick} twice in round {round}");
                    Assert.NotEqual(prev, pick);
                    prev = pick;
                }
            }
        }
    }

    [Fact]
    public void ClipHalfCutsASquareInHalf()
    {
        var square = new[] { new Vector2(0, 0), new Vector2(10, 0), new Vector2(10, 10), new Vector2(0, 10) };
        var dst = new Vector2[16];

        var m = ClipHalf(square, 4, dst, Vector2.UnitX, 4f);

        Assert.Equal(4, m);
        Assert.Equal(60f, Area(dst, m), 3);
        for (var i = 0; i < m; i++) Assert.True(dst[i].X >= 4f - 1e-4f);
    }

    [Fact]
    public void ClipHalfKeepsAllOrNothing()
    {
        var square = new[] { new Vector2(0, 0), new Vector2(10, 0), new Vector2(10, 10), new Vector2(0, 10) };
        var dst = new Vector2[16];

        Assert.Equal(4, ClipHalf(square, 4, dst, Vector2.UnitX, -5f));
        Assert.True(ClipHalf(square, 4, dst, Vector2.UnitX, 15f) < 3);
    }

    [Fact]
    public void ArcsAlwaysGivesShapeMaxPointsOnTheOutline()
    {
        var pts = new Vector2[ShapeMax];
        Assert.Equal(ShapeMax, Arcs(pts, Vector2.Zero, new Vector2(20, 10), 5f));
        Assert.Equal(ShapeMax, Arcs(pts, Vector2.Zero, new Vector2(20, 10), 0f));

        var circle = new Blob(new Vector2(-10), new Vector2(10), 10f);
        Arcs(pts, circle.Min, circle.Max, 10f);
        foreach (var p in pts) Assert.Equal(10f, p.Length(), 3);
    }

    [Fact]
    public void EdgeAlphaFadesFromTheEdgeInwards()
    {
        var b = new Blob(new Vector2(-50), new Vector2(50), 0f);

        Assert.Equal(1f, EdgeAlpha(b, 0f, 20f, Vector2.Zero));
        Assert.Equal(1f, EdgeAlpha(b, 0f, 20f, new Vector2(29f, 0f)), 3);
        Assert.Equal(0.5f, EdgeAlpha(b, 0f, 20f, new Vector2(40f, 0f)), 3);
        Assert.Equal(0f, EdgeAlpha(b, 0f, 20f, new Vector2(50f, 0f)), 3);
        Assert.Equal(0f, EdgeAlpha(b, 0f, 20f, new Vector2(70f, 0f)));
    }

    [Fact]
    public void EdgeAlphaWithoutFeatherIsInsideOrOut()
    {
        var circle = new Blob(new Vector2(-10), new Vector2(10), 10f);

        Assert.Equal(1f, EdgeAlpha(circle, 10f, 0f, new Vector2(6f, 6f)));
        // Inside the square, outside the circle.
        Assert.Equal(0f, EdgeAlpha(circle, 10f, 0f, new Vector2(9f, 9f)));
    }

    [Fact]
    public void InsideRoundedMatchesTheCorners()
    {
        var b = new Blob(new Vector2(0), new Vector2(20), 5f);

        Assert.True(InsideRounded(new Vector2(10, 10), b, 5f));
        Assert.True(InsideRounded(new Vector2(0, 10), b, 5f));
        Assert.False(InsideRounded(new Vector2(0.5f, 0.5f), b, 5f));
        Assert.True(InsideRounded(new Vector2(0.5f, 0.5f), b, 0f));
    }

    [Fact]
    public void FadedScalesOnlyAlpha()
    {
        Assert.Equal(0x80112233u, Faded(0xFF112233u, 128f / 255f));
        Assert.Equal(0x00112233u, Faded(0xFF112233u, 0f));
        Assert.Equal(0xFF112233u, Faded(0xFF112233u, 2f));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1.5f)]
    [InlineData(2.5f)]
    [InlineData(-2.5f)]
    [InlineData(3.14f)]
    [InlineData(10f)]
    public void UprightStaysWithinAQuarterTurnAndKeepsTheLine(float a)
    {
        var u = Upright(a);
        Assert.InRange(u, -MathF.PI / 2f - 1e-4f, MathF.PI / 2f + 1e-4f);

        // Same line, maybe flipped half a turn.
        var d = MathF.IEEERemainder(u - a, MathF.PI);
        Assert.Equal(0f, d, 3);
    }

    [Fact]
    public void ModIsNeverNegative()
    {
        Assert.Equal(2, Mod(-1, 3));
        Assert.Equal(0, Mod(-3, 3));
        Assert.Equal(1, Mod(4, 3));
    }

    private static float Area(Vector2[] p, int n)
    {
        var a = 0f;
        for (var i = 0; i < n; i++)
        {
            var q = p[(i + 1) % n];
            a += p[i].X * q.Y - q.X * p[i].Y;
        }

        return MathF.Abs(a) * 0.5f;
    }
}
