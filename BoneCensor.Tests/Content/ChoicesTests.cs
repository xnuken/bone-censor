using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static BoneCensor.CensorMath;

namespace BoneCensor.Tests;

public class ChoicesTests
{
    private static readonly Choice[] All =
    {
        new("face", 1f, PartFit.Both(BodyParts.FaceFeminine)),
        new("chest", 0.5f, PartFit.Both(BodyParts.BreastsFeminine | BodyParts.ChestMasculine)),
        new("any", 1f, PartFit.None),
        new("never", 0f, PartFit.None),
    };

    [Fact]
    public void NoPartKeepsEverythingWithAChance()
    {
        var c = Choices.For(All, BodyParts.None);
        Assert.Equal(new[] { "face", "chest", "any" }, c.Values);
        Assert.Equal(new[] { 1f, 0.5f, 1f }, c.Weights);
    }

    [Fact]
    public void APartKeepsWhatIsMeantForItAndWhatSaysNothing() =>
        Assert.Equal(new[] { "chest", "any" }, Choices.For(All, BodyParts.ChestMasculine).Values);

    [Fact]
    public void NothingMeantForThePartFallsBackToEverything() =>
        Assert.Equal(new[] { "face", "chest" },
                     Choices.For(All.Where(x => x.Fit.Any != BodyParts.None).ToArray(), BodyParts.Feet).Values);

    [Fact]
    public void SkinPicksBareOrClothedAndFallsBackToEither()
    {
        Choice[] belly =
        {
            new("bare", 1f, new PartFit(BodyParts.Belly, BodyParts.None)),
            new("clothed", 1f, new PartFit(BodyParts.None, BodyParts.Belly)),
            new("feet", 1f, new PartFit(BodyParts.Feet, BodyParts.None)),
        };

        Assert.Equal(new[] { "bare" }, Choices.For(belly, BodyParts.Belly, Exposure.Exposed).Values);
        Assert.Equal(new[] { "clothed" }, Choices.For(belly, BodyParts.Belly, Exposure.Clothed).Values);
        Assert.Equal(new[] { "bare", "clothed" }, Choices.For(belly, BodyParts.Belly).Values);

        // Nothing for clothed feet: the feet options for either skin.
        Assert.Equal(new[] { "feet" }, Choices.For(belly, BodyParts.Feet, Exposure.Clothed).Values);
    }

    [Fact]
    public void EvenChancesNeedNoWeights() =>
        Assert.Null(Choices.For(new[] { new Choice("a", 0.5f, PartFit.None), new Choice("b", 0.5f, PartFit.None) },
                                BodyParts.None).Weights);

    [Fact]
    public void WeightedFollowsTheShares()
    {
        float[] w = { 1f, 0f, 3f };
        Assert.Equal(0, Weighted(0f, w));
        Assert.Equal(0, Weighted(0.24f, w));
        Assert.Equal(2, Weighted(0.26f, w));
        Assert.Equal(2, Weighted(1f, w));

        var counts = new int[3];
        for (var i = 0; i < 4000; i++) counts[Weighted(Rand(i, i, 1), w)]++;
        Assert.Equal(0, counts[1]);
        Assert.InRange(counts[2] / (float)counts[0], 2.4f, 3.6f);
    }

    [Fact]
    public void WeightedStepRarelyRepeats()
    {
        float[] w = { 1f, 1f, 1f, 2f };
        var repeats = 0;
        for (var s = 1; s < 2000; s++)
            if (WeightedStep(7, s, w) == WeightedStep(7, s - 1, w)) repeats++;
        Assert.InRange(repeats, 0, 300);
    }

    [Theory]
    [InlineData(RulePart.Face, 1, BodyParts.FaceFeminine)]
    [InlineData(RulePart.Face, 0, BodyParts.FaceMasculine)]
    [InlineData(RulePart.Chest, -1, BodyParts.BreastsFeminine | BodyParts.ChestMasculine)]
    [InlineData(RulePart.Eyes, 0, BodyParts.Eyes)]
    [InlineData(RulePart.Any, 1, BodyParts.None)]
    public void RulePartsFollowTheBodyType(RulePart part, int gender, BodyParts expected) =>
        Assert.Equal(expected, BodyPartMap.For(part, gender));

