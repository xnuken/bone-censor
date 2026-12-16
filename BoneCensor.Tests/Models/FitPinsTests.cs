using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class FitPinsTests
{
    private static BoneXf Xf(Vector3 pos, Quaternion rot, float scale = 1f)
        => new(pos, rot, new Vector3(scale), new Vector3(scale));

    private static FitPins.Skin On(Vector3 pos, params (string, float)[] weights) => new(pos, weights);

    [Fact]
    public void FollowsTheBoneTheSkinIsOn()
    {
        // The breast skin is on iv_c_mune_l, 10 cm in front of j_mune_l.
        var bind = new Dictionary<string, BoneXf>
        {
            ["j_mune_l"] = Xf(new Vector3(0.1f, 1.2f, 0f), Quaternion.Identity),
            ["iv_c_mune_l"] = Xf(new Vector3(0.1f, 1.2f, 0.05f), Quaternion.Identity),
        };
        var points = new List<FitPins.Skin>();
        for (var i = 0; i < 20; i++)
            points.Add(On(new Vector3(0.1f + (i % 5 - 2) * 0.01f, 1.2f + (i / 5 - 2) * 0.01f, 0.1f), ("iv_c_mune_l", 1f)));
        var centre = new Vector3(0.1f, 1.2f, 0.11f);

        var pins = FitPins.Pin(points, centre, Vector3.UnitZ, bind);
        Assert.NotNull(pins);
        Assert.Equal("iv_c_mune_l", pins!.Carrier);

        // At rest the centre is where it was measured.
        Assert.True(pins.TryPose(bind, out var at, out var nrm, out _));
        Assert.True(Vector3.Distance(at, centre) < 1e-4f);
        Assert.True(Vector3.Dot(nrm, Vector3.UnitZ) > 0.999f);

        // Physics swings the IVCS bone up and to the side, scales it, and
        // leaves j_mune_l where it was: the centre goes with the skin.
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.4f);
        var live = new Dictionary<string, BoneXf>(bind)
        {
            ["iv_c_mune_l"] = Xf(new Vector3(0.12f, 1.25f, 0.05f), turn, 1.5f),
        };
        Assert.True(pins.TryPose(live, out at, out nrm, out var carrier));
        var expected = new Vector3(0.12f, 1.25f, 0.05f) + Vector3.Transform(new Vector3(0f, 0f, 0.06f) * 1.5f, turn);
        Assert.True(Vector3.Distance(at, expected) < 1e-4f, $"{at} vs {expected}");
        Assert.True(Vector3.Dot(nrm, Vector3.Transform(Vector3.UnitZ, turn)) > 0.999f);
        Assert.Equal(1.5f, carrier.Largest, 3);
    }

    [Fact]
    public void BlendsEveryBoneOfThePoint()
    {
        // Mostly spine, partly a nipple physics bone: the heaviest bone alone
        // would leave the point behind when the nipple bone swings.
        var bind = new Dictionary<string, BoneXf>
        {
            ["j_sebo_b"] = Xf(new Vector3(0f, 1.1f, 0f), Quaternion.Identity),
            ["iv_nipple_l"] = Xf(new Vector3(0.1f, 1.2f, 0.1f), Quaternion.Identity),
        };
        var points = new List<FitPins.Skin>();
        for (var i = 0; i < 16; i++)
            points.Add(On(new Vector3(0.1f + (i % 4 - 1.5f) * 0.005f, 1.2f + (i / 4 - 1.5f) * 0.005f, 0.11f),
                          ("j_sebo_b", 0.6f), ("iv_nipple_l", 0.4f)));
        var centre = new Vector3(0.1f, 1.2f, 0.11f);
        var pins = FitPins.Pin(points, centre, Vector3.UnitZ, bind)!;
        Assert.Equal("j_sebo_b", pins.Carrier);

        var move = new Vector3(0f, -0.05f, 0.02f);
        var live = new Dictionary<string, BoneXf>(bind)
        {
            ["iv_nipple_l"] = Xf(bind["iv_nipple_l"].Pos + move, Quaternion.Identity),
        };
        Assert.True(pins.TryPose(live, out var at, out _, out _));
        var expected = centre + 0.4f * move;
        Assert.True(Vector3.Distance(at, expected) < 1e-4f, $"{at} vs {expected}");
    }

    [Fact]
    public void SizedByTheBlendOfItsBones()
    {
        var bind = new Dictionary<string, BoneXf>
        {
            ["j_sebo_b"] = Xf(Vector3.Zero, Quaternion.Identity),
            ["j_mune_l"] = Xf(new Vector3(0f, 0f, 0.05f), Quaternion.Identity),
        };
        var points = new List<FitPins.Skin>();
        for (var i = 0; i < 8; i++)
            points.Add(On(new Vector3(i * 0.002f, 0f, 0.1f), ("j_sebo_b", 0.5f), ("j_mune_l", 0.5f)));
        var pins = FitPins.Pin(points, new Vector3(0f, 0f, 0.1f), Vector3.UnitZ, bind)!;

        var live = new Dictionary<string, BoneXf>(bind) { ["j_mune_l"] = Xf(new Vector3(0f, 0f, 0.05f), Quaternion.Identity, 2f) };
        Assert.True(pins.TrySized(live, out var sized));
        Assert.Equal(1.5f, sized.Largest, 3);
    }

    [Fact]
    public void WithoutItsBonesItStepsAside()
    {
        var bind = new Dictionary<string, BoneXf> { ["iv_c_mune_l"] = Xf(Vector3.Zero, Quaternion.Identity) };
        var points = new List<FitPins.Skin>
        {
            On(new Vector3(0f, 0f, 0.1f), ("iv_c_mune_l", 1f)), On(new Vector3(0.01f, 0f, 0.1f), ("iv_c_mune_l", 1f)),
            On(new Vector3(0f, 0.01f, 0.1f), ("iv_c_mune_l", 1f)),
        };
        var pins = FitPins.Pin(points, new Vector3(0f, 0f, 0.1f), Vector3.UnitZ, bind)!;
        Assert.False(pins.TryPose(new Dictionary<string, BoneXf>(), out _, out _, out _));

        // Too few points on bones this skeleton has: no pins at all.
        Assert.Null(FitPins.Pin(points, Vector3.Zero, Vector3.UnitZ, new Dictionary<string, BoneXf>()));
    }

    [Fact]
    public void EachSideKeepsToItsOwnBreast()
    {
        // Left breast spot; the nearest skin is the right breast, pressed
        // against it in the middle, then the left breast a little further.
        var g = new MdlGeometry
        {
            Positions = new[]
            {
                new Vector3(0.00f, 1.2f, 0.12f), new Vector3(0.01f, 1.2f, 0.12f),   // right breast
                new Vector3(0.05f, 1.2f, 0.12f), new Vector3(0.06f, 1.2f, 0.12f),   // left breast
            },
            ByBone = new Dictionary<string, MdlGeometry.Weighted[]>
            {
                ["j_mune_r"] = new[] { new MdlGeometry.Weighted(0, 0.7f), new MdlGeometry.Weighted(1, 0.7f) },
                ["j_mune_l"] = new[] { new MdlGeometry.Weighted(2, 0.7f), new MdlGeometry.Weighted(3, 0.7f) },
                ["j_sebo_b"] = new[]
                {
                    new MdlGeometry.Weighted(0, 0.3f), new MdlGeometry.Weighted(1, 0.3f),
                    new MdlGeometry.Weighted(2, 0.3f), new MdlGeometry.Weighted(3, 0.3f),
                },
            },
        };
        var geoms = new List<(string, MdlGeometry)> { ("body.mdl", g) };
        var cfg = new Configuration { FitConeDegrees = 89f };

        var skin = MeshExtents.SkinNear(geoms, null, new Vector3(0.03f, 1.2f, 0f), Vector3.UnitZ,
                                        new Vector3(0.02f, 1.2f, 0.12f), cfg, side: -1, count: 2);
        Assert.Equal(2, skin.Count);
        Assert.All(skin, k => Assert.True(k.Live.X >= 0.05f, $"{k.Live}"));
    }

    [Fact]
    public void SkinsAModelToTheLivePose()
    {
        // A breast bone scaled 2x: its skin twice as far out, the spine's
        // where it was, and a half-and-half vertex in between.
        var bind = new Dictionary<string, BoneXf>
        {
            ["j_sebo_b"] = Xf(new Vector3(0f, 1.1f, 0f), Quaternion.Identity),
            ["j_mune_l"] = Xf(new Vector3(0.1f, 1.2f, 0.05f), Quaternion.Identity),
        };
        var live = new Dictionary<string, BoneXf>(bind)
        {
            ["j_mune_l"] = Xf(new Vector3(0.1f, 1.2f, 0.05f), Quaternion.Identity, 2f),
        };
        var g = new MdlGeometry
        {
            Positions = new[] { new Vector3(0.1f, 1.2f, 0.15f), new Vector3(0f, 1.1f, 0.1f), new Vector3(0.1f, 1.2f, 0.1f) },
            ByBone = new Dictionary<string, MdlGeometry.Weighted[]>
            {
                ["j_mune_l"] = new[] { new MdlGeometry.Weighted(0, 1f), new MdlGeometry.Weighted(2, 0.5f) },
                ["j_sebo_b"] = new[] { new MdlGeometry.Weighted(1, 1f), new MdlGeometry.Weighted(2, 0.5f) },
            },
        };

        var p = FitPins.SkinAll(g, bind, live);
        Assert.True(Vector3.Distance(p[0], new Vector3(0.1f, 1.2f, 0.25f)) < 1e-5f, $"{p[0]}");
        Assert.True(Vector3.Distance(p[1], g.Positions[1]) < 1e-5f, $"{p[1]}");
        Assert.True(Vector3.Distance(p[2], new Vector3(0.1f, 1.2f, 0.125f)) < 1e-5f, $"{p[2]}");
    }
}
