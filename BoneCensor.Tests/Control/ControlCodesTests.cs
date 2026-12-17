using System;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class ControlCodesTests
{
    private static Configuration Controller()
    {
        var cfg = new Configuration
        {
            Filter = TargetFilter.Whitelist,
            NameList = { "Some One" },
            MinBust = 40,
            DisableInGpose = true,
            MoodlesCensor = { "Censor Me" },
            MoodlesSkip = { "[color=red]Not Me[/color]", "not me" },
        };
        var style = new CensorStyle { Name = "Bars", Effects = { new CensorEffect { Kind = EffectKind.Bars } } };
        cfg.Styles.Add(style);
        cfg.DefaultEffects.Add(new CensorEffect { Kind = EffectKind.Mosaic });
        cfg.Rules.Add(new CensorRule
        {
            Name = "Groin", BoneA = "j_kosi", Offset = new Vector3(9, 9, 9), Radius = 0.5f,
            StyleId = style.Id, Part = RulePart.Genitals, Shape = RegionShape.Square,
        });
        cfg.Rules.Add(new CensorRule { Name = "Chest", BoneA = "j_mune_l", Enabled = false });
        return cfg;
    }

    /// Paired with a fresh key, and the code that key made for these areas.
    private static (Configuration Mine, string Code) Paired(ControlAreas locked, ControlAreas sent, long issued = 1000)
    {
        var key = ControlCodes.NewKey();
        var mine = Configuration.Default();
        mine.Control.Locked = locked;
        Assert.True(ControlCodes.TryReadKey(ControlCodes.KeyCode(key), out var pub, out var secret, out var error), error);
        ControlCodes.Pair(mine, pub, secret, string.Empty);
        return (mine, ControlCodes.Create(key, "Boss", sent, Controller(), issued));
    }

    [Fact]
    public void ACodeFromThePairedKeySetsWhoIsCensored()
    {
        var (mine, code) = Paired(ControlAreas.All, ControlAreas.Who);
        Assert.True(ControlCodes.TryApply(mine, code, out var note), note);

        Assert.Equal(TargetFilter.Whitelist, mine.Filter);
        Assert.Equal(new[] { "Some One" }, mine.NameList);
        Assert.Equal(40, mine.MinBust);
        Assert.True(mine.DisableInGpose);
        Assert.Equal(new[] { "Censor Me" }, mine.MoodlesCensor);
        Assert.Equal(new[] { "Not Me" }, mine.MoodlesSkip);   // plain, once
        Assert.Equal("Boss", mine.Control.ControllerName);
        Assert.Equal(3, mine.Rules.Count);    // regions weren't sent
    }

    [Fact]
    public void ACodeFromAnotherKeyIsRefused()
    {
        var (mine, _) = Paired(ControlAreas.All, ControlAreas.Who);
        var other = ControlCodes.NewKey();
        var code = ControlCodes.Create(other, "Someone else", ControlAreas.All, Controller(), 5000);

        Assert.False(ControlCodes.TryApply(mine, code, out var note));
        Assert.Contains("wasn't made by your controller", note);
        Assert.Equal(TargetFilter.EveryoneButMe, mine.Filter);
    }

    [Fact]
    public void AnEditedCodeIsRefused()
    {
        var (mine, code) = Paired(ControlAreas.All, ControlAreas.All);
        // One character in the middle of the settings, away from base64 padding.
        var at = ControlCodes.Prefix.Length + 20;
        var edited = code[..at] + (code[at] == 'A' ? 'B' : 'A') + code[(at + 1)..];

        Assert.False(ControlCodes.TryApply(mine, edited, out _));
        Assert.Equal(3, mine.Rules.Count);
    }

    [Fact]
    public void AnOlderOrRepeatedCodeIsRefused()
    {
        var key = ControlCodes.NewKey();
        var mine = Configuration.Default();
        ControlCodes.TryReadKey(ControlCodes.KeyCode(key), out var pub, out _, out _);
        ControlCodes.Pair(mine, pub, string.Empty, string.Empty);

        var older = ControlCodes.Create(key, "", ControlAreas.Who, Controller(), 1000);
        var newer = ControlCodes.Create(key, "", ControlAreas.Who, Controller(), 2000);
        Assert.True(ControlCodes.TryApply(mine, newer, out _));
        Assert.False(ControlCodes.TryApply(mine, newer, out _));
        Assert.False(ControlCodes.TryApply(mine, older, out var note));
        Assert.Contains("older", note);
    }

    [Fact]
    public void OnlyTheAreasThePlayerLockedAreSet()
    {
        var (mine, code) = Paired(ControlAreas.Looks, ControlAreas.All);
        Assert.True(ControlCodes.TryApply(mine, code, out var note), note);

        Assert.Equal(TargetFilter.EveryoneButMe, mine.Filter);   // Who wasn't theirs to set
        Assert.Equal(3, mine.Rules.Count);                       // nor were regions
        Assert.Equal(EffectKind.Mosaic, Assert.Single(mine.DefaultEffects).Kind);
        Assert.Contains(mine.Styles, s => s.Name == "Bars");
    }

    [Fact]
    public void RegionsKeepTheirPlacement()
    {
        var (mine, code) = Paired(ControlAreas.All, ControlAreas.All);
        var groin = mine.Rules.Find(r => r.BoneA == "j_kosi")!;
        var offset = groin.Offset;
        var radius = groin.Radius;

        Assert.True(ControlCodes.TryApply(mine, code, out var note), note);

        Assert.Equal(offset, groin.Offset);
        Assert.Equal(radius, groin.Radius);
        Assert.Equal(RulePart.Genitals, groin.Part);
        Assert.Equal(RegionShape.Square, groin.Shape);
        Assert.Equal("Bars", mine.StyleById(groin.StyleId)!.Name);

        // "Chest" on j_mune_l isn't one of the defaults' names, so it's added,
        // switched off as it was sent.
        var chest = mine.Rules.Find(r => r.Name == "Chest")!;
        Assert.False(chest.Enabled);
        Assert.Equal(4, mine.Rules.Count);
    }

    [Fact]
    public void ControlEndsWhenTheTimeACodeSetIsUp()
    {
        var key = ControlCodes.NewKey();
        var mine = Configuration.Default();
        ControlCodes.TryReadKey(ControlCodes.KeyCode(key), out var pub, out _, out _);
        ControlCodes.Pair(mine, pub, string.Empty, string.Empty);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var code = ControlCodes.Create(key, "", ControlAreas.Who, Controller(), now, now + 60_000);
        Assert.True(ControlCodes.TryApply(mine, code, out var note), note);

        Assert.Equal(now + 60_000, mine.Control.Until);
        Assert.True(ControlCodes.Locked(mine, ControlAreas.Who));
        Assert.False(ControlCodes.Expire(mine, now + 30_000));
        Assert.True(ControlCodes.Expire(mine, now + 60_000));
        Assert.False(ControlCodes.Paired(mine));
        Assert.Equal(0, mine.Control.Until);
        Assert.Contains("time they set is up", mine.Control.History[^1].What);
    }

    [Fact]
    public void ALaterCodeWithoutATimeLimitClearsIt()
    {
        var key = ControlCodes.NewKey();
        var mine = Configuration.Default();
        ControlCodes.TryReadKey(ControlCodes.KeyCode(key), out var pub, out _, out _);
        ControlCodes.Pair(mine, pub, string.Empty, string.Empty);

        var later = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000;
        Assert.True(ControlCodes.TryApply(mine, ControlCodes.Create(key, "", ControlAreas.Who, Controller(), 1000, later), out var note), note);
        Assert.Equal(later, mine.Control.Until);
        Assert.True(ControlCodes.TryApply(mine, ControlCodes.Create(key, "", ControlAreas.Who, Controller(), 2000), out note), note);

        Assert.Equal(0, mine.Control.Until);
        Assert.False(ControlCodes.Expire(mine, long.MaxValue));
    }

    [Fact]
    public void ReleaseUnlocksAndStopsCodesWorking()
    {
        var (mine, code) = Paired(ControlAreas.All, ControlAreas.Who);
        Assert.True(ControlCodes.Locked(mine, ControlAreas.Who));

        ControlCodes.Release(mine);

        Assert.False(ControlCodes.Locked(mine, ControlAreas.Who));
        Assert.False(ControlCodes.TryApply(mine, code, out _));
        Assert.Equal(2, mine.Control.History.Count);
    }

    [Fact]
    public void KeysAndCodesAreToldApart()
    {
        var key = ControlCodes.NewKey();
        Assert.False(ControlCodes.TryReadKey("BCCTRL1:abc.def", out _, out _, out var error));
        Assert.Contains("control code", error);
        Assert.False(ControlCodes.TryReadKey(ControlCodes.KeyPrefix + "bm90IGEga2V5", out _, out _, out _));
        Assert.Equal(ControlCodes.KeyCode(key), ControlCodes.KeyCode(ControlCodes.LoadKey(ControlCodes.SaveKey(key))));
        Assert.Equal(ControlCodes.Fingerprint(key),
                     ControlCodes.Fingerprint(ControlCodes.KeyCode(key)[ControlCodes.KeyPrefix.Length..]));
    }

    [Fact]
    public void ACodeWhoseTimeIsUpIsRefused()
    {
        var key = ControlCodes.NewKey();
        var mine = Configuration.Default();
        ControlCodes.TryReadKey(ControlCodes.KeyCode(key), out var pub, out _, out _);
        ControlCodes.Pair(mine, pub, string.Empty, string.Empty);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var code = ControlCodes.Create(key, "", ControlAreas.Who, Controller(), now - 120_000, now - 60_000);
        Assert.False(ControlCodes.TryApply(mine, code, out var note));
        Assert.Contains("time that code set is already up", note);
        Assert.True(ControlCodes.Paired(mine));
    }

    [Fact]
    public void PairingAgainWithTheSameKeyStillRefusesOldCodes()
    {
        var key = ControlCodes.NewKey();
        var (mine, _) = Paired(ControlAreas.All, ControlAreas.Who);
        ControlCodes.TryReadKey(ControlCodes.KeyCode(key), out var pub, out _, out _);
        ControlCodes.Pair(mine, pub, string.Empty, string.Empty);
        var code = ControlCodes.Create(key, "", ControlAreas.Who, Controller(), 1000);
        Assert.True(ControlCodes.TryApply(mine, code, out var note), note);

        ControlCodes.Release(mine);
        ControlCodes.Pair(mine, pub, string.Empty, string.Empty);
        Assert.False(ControlCodes.TryApply(mine, code, out _));

        // Another key starts afresh.
        var other = ControlCodes.NewKey();
        ControlCodes.Release(mine);
        ControlCodes.TryReadKey(ControlCodes.KeyCode(other), out var otherPub, out _, out _);
        ControlCodes.Pair(mine, otherPub, string.Empty, string.Empty);
        Assert.True(ControlCodes.TryApply(mine, ControlCodes.Create(other, "", ControlAreas.Who, Controller(), 1000), out note), note);
    }

    [Fact]
    public void KeysFromTheFirstLiveControlAreRefused()
    {
        Assert.False(ControlCodes.TryReadKey(ControlCodes.OldLiveKeyPrefix + "abc.def", out _, out _, out var error));
        Assert.Contains("older BoneCensor", error);
    }
}