    [Theory]
    [InlineData("FEMALEBREASTEXPOSED", BodyParts.BreastsFeminine, BodyParts.None)]
    [InlineData("anuscovered", BodyParts.None, BodyParts.Anus)]
    [InlineData("EYE", BodyParts.Eyes, BodyParts.Eyes)]
    [InlineData("SOMETHINGELSE", BodyParts.None, BodyParts.None)]
    [InlineData(null, BodyParts.None, BodyParts.None)]
    public void PurifyKeysMapToParts(string? key, BodyParts bare, BodyParts clothed) =>
        Assert.Equal(new PartFit(bare, clothed), BodyPartMap.FromKey(key));

    [Fact]
    public void ClassIndicesAgreeWithTheirKeys()
    {
        // Purify's 26 classes, by index, as its packs list them.
        string[] keys =
        {
            "BELLYEXPOSED", "BELLYCOVERED", "BUTTOCKSEXPOSED", "BUTTOCKSCOVERED", "FEMALEBREASTEXPOSED",
            "FEMALEBREASTCOVERED", "FEMALEGENITALIAEXPOSED", "FEMALEGENITALIACOVERED", "MALEGENITALIACOVERED",
            "MALEGENITALIAEXPOSED", "MALEBREASTEXPOSED", "MALEBREASTCOVERED", "FACEFEMALE", "FACEMALE",
            "FEETCOVERED", "FEETEXPOSED", "ARMPITSCOVERED", "ARMPITSEXPOSED", "ANUSCOVERED", "ANUSEXPOSED",
            "EYE", "MOUTH", "NIPPLECOVERED", "NIPPLEEXPOSED", "HANDCOVERED", "HANDEXPOSED",
        };

        for (var i = 0; i < keys.Length; i++)
        {
            Assert.NotEqual(PartFit.None, BodyPartMap.FromClass(i));
            Assert.Equal(BodyPartMap.FromKey(keys[i]), BodyPartMap.FromClass(i));
        }

        Assert.Equal(PartFit.None, BodyPartMap.FromClass(keys.Length));
        Assert.Equal(PartFit.None, BodyPartMap.FromClass(-1));
    }

    [Fact]
    public void TextMetaRoundTrips()
    {
        var lines = new[] { "a", "b", "c", "d" };
        var meta = new Dictionary<string, (float, PartFit)>
        {
            ["a"] = (0.333f, PartFit.Both(BodyParts.Eyes | BodyParts.Mouth)),
            ["b"] = (1f, new PartFit(BodyParts.Belly, BodyParts.Buttocks)),
            ["c"] = TextLines.Plain,
        };

        var text = TextLines.WriteMeta(lines, meta);
        Assert.DoesNotContain("\tc", text);
        var back = TextLines.ReadMeta(text);
        Assert.Equal(meta["a"], back["a"]);
        Assert.Equal(meta["b"], back["b"]);

        var choices = TextLines.Choices("a\nb\nc\nd", "c", text);
        Assert.Equal(new[] { "a", "b", "d" }, choices.Select(c => c.Value));
        Assert.Equal(new PartFit(BodyParts.Belly, BodyParts.Buttocks), choices[1].Fit);
        Assert.Equal(PartFit.None, choices[2].Fit);
    }

    [Fact]
    public void OldTextMetaWithOnePartsNumberMeansBoth() =>
        Assert.Equal((0.5f, PartFit.Both(BodyParts.Belly)), TextLines.ReadMeta("0.5\t256\tx")["x"]);

    [Theory]
    [InlineData("stickers/pack", "stickers/pack")]
    [InlineData("", "")]
    public void RelativePathsResolveUnderTheRoot(string stored, string under)
    {
        var root = Path.Combine(Path.GetTempPath(), "bc-root");
        var full = StickerPaths.Resolve(stored, root);
        Assert.Equal(under.Length == 0 ? "" : Path.GetFullPath(Path.Combine(root, under)), full);
        Assert.Equal(stored, StickerPaths.Store(full, root));
    }

    [Fact]
    public void PathsOutsideTheRootStayFull()
    {
        var root = Path.Combine(Path.GetTempPath(), "bc-root");
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "a.png");
        Assert.Equal(outside, StickerPaths.Store(outside, root));
        Assert.Equal(outside, StickerPaths.Resolve(outside, root));
        Assert.Equal(root, StickerPaths.Store(root, root));
    }
}
