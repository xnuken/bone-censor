using System;
using System.IO;
using System.Linq;
using Xunit;
using static BoneCensor.CensorMath;

namespace BoneCensor.Tests;

public class ChoicesTests
{
    private static readonly Choice[] All =
    {
        new("face", 1f, BodyParts.FaceFeminine),
        new("chest", 0.5f, BodyParts.BreastsFeminine | BodyParts.ChestMasculine),
        new("any", 1f, BodyParts.None),
        new("never", 0f, BodyParts.None),
    };

    [Fact]
    public void NoPartKeepsEverythingWithAChance()
    {
        var c = Choices.For(All, BodyParts.None);
        Assert.Equal(new[] { "face", "chest", "any" }, c.Values);
        Assert.Equal(new[] { 1f, 0.5f, 1f }, c.Weights);
    }

    [Fact]
    public void APartKeepsWhatIsMeantForItAndWhatSaysNothing()
    {
        var c = Choices.For(All, BodyParts.ChestMasculine);
        Assert.Equal(new[] { "chest", "any" }, c.Values);
    }

    [Fact]
    public void NothingMeantForThePartFallsBackToEverything()
    {
        var c = Choices.For(All.Where(x => x.Parts != BodyParts.None).ToArray(), BodyParts.Feet);
        Assert.Equal(new[] { "face", "chest" }, c.Values);
    }

    [Fact]
    public void EvenChancesNeedNoWeights() =>
        Assert.Null(Choices.For(new[] { new Choice("a", 0.5f, 0), new Choice("b", 0.5f, 0) }, 0).Weights);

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
    [InlineData("FEMALEBREASTEXPOSED", BodyParts.BreastsFeminine)]
    [InlineData("anuscovered", BodyParts.Anus)]
    [InlineData("EYE", BodyParts.Eyes)]
    [InlineData("SOMETHINGELSE", BodyParts.None)]
    [InlineData(null, BodyParts.None)]
    public void PurifyKeysMapToParts(string? key, BodyParts expected) =>
        Assert.Equal(expected, BodyPartMap.FromKey(key));

    [Fact]
    public void EveryPurifyClassMapsToAPart()
    {
        for (var i = 0; i < 26; i++) Assert.NotEqual(BodyParts.None, BodyPartMap.FromClass(i));
        Assert.Equal(BodyParts.None, BodyPartMap.FromClass(26));
        Assert.Equal(BodyParts.None, BodyPartMap.FromClass(-1));
    }

    [Fact]
    public void TextMetaRoundTrips()
    {
        var lines = new[] { "a", "b\twith tab?", "c" };
        var meta = new System.Collections.Generic.Dictionary<string, (float, BodyParts)>
        {
            ["a"] = (0.333f, BodyParts.Eyes | BodyParts.Mouth),
            ["c"] = TextLines.Plain,
        };

        var text = TextLines.WriteMeta(lines, meta);
        Assert.DoesNotContain("\tc", text);
        var back = TextLines.ReadMeta(text);
        Assert.Equal((0.333f, BodyParts.Eyes | BodyParts.Mouth), back["a"]);

        var choices = TextLines.Choices("a\nb\nc", "c", text);
        Assert.Equal(new[] { new Choice("a", 0.333f, BodyParts.Eyes | BodyParts.Mouth), new Choice("b", 1f, 0) }, choices);
    }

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
