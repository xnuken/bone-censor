using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class SurfaceProbeTests
{
    private static SurfaceProbe.Tally Rays(int skin, int cloth, int unknown, int miss)
        => new() { Skin = skin, Cloth = cloth, Unknown = unknown, Miss = miss };

    [Fact]
    public void MissesDontCountAgainstCloth()
    {
        // Between the legs: a third of the rays meet nothing.
        Assert.True(SurfaceProbe.Clothed(Rays(0, 17, 0, 8), 3));
        Assert.Equal(0, SurfaceProbe.SkinPercent(Rays(0, 17, 0, 8)));
    }

    [Fact]
    public void TooFewHitsIsUnknown()
    {
        Assert.False(SurfaceProbe.Clothed(Rays(0, 12, 0, 13), 3));
        Assert.Equal(-1, SurfaceProbe.SkinPercent(Rays(0, 12, 0, 13)));
        Assert.Equal(-1, SurfaceProbe.SkinPercent(Rays(0, 0, 0, 25)));
    }

    [Fact]
    public void SkinPastToleranceIsntClothed()
    {
        Assert.True(SurfaceProbe.Clothed(Rays(3, 22, 0, 0), 3));
        Assert.False(SurfaceProbe.Clothed(Rays(4, 21, 0, 0), 3));
        Assert.False(SurfaceProbe.Clothed(Rays(0, 24, 1, 0), 3));
    }

    [Theory]
    [InlineData(0, 25, 0, 0, 0)]
    [InlineData(25, 0, 0, 0, 100)]
    [InlineData(1, 24, 0, 0, 4)]
    [InlineData(1, 19, 0, 5, 5)]
    [InlineData(5, 14, 1, 5, 30)]
    [InlineData(1, 2, 0, 0, 34)]    // rounded up, towards censoring
    public void SkinPercentOfWhatMetTheBody(int skin, int cloth, int unknown, int miss, int expected)
        => Assert.Equal(expected, SurfaceProbe.SkinPercent(Rays(skin, cloth, unknown, miss)));

    [Fact]
    public void ClothInFrontOfSkinHidesIt()
    {
        // Skin with a sheet of cloth 1 cm in front, facing +Z.
        var tris = new List<SurfaceProbe.Tri>();
        Quad(tris, 0f, SurfaceProbe.Kind.Skin);
        Quad(tris, 0.01f, SurfaceProbe.Kind.Cloth);

        var t = SurfaceProbe.Cast(tris, Vector3.Zero, Vector3.UnitZ, 0.07f);
        Assert.Equal(25, t.Cloth);
        Assert.Equal(0, SurfaceProbe.SkinPercent(t));

        tris.Clear();
        Quad(tris, 0f, SurfaceProbe.Kind.Skin);
        Assert.Equal(100, SurfaceProbe.SkinPercent(SurfaceProbe.Cast(tris, Vector3.Zero, Vector3.UnitZ, 0.07f)));
    }

    private static void Quad(List<SurfaceProbe.Tri> tris, float z, SurfaceProbe.Kind kind)
    {
        var a = new Vector3(-1f, -1f, z);
        var b = new Vector3(1f, -1f, z);
        var c = new Vector3(1f, 1f, z);
        var d = new Vector3(-1f, 1f, z);
        tris.Add(new SurfaceProbe.Tri(a, b, c, kind));
        tris.Add(new SurfaceProbe.Tri(a, c, d, kind));
    }
}
