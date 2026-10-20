using System;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class SetupShareTests
{
    private static Configuration Theirs()
    {
        var cfg = new Configuration();
        var style = new CensorStyle { Name = "Bars", Effects = { new CensorEffect { Kind = EffectKind.Bars } } };
        cfg.Styles.Add(style);
        cfg.Rules.Add(new CensorRule
        {
            Name = "Left chest", BoneA = "j_mune_l", Offset = new Vector3(0, 0, 0.1f), Radius = 0.08f,
            StyleId = style.Id, Part = RulePart.Chest,
            Overrides = { ["1:1"] = new Vector3(1, 2, 3), ["4:1"] = new Vector3(4, 5, 6) },
            Players = { ["Someone Else@World"] = new PlayerOverride { Radius = 0.2f } },
        });
        cfg.Rules.Add(new CensorRule { Name = "Groin", BoneA = "j_kosi", Radius = 0.1f });
        return cfg;
    }

    private static SetupShare.Shared Read(string text)
    {
        Assert.True(SetupShare.TryRead(text, out var setup, out var error), error);
        return setup;
    }

    [Fact]
    public void ImportingIntoAnEmptySetupAddsEverythingButPlayerOverrides()
    {
        var mine = new Configuration();
        var r = SetupShare.Merge(mine, Read(SetupShare.Export(Theirs())));

        Assert.Equal(2, r.RulesAdded);
        Assert.Equal(1, r.StylesAdded);
        var chest = mine.Rules[0];
        Assert.Equal(new Vector3(0, 0, 0.1f), chest.Offset);
        Assert.Equal(2, chest.Overrides.Count);
        Assert.Empty(chest.Players);
        Assert.Same(mine.Styles[0], mine.StyleById(chest.StyleId));
    }

    [Fact]
    public void RulesYouAlreadyHaveKeepYourPlacementAndOnlyGainMissingRaces()
    {
        var mine = new Configuration();
        var myStyle = new CensorStyle { Name = "Mine" };
        mine.Styles.Add(myStyle);
        mine.Rules.Add(new CensorRule
        {
            Name = "left CHEST", BoneA = "j_mune_l", Space = OffsetSpace.BoneLocal,
            Offset = new Vector3(9, 9, 9), Radius = 0.3f, StyleId = myStyle.Id,
            Overrides = { ["1:1"] = new Vector3(7, 7, 7) },
            Players = { ["Friend@World"] = new PlayerOverride { Radius = 0.5f } },
        });

        var r = SetupShare.Merge(mine, Read(SetupShare.Export(Theirs())));

        Assert.Equal(1, r.RulesMerged);
        Assert.Equal(1, r.RulesAdded);
        Assert.Equal(1, r.OverridesAdded);

        var chest = mine.Rules[0];
        Assert.Equal(new Vector3(9, 9, 9), chest.Offset);
        Assert.Equal(0.3f, chest.Radius);
        Assert.Equal(OffsetSpace.BoneLocal, chest.Space);
        Assert.Equal(myStyle.Id, chest.StyleId);
        Assert.Equal(new Vector3(7, 7, 7), chest.Overrides["1:1"]);
        Assert.Equal(new Vector3(4, 5, 6), chest.Overrides["4:1"]);
        Assert.Single(chest.Players);
        Assert.Equal(RulePart.Chest, chest.Part);
    }

    [Fact]
    public void ImportingTheSameSetupTwiceAddsNothingNew()
    {
        var mine = new Configuration();
        var text = SetupShare.Export(Theirs());
        SetupShare.Merge(mine, Read(text));
        var again = SetupShare.Merge(mine, Read(text));

        Assert.Equal(0, again.RulesAdded);
        Assert.Equal(2, again.RulesMerged);
        Assert.Equal(0, again.StylesAdded);
        Assert.Equal(2, mine.Rules.Count);
        Assert.Single(mine.Styles);
    }

    [Fact]
    public void YourChangedStyleStaysAndTheirsComesInBeside()
    {
        var theirs = Theirs();
        var mine = new Configuration();
        SetupShare.Merge(mine, Read(SetupShare.Export(theirs)));
        mine.Styles[0].Effects[0].Count = 9;
        mine.Rules.RemoveAt(1);

        var r = SetupShare.Merge(mine, Read(SetupShare.Export(theirs)));

        Assert.Equal(1, r.StylesAdded);
        Assert.Equal(9, mine.Styles[0].Effects[0].Count);
        Assert.Equal("Bars (imported)", mine.Styles[1].Name);
        Assert.NotEqual(mine.Styles[0].Id, mine.Styles[1].Id);
        Assert.Equal(mine.Styles[0].Id, mine.Rules[0].StyleId);
    }

    [Fact]
    public void BadNumbersAreReplaced()
    {
        var theirs = Theirs();
        theirs.Rules[0].Offset = new Vector3(float.NaN, 0, 0);
        theirs.Rules[0].Radius = float.PositiveInfinity;
        theirs.Rules[0].Overrides["bad"] = new Vector3(float.NaN);

        var rule = Read(SetupShare.Export(theirs)).Rules[0];
        Assert.True(StyleShare.Finite(rule.Offset));
        Assert.True(float.IsFinite(rule.Radius));
        Assert.False(rule.Overrides.ContainsKey("bad"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("BCSETUP1:not base64!")]
    [InlineData("BCS1:abc")]
    public void TextThatIsntASetupIsRefused(string text)
    {
        Assert.False(SetupShare.TryRead(text, out _, out var error));
        Assert.NotEmpty(error);
    }
}
