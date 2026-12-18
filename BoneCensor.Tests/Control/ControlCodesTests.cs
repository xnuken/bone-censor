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

    /// `mine` paired with `key`, through a pairing key made for `secret`.
    private static void PairWith(Configuration mine, Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters key,
                                 byte[] secret)
    {
        Assert.True(ControlCodes.TryReadKey(ControlCodes.KeyCode(key, secret), out var pub, out var s, out var box,
                                            out var error), error);
        ControlCodes.Pair(mine, pub, s, box, string.Empty);
    }

    private static string Code(Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters key, byte[] secret,
                               long issued, ControlAreas sent = ControlAreas.Who, long until = 0, string from = "")
        => ControlCodes.Create(key, from, sent, Controller(), issued, new[] { secret }, until);

    /// Paired with a fresh key, and the code that key made for these areas.
    private static (Configuration Mine, string Code) Paired(ControlAreas locked, ControlAreas sent, long issued = 1000)
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var mine = Configuration.Default();
        mine.Control.Locked = locked;
        PairWith(mine, key, secret);
        return (mine, Code(key, secret, issued, sent, from: "Boss"));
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
        var code = Code(ControlCodes.NewKey(), Convert.FromBase64String(mine.Control.ControllerSecret), 5000,
                        ControlAreas.All);

        Assert.False(ControlCodes.TryApply(mine, code, out var note));
        Assert.Contains("wasn't made by your controller", note);
        Assert.Equal(TargetFilter.EveryoneButMe, mine.Filter);
    }

    [Fact]
    public void ACodeMadeForSomeoneElseIsRefused()
    {
        // Two people the same controller controls: a code for one can't be
        // passed on to the other, nor one made for both after one was removed.
        var key = ControlCodes.NewKey();
        var (a, b) = (LiveControl.NewSecret(), LiveControl.NewSecret());
        var mine = Configuration.Default();
        PairWith(mine, key, b);

        Assert.False(ControlCodes.TryApply(mine, Code(key, a, 1000), out var note));
        Assert.Contains("wasn't made for you", note);

        var forBoth = ControlCodes.Create(key, "", ControlAreas.Who, Controller(), 2000, new[] { a, b });
        Assert.True(ControlCodes.TryApply(mine, forBoth, out note), note);
    }

    [Fact]
    public void ACodeFromFarInTheFutureIsRefused()
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var mine = Configuration.Default();
        PairWith(mine, key, secret);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.False(ControlCodes.TryApply(mine, Code(key, secret, now + 2 * ControlCodes.MaxFutureMs), out var note));
        Assert.Contains("clock", note);
        Assert.Equal(0, mine.Control.LastIssued);
        Assert.True(ControlCodes.TryApply(mine, Code(key, secret, now + 60_000), out note), note);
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
        var secret = LiveControl.NewSecret();
        var mine = Configuration.Default();
        PairWith(mine, key, secret);

        var older = Code(key, secret, 1000);
        var newer = Code(key, secret, 2000);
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
        var secret = LiveControl.NewSecret();
        var mine = Configuration.Default();
        PairWith(mine, key, secret);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(ControlCodes.TryApply(mine, Code(key, secret, now, until: now + 60_000), out var note), note);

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
        var secret = LiveControl.NewSecret();
        var mine = Configuration.Default();
        PairWith(mine, key, secret);

        var later = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000;
        Assert.True(ControlCodes.TryApply(mine, Code(key, secret, 1000, until: later), out var note), note);
        Assert.Equal(later, mine.Control.Until);
        Assert.True(ControlCodes.TryApply(mine, Code(key, secret, 2000), out note), note);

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
        var secret = LiveControl.NewSecret();
        Assert.False(ControlCodes.TryReadKey("BCCTRL1:abc.def", out _, out _, out _, out var error));
        Assert.Contains("control code", error);
        Assert.False(ControlCodes.TryReadKey(ControlCodes.LiveKeyPrefix + "bm90IGEga2V5", out _, out _, out _, out _));
        Assert.Equal(ControlCodes.KeyCode(key, secret),
                     ControlCodes.KeyCode(ControlCodes.LoadKey(ControlCodes.SaveKey(key)), secret));
        Assert.True(ControlCodes.TryReadKey(ControlCodes.KeyCode(key, secret), out var pub, out _, out _, out _));
        Assert.Equal(ControlCodes.Fingerprint(key), ControlCodes.Fingerprint(pub));

        var (mine, _) = Paired(ControlAreas.All, ControlAreas.Who);
        Assert.False(ControlCodes.TryApply(mine, ControlCodes.KeyCode(key, secret), out var note));
        Assert.Contains("pairing key, not a control code", note);
    }

    [Fact]
    public void ACodeWhoseTimeIsUpIsRefused()
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var mine = Configuration.Default();
        PairWith(mine, key, secret);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.False(ControlCodes.TryApply(mine, Code(key, secret, now - 120_000, until: now - 60_000), out var note));
        Assert.Contains("time that code set is already up", note);
        Assert.True(ControlCodes.Paired(mine));
    }

    [Fact]
    public void PairingAgainWithAKeyStillRefusesItsOldCodes()
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var mine = Configuration.Default();
        PairWith(mine, key, secret);
        var code = Code(key, secret, 1000);
        Assert.True(ControlCodes.TryApply(mine, code, out var note), note);

        ControlCodes.Release(mine);
        PairWith(mine, key, secret);
        Assert.False(ControlCodes.TryApply(mine, code, out _));

        // Another key starts afresh...
        var other = ControlCodes.NewKey();
        ControlCodes.Release(mine);
        PairWith(mine, other, secret);
        Assert.True(ControlCodes.TryApply(mine, Code(other, secret, 500), out note), note);

        // ...and going back to the first still refuses its old codes.
        ControlCodes.Release(mine);
        PairWith(mine, key, secret);
        Assert.False(ControlCodes.TryApply(mine, code, out _));
        Assert.True(ControlCodes.TryApply(mine, Code(key, secret, 1001), out note), note);
    }

    [Fact]
    public void KeysFromOlderBoneCensorsAreRefused()
    {
        foreach (var prefix in ControlCodes.OldKeyPrefixes)
        {
            Assert.False(ControlCodes.TryReadKey(prefix + "abc.def", out _, out _, out _, out var error));
            Assert.Contains("older BoneCensor", error);
        }
    }

    [Fact]
    public void APairingFromBeforeIsReleasedOnUpdate()
    {
        var cfg = Newtonsoft.Json.JsonConvert.DeserializeObject<Configuration>(
            """{ "Version": 4, "Control": { "ControllerKey": "abc", "ControllerName": "Boss", "ControllerSecret": "c2VjcmV0", "Live": true, "LastIssued": 5, "IssuedKey": "abc" } }""")!;
        Assert.True(cfg.Migrate());
        Assert.False(ControlCodes.Paired(cfg));
        Assert.False(cfg.Control.Live);
        Assert.Contains("Boss", cfg.Control.History[^1].What);
        Assert.Equal(5, cfg.Control.LastIssued);
    }
}
