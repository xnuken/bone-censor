using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class SkeletonViewTests
{
    private static BoneNode B(string name, float x, float y, float z, string? parent = null, int partial = 0)
        => new(name, new BoneXf(new Vector3(x, y, z), Quaternion.Identity, Vector3.One, Vector3.One), parent, partial);

    // Standing at the origin facing +Z; their left at -X, so the test
    // doesn't lean on which way the world's axes turn.
    private static List<BoneNode> Humanoid() => new()
    {
        B("n_hara", 0, 1.0f, 0),
        B("j_kosi", 0, 1.0f, 0, "n_hara"),
        B("j_sebo_a", 0, 1.1f, 0, "j_kosi"),
        B("j_kubi", 0, 1.5f, 0, "j_sebo_a"),
        B("j_kao", 0, 1.65f, 0, "j_kubi"),
        B("j_sako_l", -0.15f, 1.45f, 0, "j_kubi"),
        B("j_sako_r", 0.15f, 1.45f, 0, "j_kubi"),
        B("j_asi_d_l", -0.1f, 0.05f, 0, "j_kosi"),
        B("j_asi_d_r", 0.1f, 0.05f, 0, "j_kosi"),
        B("j_f_hana", 0, 1.65f, 0.1f, "j_kao", 1),
    };

    [Fact]
    public void HumanoidStandsUpWithLeftOnTheLeft()
    {
        var bones = Humanoid();
        Assert.True(SkeletonView.Frame(bones, Vector3.UnitZ, out var centre, out var left, out var up, out var fwd, out var extent));
        Assert.True(Vector3.Dot(up, Vector3.UnitY) > 0.99f);
        Assert.True(Vector3.Dot(left, -Vector3.UnitX) > 0.99f);
        Assert.True(Vector3.Dot(fwd, Vector3.UnitZ) > 0.99f);
        Assert.InRange(extent, 1.6f, 1.9f);
        Assert.InRange(centre.Y, 0.7f, 1.0f);
    }

    [Fact]
    public void LyingHumanoidIsStillUpright()
    {
        // Lying on their back along +Z, head first, facing the sky.
        var bones = new List<BoneNode>();
        foreach (var b in Humanoid())
            bones.Add(b with { Xf = b.Xf with { Pos = new Vector3(b.Xf.Pos.X, 0.2f + b.Xf.Pos.Z, b.Xf.Pos.Y) } });

        Assert.True(SkeletonView.Frame(bones, Vector3.UnitZ, out _, out var left, out var up, out _, out _));
        Assert.True(Vector3.Dot(up, Vector3.UnitZ) > 0.99f);
        Assert.True(Vector3.Dot(left, -Vector3.UnitX) > 0.99f);
    }

    [Fact]
    public void LongBodyWithoutHumanBonesFits()
    {
        // A mount: no spine names, legs in left/right pairs, 3 m nose to tail.
        var bones = new List<BoneNode>
        {
            B("n_root", 0, 0, 0),
            B("n_body", 0, 1.2f, 0, "n_root"),
            B("n_head", 0, 1.8f, 1.5f, "n_body"),
            B("n_tail", 0, 1.3f, -1.5f, "n_body"),
            B("j_leg_f_l", -0.3f, 0.1f, 1f, "n_body"),
            B("j_leg_f_r", 0.3f, 0.1f, 1f, "n_body"),
            B("j_leg_b_L", -0.3f, 0.1f, -1f, "n_body"),
            B("j_leg_b_R", 0.3f, 0.1f, -1f, "n_body"),
        };

        Assert.True(SkeletonView.Frame(bones, Vector3.UnitZ, out _, out var left, out var up, out _, out var extent));
        Assert.Equal(Vector3.UnitY, up);
        Assert.True(Vector3.Dot(left, -Vector3.UnitX) > 0.99f);
        Assert.True(extent >= 3f);
    }

    [Fact]
    public void BodyWithoutPairsStillHasAFrame()
    {
        var bones = new List<BoneNode> { B("a", 0, 0, 0), B("b", 0, 0.5f, 0.2f, "a") };
        Assert.True(SkeletonView.Frame(bones, Vector3.UnitX, out _, out var left, out var up, out var fwd, out _));
        Assert.Equal(0f, Vector3.Dot(left, up), 3);
        Assert.Equal(0f, Vector3.Dot(left, fwd), 3);
    }

    [Theory]
    [InlineData("j_asi_a_l", "Thigh, their left")]
    [InlineData("j_mune_r", "Breast, their right")]
    [InlineData("n_sippo_a", "Tail")]
    [InlineData("n_hhiji_l", "Elbow helper, their left")]
    [InlineData("j_sippo_a", "Tail")]
    [InlineData("iv_kougan", "Testicles (IVCS)")]
    [InlineData("xyz_unknown", "")]
    public void Describes(string name, string expected) => Assert.Equal(expected, SkeletonView.Describe(name));
}
