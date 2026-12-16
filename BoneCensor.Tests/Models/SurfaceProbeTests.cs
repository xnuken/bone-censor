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
        var tris = new List<(Vector3, Vector3, Vector3, SurfaceProbe.Kind)>();
        Quad(tris, 0f, SurfaceProbe.Kind.Skin);
        Quad(tris, 0.01f, SurfaceProbe.Kind.Cloth);

        var t = SurfaceProbe.Cast(tris, Vector3.Zero, Vector3.UnitZ, 0.07f);
        Assert.Equal(25, t.Cloth);
        Assert.Equal(0, SurfaceProbe.SkinPercent(t));

        tris.Clear();
        Quad(tris, 0f, SurfaceProbe.Kind.Skin);
        Assert.Equal(100, SurfaceProbe.SkinPercent(SurfaceProbe.Cast(tris, Vector3.Zero, Vector3.UnitZ, 0.07f)));
    }

    [Fact]
    public void FineMeshHasNoGapsBetweenTriangles()
    {
        // 1 cm skin tiles: rays landing on shared edges must still hit.
        var tris = new List<(Vector3, Vector3, Vector3, SurfaceProbe.Kind)>();
        for (var x = -20; x < 20; x++)
        for (var y = -20; y < 20; y++)
        {
            var a = new Vector3(x * 0.01f, y * 0.01f, 0f);
            var b = a + new Vector3(0.01f, 0f, 0f);
            var c = a + new Vector3(0.01f, 0.01f, 0f);
            var d = a + new Vector3(0f, 0.01f, 0f);
            tris.Add((a, b, c, SurfaceProbe.Kind.Skin));
            tris.Add((a, c, d, SurfaceProbe.Kind.Skin));
        }

        Assert.Equal(25, SurfaceProbe.Cast(tris, Vector3.Zero, Vector3.UnitZ, 0.05f).Skin);
    }

    [Fact]
    public void ShadowTestMatchesTestingEveryRay()
    {
        var rng = new System.Random(7);
        float R() => (float)(rng.NextDouble() * 0.4 - 0.2);
        for (var round = 0; round < 50; round++)
        {
            var tris = new List<(Vector3, Vector3, Vector3, SurfaceProbe.Kind)>();
            for (var t = 0; t < 200; t++)
            {
                var a = new Vector3(R(), R(), R());
                tris.Add((a, a + new Vector3(R(), R(), R()) * 0.3f, a + new Vector3(R(), R(), R()) * 0.3f,
                          (SurfaceProbe.Kind)(t % 3)));
            }

            var normal = Vector3.Normalize(new Vector3(R(), R(), R()));
            var fast = SurfaceProbe.Cast(tris, Vector3.Zero, normal, 0.08f);
            var slow = BruteForce(tris, Vector3.Zero, normal, 0.08f);
            Assert.Equal(slow, (fast.Skin, fast.Cloth, fast.Unknown, fast.Miss));
        }
    }

    // The same rays as SurfaceProbe.Caster, each tested against every triangle.
    private static (int, int, int, int) BruteForce(List<(Vector3 A, Vector3 B, Vector3 C, SurfaceProbe.Kind K)> tris,
                                                   Vector3 centre, Vector3 n, float radius)
    {
        var up = System.MathF.Abs(n.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
        var t1 = Vector3.Normalize(Vector3.Cross(n, up));
        var t2 = Vector3.Cross(n, t1);
        var ring = radius * 0.4f;
        Vector3[] samples = [centre, centre + t1 * ring, centre - t1 * ring, centre + t2 * ring, centre - t2 * ring];
        Vector3[] dirs = [n, Vector3.Normalize(n + t1 * 0.7f), Vector3.Normalize(n - t1 * 0.7f),
                          Vector3.Normalize(n + t2 * 0.7f), Vector3.Normalize(n - t2 * 0.7f)];
        int skin = 0, cloth = 0, unknown = 0, miss = 0;
        foreach (var s in samples)
        foreach (var d in dirs)
        {
            var o = s + d * 0.25f;
            var dir = -d;
            var best = float.MaxValue;
            SurfaceProbe.Kind? kind = null;
            foreach (var t in tris)
            {
                var e1 = t.B - t.A;
                var e2 = t.C - t.A;
                var p = Vector3.Cross(dir, e2);
                var det = Vector3.Dot(e1, p);
                if (System.MathF.Abs(det) < 1e-9f) continue;
                var inv = 1f / det;
                var sv = o - t.A;
                var u = Vector3.Dot(sv, p) * inv;
                if (u is < 0f or > 1f) continue;
                var q = Vector3.Cross(sv, e1);
                var v = Vector3.Dot(dir, q) * inv;
                if (v < 0f || u + v > 1f) continue;
                var dist = Vector3.Dot(e2, q) * inv;
                if (dist <= 1e-5f || dist >= best) continue;
                best = dist;
                kind = t.K;
            }

            switch (kind)
            {
                case null: miss++; break;
                case SurfaceProbe.Kind.Skin: skin++; break;
                case SurfaceProbe.Kind.Cloth: cloth++; break;
                default: unknown++; break;
            }
        }

        return (skin, cloth, unknown, miss);
    }

    private static void Quad(List<(Vector3, Vector3, Vector3, SurfaceProbe.Kind)> tris, float z, SurfaceProbe.Kind kind)
    {
        var a = new Vector3(-1f, -1f, z);
        var b = new Vector3(1f, -1f, z);
        var c = new Vector3(1f, 1f, z);
        var d = new Vector3(-1f, 1f, z);
        tris.Add((a, b, c, kind));
        tris.Add((a, c, d, kind));
    }
}
