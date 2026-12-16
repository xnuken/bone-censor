using System;
using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class RuleSidesTests
{
    private static List<CensorRule> Expand(params CensorRule[] rules)
    {
        var output = new List<CensorRule>();
        RuleSides.Expand(new List<CensorRule>(rules), output);
        return output;
    }

    private static Dictionary<string, BoneXf> Skeleton(params string[] names)
    {
        var d = new Dictionary<string, BoneXf>(StringComparer.Ordinal);
        foreach (var n in names) d[n] = new BoneXf(Vector3.Zero, Quaternion.Identity, Vector3.One, Vector3.One);
        return d;
    }

    [Fact]
    public void PlainRulesPassThroughUntouched()
    {
        var plain = new CensorRule { BoneA = "j_mune_l" };
        var centre = new CensorRule { BoneA = "j_kosi", Blanket = true };
        var output = Expand(plain, centre);
        Assert.Same(plain, output[0]);
        Assert.Same(centre, output[1]);    // nothing else stands for j_kosi
    }

    [Fact]
    public void BlanketBreastCoversBothSidesAndIvcs()
    {
        var rule = new CensorRule { BoneA = "j_mune_l", Blanket = true, Offset = new Vector3(0.1f, 0f, 0.05f) };
        var output = Expand(rule);
        Assert.Equal(new[] { "j_mune_l", "iv_c_mune_l", "j_mune_r", "iv_c_mune_r" }, output.ConvertAll(c => c.BoneA));

        // The picked bone keeps the rule's Id; the rest have stable ones of their own.
        Assert.Equal(rule.Id, output[0].Id);
        Assert.Equal(4, new HashSet<Guid>(output.ConvertAll(c => c.Id)).Count);
        Assert.Equal(output[2].Id, Expand(rule)[2].Id);
        foreach (var c in output) Assert.Equal(rule.Id, RuleSides.SourceOf(c.Id));

        // Written for the left: only the right flips.
        Assert.Equal(new[] { false, false, true, true }, output.ConvertAll(c => c.FlipX));
        Assert.Equal(-0.1f, RulePlacement.Mirror(output[2], output[2].BoneA, rule.Offset).X);
        Assert.Equal(0.1f, RulePlacement.Mirror(output[0], output[0].BoneA, rule.Offset).X);

        // The rule itself is left as it was.
        Assert.True(rule.Blanket);
        Assert.False(rule.FlipX);
    }

    [Fact]
    public void RightSideRuleFlipsTheLeft()
    {
        var right = Expand(new CensorRule { BoneA = "j_mune_r", Blanket = true });
        Assert.True(right.Find(c => c.BoneA == "j_mune_l")!.FlipX);
        Assert.False(right.Find(c => c.BoneA == "j_mune_r")!.FlipX);

        // MirrorRight says the offset is written for the left, whatever Bone A is.
        var mirrored = Expand(new CensorRule { BoneA = "j_mune_r", Blanket = true, MirrorRight = true });
        Assert.False(mirrored.Find(c => c.BoneA == "j_mune_l")!.FlipX);
        Assert.True(mirrored.Find(c => c.BoneA == "j_mune_r")!.FlipX);
    }

    [Fact]
    public void BetterBoneWinsPerSide()
    {
        var output = Expand(new CensorRule { BoneA = "j_mune_l", Blanket = true });
        var vanilla = Skeleton("j_mune_l", "j_mune_r", "iv_c_mune_l", "iv_c_mune_r");
        Assert.Equal(new[] { "j_mune_l", "j_mune_r" },
                     output.FindAll(c => vanilla.ContainsKey(c.BoneA) && !RuleSides.Skip(c, vanilla)).ConvertAll(c => c.BoneA));

        var ivcsOnly = Skeleton("iv_c_mune_l", "iv_c_mune_r");
        Assert.Equal(new[] { "iv_c_mune_l", "iv_c_mune_r" },
                     output.FindAll(c => ivcsOnly.ContainsKey(c.BoneA) && !RuleSides.Skip(c, ivcsOnly)).ConvertAll(c => c.BoneA));
    }

    [Fact]
    public void CapsuleEndFollowsItsSide()
    {
        var output = Expand(new CensorRule { BoneA = "j_asi_a_l", BoneB = "j_asi_b_l", Blanket = true });
        Assert.Equal("j_asi_b_l", output.Find(c => c.BoneA == "j_asi_a_l")!.BoneB);
        Assert.Equal("j_asi_b_r", output.Find(c => c.BoneA == "j_asi_a_r")!.BoneB);
    }

    [Fact]
    public void AnchorStaysOnItsOwnSide()
    {
        var output = Expand(new CensorRule { BoneA = "j_mune_l", Blanket = true, Anchor = new SurfaceAnchor() });
        Assert.NotNull(output.Find(c => c.BoneA == "j_mune_l")!.Anchor);
        Assert.Null(output.Find(c => c.BoneA == "j_mune_r")!.Anchor);
    }

    [Theory]
    [InlineData(GenderFilter.Any, 0, true)]
    [InlineData(GenderFilter.Any, 1, true)]
    [InlineData(GenderFilter.FeminineOnly, 1, true)]
    [InlineData(GenderFilter.FeminineOnly, 0, false)]
    [InlineData(GenderFilter.MasculineOnly, 0, true)]
    [InlineData(GenderFilter.MasculineOnly, 1, false)]
    public void BodyType(GenderFilter filter, byte gender, bool drawn)
    {
        var customize = new byte[0x1A];
        customize[0] = 1;
        customize[1] = gender;
        var traits = CharacterTraits.FromCustomize(customize);
        Assert.Equal(drawn, new CensorRule { BodyType = filter }.ForBodyType(traits));
    }

    [Fact]
    public void UnknownBodyTypeIsDrawn()
        => Assert.True(new CensorRule { BodyType = GenderFilter.FeminineOnly }.ForBodyType(default));
}
