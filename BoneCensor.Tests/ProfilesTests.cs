using System;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class ProfilesTests
{
    private static Configuration Strict()
    {
        var cfg = Configuration.Default();
        cfg.Filter = TargetFilter.Everyone;
        var bars = new CensorStyle { Name = "Bars", Effects = { new CensorEffect { Kind = EffectKind.Bars } } };
        cfg.Styles.Add(bars);
        foreach (var r in cfg.Rules) r.StyleId = bars.Id;
        return cfg;
    }

    [Fact]
    public void SwitchingToAProfileGivesExactlyItsSettings()
    {
        var cfg = Strict();
        var strict = Profiles.Capture(cfg, "Strict");

        cfg.Filter = TargetFilter.Blacklist;
        cfg.Rules.RemoveAt(0);
        cfg.Rules[0].Offset = new Vector3(5, 5, 5);
        cfg.Styles.Clear();

        Profiles.Restore(cfg, strict, ControlAreas.All);

        Assert.Equal(TargetFilter.Everyone, cfg.Filter);
        Assert.Equal(3, cfg.Rules.Count);
        Assert.NotEqual(new Vector3(5, 5, 5), cfg.Rules[1].Offset);
        Assert.Equal("Bars", Assert.Single(cfg.Styles).Name);

        // The profile is a copy: changing the settings leaves it as it was.
        cfg.Rules.Clear();
        Assert.Equal(3, strict.Rules.Count);
    }

    [Fact]
    public void LockedPartsStayAsTheyAre()
    {
        var cfg = Strict();
        var p = Profiles.Capture(cfg, "Mine");
        cfg.Filter = TargetFilter.Whitelist;
        cfg.Rules.Clear();

        Profiles.Restore(cfg, p, ControlAreas.Looks);

        Assert.Equal(TargetFilter.Whitelist, cfg.Filter);
        Assert.Empty(cfg.Rules);
        Assert.Single(cfg.Styles);
    }

    [Fact]
    public void RegionsAloneKeepTheLookTheRulesHave()
    {
        var cfg = Strict();
        var p = Profiles.Capture(cfg, "Mine");
        foreach (var r in cfg.Rules) r.StyleId = Guid.Empty;
        cfg.Rules[0].Radius = 0.9f;

        Profiles.Restore(cfg, p, ControlAreas.Regions);

        Assert.All(cfg.Rules, r => Assert.Equal(Guid.Empty, r.StyleId));
        Assert.NotEqual(0.9f, cfg.Rules[0].Radius);
    }

    [Fact]
    public void CodesCanComeFromAProfile()
    {
        var cfg = Configuration.Default();
        var theirs = Profiles.Capture(Strict(), "Theirs");
        cfg.Profiles.Add(theirs);
        cfg.Control.SendProfile = theirs.Id;

        var source = Profiles.CodeSource(cfg);

        Assert.Equal(TargetFilter.Everyone, source.Filter);
        Assert.Equal(TargetFilter.EveryoneButMe, cfg.Filter);
        Assert.Single(source.Styles);
        Assert.Empty(cfg.Styles);
    }
}
