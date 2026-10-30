using System;
using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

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
        var at = new Vector2[t.Local.Length];
        var depth = new float[t.Local.Length];
        Assert.Equal(0, t.Project(live, at, depth));

        for (var v = 0; v < world.Length; v++)
        {
            Assert.True(Projection.WorldToScreen(world[v], out var want, out var z));
            Assert.True(Vector2.Distance(want, at[v]) < 0.01f, $"corner {v}: want {want}, got {at[v]}");
            Assert.Equal(z, depth[v], 3);
        }

        // Bone b moved behind the camera: its corners don't project.
        live["b"] = Xf(new Vector3(0, 1, 10), Quaternion.Identity);
        Assert.Equal(2, t.Project(live, at, depth));
        Assert.Equal(0f, depth[2]);
    }

    private static void AssertNear(Vector3 want, Vector3 got)
        => Assert.True(Vector3.Distance(want, got) < 1e-4f, $"want {want}, got {got}");
}
