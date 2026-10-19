using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class SurfaceMathTests
{
    private static readonly Vector3 A = new(0, 0, 0);
    private static readonly Vector3 B = new(1, 0, 0);
    private static readonly Vector3 C = new(0, 1, 0);

    [Fact]
    public void UvBaryFindsPointsInside()
    {
        Assert.True(SurfaceMath.UvBary(new Vector2(0.25f, 0.25f), Vector2.Zero, Vector2.UnitX, Vector2.UnitY, out var bary));
        AssertBary(new Vector3(0.5f, 0.25f, 0.25f), bary);
    }

    [Fact]
    public void UvBaryRejectsPointsOutsideAndFlatTriangles()
    {
        Assert.False(SurfaceMath.UvBary(new Vector2(0.8f, 0.8f), Vector2.Zero, Vector2.UnitX, Vector2.UnitY, out _));
        Assert.False(SurfaceMath.UvBary(new Vector2(0.5f, 0f), Vector2.Zero, Vector2.UnitX, new Vector2(2f, 0f), out _));
    }

    [Fact]
    public void ClosestInsideIsTheProjection()
    {
        var bary = SurfaceMath.Closest(new Vector3(0.2f, 0.3f, 5f), A, B, C);
        AssertBary(new Vector3(0.5f, 0.2f, 0.3f), bary);
    }

    [Fact]
    public void ClosestOutsideLandsOnTheNearestCornerOrEdge()
    {
        AssertBary(new Vector3(1, 0, 0), SurfaceMath.Closest(new Vector3(-1f, -1f, 0f), A, B, C));
        AssertBary(new Vector3(0, 1, 0), SurfaceMath.Closest(new Vector3(3f, -0.5f, 0f), A, B, C));
        AssertBary(new Vector3(0.5f, 0.5f, 0f), SurfaceMath.Closest(new Vector3(0.5f, -2f, 1f), A, B, C));
        AssertBary(new Vector3(0f, 0.5f, 0.5f), SurfaceMath.Closest(new Vector3(1f, 1f, 0f), A, B, C));
    }

    [Fact]
    public void ClosestOfADegenerateTriangleIsStillOnIt()
    {
        var bary = SurfaceMath.Closest(new Vector3(0.5f, 1f, 0f), A, B, B);
        var p = A * bary.X + B * bary.Y + B * bary.Z;
        Assert.Equal(0.5f, p.X, 3);
        Assert.Equal(0f, p.Y, 3);
    }

    private static void AssertBary(Vector3 want, Vector3 got)
    {
        Assert.Equal(want.X, got.X, 3);
        Assert.Equal(want.Y, got.Y, 3);
        Assert.Equal(want.Z, got.Z, 3);
    }
}
