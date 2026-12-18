using System;
using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

[Collection("Projection")]
public class PinnedTrisTests
{
    private static BoneXf Xf(Vector3 pos, Quaternion rot) => new(pos, rot, Vector3.One, Vector3.One);

    /// A quad of two triangles sharing an edge; corners 0-1 on bone "a",
    /// 2-3 on "b", and a third triangle on a bone the skeleton lacks.
    private static MdlGeometry Quad() => new()
    {
        Positions = new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Vector3(0, 1, 0), new Vector3(5, 5, 5) },
        DominantBone = new short[] { 0, 0, 1, 1, 2 },
        BoneNames = new[] { "a", "b", "gone" },
        Triangles = new[] { 0, 1, 2, 0, 2, 3, 2, 3, 4 },
    };

    private static Dictionary<string, BoneXf> Bind() => new(StringComparer.Ordinal)
    {
        ["a"] = Xf(Vector3.Zero, Quaternion.Identity),
        ["b"] = Xf(new Vector3(0, 1, 0), Quaternion.Identity),
    };

    [Fact]
    public void SharesCornersAndSkipsTrianglesWithoutABone()
    {
        var b = new PinnedTris.Builder(Bind());
        var geo = Quad();
        Assert.True(b.Add(0, geo, 0));
        Assert.True(b.Add(0, geo, 1));
        Assert.False(b.Add(0, geo, 2));

        var t = b.Build();
        Assert.Equal(2, t.Count);
        Assert.Equal(4, t.Local.Length);

        // The same vertex in another model is another corner.
        var b2 = new PinnedTris.Builder(Bind());
        b2.Add(0, geo, 0);
        b2.Add(1, geo, 0);
        Assert.Equal(6, b2.Build().Local.Length);
    }

    [Fact]
    public void PosesEachCornerWithItsBone()
    {
        var b = new PinnedTris.Builder(Bind());
        var geo = Quad();
        b.Add(0, geo, 0);
        b.Add(0, geo, 1);
        var t = b.Build();

        // Bone b turned a quarter turn about Z and moved; bone a unchanged.
        var live = Bind();
        live["b"] = Xf(new Vector3(10, 1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f));

        var world = new Vector3[t.Local.Length];
        t.Pose(live, world);

        // Corners in the order first added: 0, 1, 2, then 3.
        AssertNear(new Vector3(0, 0, 0), world[0]);
        AssertNear(new Vector3(1, 0, 0), world[1]);
        AssertNear(new Vector3(10, 2, 0), world[2]);      // (1, 0) from b, turned to (0, 1)
        AssertNear(new Vector3(10, 1, 0), world[3]);

        live.Remove("a");
        t.Pose(live, world);
        Assert.True(float.IsNaN(world[0].X));
    }

    [Fact]
    public void MergingJoinsNearbyCornersOfOneBoneAndDropsWhatCollapses()
    {
        // Two triangles a millimetre apart, then one smaller than the merge
        // distance, all on bone "a".
        var geo = new MdlGeometry
        {
            Positions = new[]
            {
                new Vector3(0, 0, 0), new Vector3(0.1f, 0, 0), new Vector3(0, 0.1f, 0),
                new Vector3(0.001f, 0, 0), new Vector3(0.101f, 0, 0), new Vector3(0, 0.101f, 0),
                new Vector3(0.5f, 0.5f, 0), new Vector3(0.501f, 0.5f, 0), new Vector3(0.5f, 0.502f, 0),
            },
            DominantBone = new short[] { 0, 0, 0, 0, 0, 0, 0, 0, 0 },
            BoneNames = new[] { "a" },
            Triangles = new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 },
        };

        var b = new PinnedTris.Builder(Bind(), 0.01f);
        Assert.True(b.Add(0, geo, 0));
        Assert.False(b.Add(0, geo, 1));          // the same triangle once merged
        Assert.False(b.Add(0, geo, 2));          // collapsed to a point
        var t = b.Build();

        Assert.Equal(1, t.Count);

        // Each corner sits at the average of what merged into it.
        var world = new Vector3[t.Local.Length];
        t.Pose(Bind(), world);
        AssertNear(new Vector3(0.0005f, 0, 0), world[t.Index[0]]);
        AssertNear(new Vector3(0.1005f, 0, 0), world[t.Index[1]]);
    }

    [Fact]
    public void MergingKeepsDifferentBonesApart()
    {
        // Corners 0 and 3 coincide but move with different bones.
        var geo = new MdlGeometry
        {
            Positions = new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0), new Vector3(0, 0, 0) },
            DominantBone = new short[] { 0, 0, 0, 1 },
            BoneNames = new[] { "a", "b" },
            Triangles = new[] { 0, 1, 2, 3, 1, 2 },
        };

        var b = new PinnedTris.Builder(Bind(), 0.01f);
        Assert.True(b.Add(0, geo, 0));
        Assert.True(b.Add(0, geo, 1));
        Assert.Equal(4, b.Build().Local.Length);
    }

    [Fact]
    public void ProjectingMatchesPosingThenProjecting()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(0.5f, 0.5f, 3f), new Vector3(0.5f, 0.5f, 0f), Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 100f);
        Projection.SetForTests(view * proj, new Vector2(1920, 1080));

        var b = new PinnedTris.Builder(Bind());
        var geo = Quad();
        b.Add(0, geo, 0);
        b.Add(0, geo, 1);
        var t = b.Build();

        var live = Bind();
        live["b"] = Xf(new Vector3(0.2f, 1, 0.3f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f));

        var world = new Vector3[t.Local.Length];
        t.Pose(live, world);
        var sx = new float[t.Local.Length];
        var sy = new float[t.Local.Length];
        var depth = new float[t.Local.Length];
        Assert.Equal(0, t.Project(live, sx, sy, depth));

        for (var v = 0; v < world.Length; v++)
        {
            Assert.True(Projection.WorldToScreen(world[v], out var want, out var z));
            Assert.True(Vector2.Distance(want, new Vector2(sx[v], sy[v])) < 0.01f, $"corner {v}: want {want}");
            Assert.Equal(z, depth[v], 3);
        }

        // Bone b moved behind the camera: its corners don't project.
        live["b"] = Xf(new Vector3(0, 1, 10), Quaternion.Identity);
        Assert.Equal(2, t.Project(live, sx, sy, depth));
        Assert.Equal(0f, depth[2]);
    }

    /// A quad whose top corners are weighted half to "a" and half to "b"
    /// (not in BoneNames: only the heaviest bones are), the bottom ones all
    /// to "a".
    private static MdlGeometry BlendQuad()
    {
        var geo = Quad();
        geo.ByBone = new Dictionary<string, MdlGeometry.Weighted[]>(StringComparer.Ordinal)
        {
            ["a"] = new[] { new MdlGeometry.Weighted(0, 1f), new MdlGeometry.Weighted(1, 1f),
                            new MdlGeometry.Weighted(2, 0.5f), new MdlGeometry.Weighted(3, 0.5f) },
            ["b"] = new[] { new MdlGeometry.Weighted(2, 0.5f), new MdlGeometry.Weighted(3, 0.5f) },
        };
        return geo;
    }

    [Fact]
    public void BlendedCornersMoveWithEveryBoneByWeight()
    {
        var b = new PinnedTris.Builder(Bind(), blend: true);
        var geo = BlendQuad();
        b.Add(0, geo, 0);
        b.Add(0, geo, 1);
        var t = b.Build();
        Assert.True(t.Blended);

        // Bone b moved 2 m along X: corners half on it move 1 m, the rest stay.
        var live = Bind();
        live["b"] = Xf(new Vector3(2, 1, 0), Quaternion.Identity);
        var world = new Vector3[t.Local.Length];
        t.Pose(live, world);
        AssertNear(new Vector3(0, 0, 0), world[0]);
        AssertNear(new Vector3(1, 0, 0), world[1]);
        AssertNear(new Vector3(2, 1, 0), world[2]);
        AssertNear(new Vector3(1, 1, 0), world[3]);

        // Rigid, the same corners jump the whole 2 m with b.
        var rigid = new PinnedTris.Builder(Bind());
        rigid.Add(0, geo, 0);
        rigid.Add(0, geo, 1);
        var r = rigid.Build();
        r.Pose(live, world);
        AssertNear(new Vector3(3, 1, 0), world[2]);

        // Without b, half the weight is left: still placed, by a alone.
        live.Remove("b");
        t.Pose(live, world);
        AssertNear(new Vector3(1, 1, 0), world[2]);

        // Without a, the bottom corners can't be.
        live = Bind();
        live.Remove("a");
        t.Pose(live, world);
        Assert.True(float.IsNaN(world[0].X));
    }

    [Fact]
    public void BlendedProjectingMatchesPosingThenProjecting()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(0.5f, 0.5f, 3f), new Vector3(0.5f, 0.5f, 0f), Vector3.UnitY);
        Projection.SetForTests(view * Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 100f),
                               new Vector2(1920, 1080));

        var b = new PinnedTris.Builder(Bind(), blend: true);
        var geo = BlendQuad();
        b.Add(0, geo, 0);
        b.Add(0, geo, 1);
        var t = b.Build();

        var live = Bind();
        live["b"] = Xf(new Vector3(0.2f, 1, 0.3f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f));
        var world = new Vector3[t.Local.Length];
        t.Pose(live, world);
        var sx = new float[t.Local.Length];
        var sy = new float[t.Local.Length];
        var depth = new float[t.Local.Length];
        Assert.Equal(0, t.Project(live, sx, sy, depth));

        for (var v = 0; v < world.Length; v++)
        {
            Assert.True(Projection.WorldToScreen(world[v], out var want, out var z));
            Assert.True(Vector2.Distance(want, new Vector2(sx[v], sy[v])) < 0.01f, $"corner {v}: want {want}");
            Assert.Equal(z, depth[v], 3);
        }
    }

    /// What vs_mesh does with GpuBones' matrices, on the CPU: each corner
    /// mixed by weight over the bones present, matches posing it here.
    [Fact]
    public void GpuBonesPoseAsTheCpuDoes()
    {
        var b = new PinnedTris.Builder(Bind(), blend: true);
        var geo = BlendQuad();
        b.Add(0, geo, 0);
        b.Add(0, geo, 1);
        var t = b.Build();

        var live = Bind();
        live["b"] = new BoneXf(new Vector3(0.2f, 1.3f, 0.3f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f),
                               new Vector3(1.1f, 0.9f, 1.2f), Vector3.One);
        var world = new Vector3[t.Local.Length];
        t.Pose(live, world);

        var bones = new List<Vector4>();
        t.GpuBones(live, Matrix4x4.Identity, bones);
        Assert.Equal(5 * t.BoneNames.Length, bones.Count);

        for (var v = 0; v < t.Local.Length; v++)
        {
            var acc = Vector4.Zero;
            var sum = 0f;
            for (var k = 0; k < PinnedTris.Influences; k++)
            {
                var bi = t.InfBone![v * PinnedTris.Influences + k];
                if (bi < 0) continue;
                var w = t.InfWeight![v * PinnedTris.Influences + k] * bones[bi * 5 + 4].X;
                var r = bones.GetRange(bi * 5, 4);
                var m = new Matrix4x4(r[0].X, r[0].Y, r[0].Z, r[0].W, r[1].X, r[1].Y, r[1].Z, r[1].W,
                                      r[2].X, r[2].Y, r[2].Z, r[2].W, r[3].X, r[3].Y, r[3].Z, r[3].W);
                acc += w * Vector4.Transform(new Vector4(t.BindPos![v], 1f), m);
                sum += w;
            }

            acc /= sum;
            AssertNear(world[v], new Vector3(acc.X, acc.Y, acc.Z) / acc.W);
        }

        // A bone the skeleton lacks: all zeros, its "have" 0.
        live.Remove("b");
        bones.Clear();
        t.GpuBones(live, Matrix4x4.Identity, bones);
        var ib = Array.IndexOf(t.BoneNames, "b");
        Assert.Equal(0f, bones[ib * 5 + 4].X);
    }

    /// Enough corners per bone (27: 16 + 8 + 3) that the AVX-512, AVX2 and
    /// one-by-one paths all run, some of them behind the camera, against
    /// posing then projecting each corner. Run with DOTNET_PreferredVectorBitWidth=256
    /// or =128 to check the narrower paths alone.
    [Fact]
    public void ProjectingManyCornersMatchesOneAtATime()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 1, 2), new Vector3(0, 1, 0), Vector3.UnitY);
        Projection.SetForTests(view * Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 100f),
                               new Vector2(1920, 1080));

        var rnd = new Random(7);
        var bind = new Dictionary<string, BoneXf>(StringComparer.Ordinal);
        var live = new Dictionary<string, BoneXf>(StringComparer.Ordinal);
        var names = new[] { "a", "b", "c", "d" };
        foreach (var name in names)
        {
            bind[name] = Xf(new Vector3(rnd.NextSingle(), rnd.NextSingle(), rnd.NextSingle()), Quaternion.Identity);
            live[name] = new BoneXf(new Vector3(rnd.NextSingle() - 0.5f, 1f, rnd.NextSingle() * 3f - 1f),
                                    Quaternion.CreateFromYawPitchRoll(rnd.NextSingle() * 6f, rnd.NextSingle(), 0.3f),
                                    new Vector3(1f, 1.2f, 0.9f), Vector3.One);
        }
        live.Remove("d");                                   // its corners don't pose

        const int PerBone = 27;
        var n = names.Length * PerBone;
        var geo = new MdlGeometry
        {
            Positions = new Vector3[n],
            DominantBone = new short[n],
            BoneNames = names,
            Triangles = new int[n],
        };
        for (var i = 0; i < n; i++)
        {
            geo.Positions[i] = new Vector3(rnd.NextSingle(), rnd.NextSingle(), rnd.NextSingle()) * 2f - Vector3.One;
            geo.DominantBone[i] = (short)(i % names.Length);
        }

        // Triangles of one bone's corners each, so every corner is used.
        var b = new PinnedTris.Builder(bind);
        var tris = new List<int>();
        for (var k = 0; k < names.Length; k++)
        {
            var mine = new List<int>();
            for (var i = k; i < n; i += names.Length) mine.Add(i);
            for (var i = 0; i + 2 < mine.Count; i += 3) tris.AddRange(new[] { mine[i], mine[i + 1], mine[i + 2] });
        }
        geo.Triangles = tris.ToArray();
        for (var t = 0; t < tris.Count / 3; t++) Assert.True(b.Add(0, geo, t));
        var pinned = b.Build();
        Assert.Equal(n, pinned.Local.Length);

        var world = new Vector3[n];
        pinned.Pose(live, world);
        var sx = new float[n];
        var sy = new float[n];
        var depth = new float[n];
        var behind = pinned.Project(live, sx, sy, depth);

        var wantBehind = 0;
        for (var v = 0; v < n; v++)
        {
            if (float.IsNaN(world[v].X)) { Assert.Equal(0f, depth[v]); continue; }

            if (!Projection.WorldToScreen(world[v], out var want, out var z))
            {
                wantBehind++;
                Assert.Equal(0f, depth[v]);
                continue;
            }

            Assert.True(Vector2.Distance(want, new Vector2(sx[v], sy[v])) < 0.05f, $"corner {v}: want {want}, got {sx[v]}, {sy[v]}");
            Assert.Equal(z, depth[v], 3);
        }

        Assert.True(wantBehind > 0, "some corners should be behind the camera");
        Assert.Equal(wantBehind, behind);
    }

    private static void AssertNear(Vector3 want, Vector3 got)
        => Assert.True(Vector3.Distance(want, got) < 1e-4f, $"want {want}, got {got}");
}
