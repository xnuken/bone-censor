using System;
using System.Linq;
using System.Numerics;
using Newtonsoft.Json;
using Xunit;

namespace BoneCensor.Tests;

public class ConfigurationTests
{
    /// A v2 config as it was saved before effect stacks: one mode per rule
    /// and the paint settings shared at the top.
    private const string V2 = """
    {
      "Version": 2,
      "BlurStrength": 7.5,
      "Tint": { "X": 0.1, "Y": 0.2, "Z": 0.3, "W": 0.4 },
      "NoiseOpacity": 0.3,
      "SolidColor": 4278190335,
      "MosaicCell": 20.0,
      "MosaicGridAlpha": 0.5,
      "Rules": [
        { "Name": "Blurred", "Mode": 0 },
        { "Name": "Mosaic", "Mode": 1 },
        { "Name": "Solid", "Mode": 2 },
        { "Name": "Sticker", "Mode": 3, "StickerPath": "C:\\stickers\\a.png" }
      ]
    }
    """;

    [Fact]
    public void V2RulesBecomeEffectStacks()
    {
        var cfg = JsonConvert.DeserializeObject<Configuration>(V2)!;

        Assert.True(cfg.Migrate());
        Assert.Equal(Configuration.CurrentVersion, cfg.Version);

        // The old shared blur is the default stack; blur rules use it.
        var blur = Assert.Single(cfg.DefaultEffects);
        Assert.Equal(EffectKind.Blur, blur.Kind);
        Assert.Equal(7.5f, blur.BlurStrength);
        Assert.Equal(new Vector4(0.1f, 0.2f, 0.3f, 0.4f), blur.Tint);
        Assert.Equal(0.3f, blur.Grain, 4);
        Assert.Empty(cfg.Rules[0].Effects);

        var mosaic = Assert.Single(cfg.Rules[1].Effects);
        Assert.Equal(EffectKind.Mosaic, mosaic.Kind);
        Assert.Equal(20f, mosaic.CellSize);
        Assert.Equal(0.5f, mosaic.GridAlpha);

        // SolidColor was packed ABGR: 0xFF0000FF is opaque red.
        var box = Assert.Single(cfg.Rules[2].Effects);
        Assert.Equal(EffectKind.Box, box.Kind);
        Assert.Equal(new Vector4(1f, 0f, 0f, 1f), box.Color);

        var sticker = Assert.Single(cfg.Rules[3].Effects);
        Assert.Equal(EffectKind.Sticker, sticker.Kind);
        Assert.Equal(@"C:\stickers\a.png", sticker.Path);
    }

    [Fact]
    public void MigratingTwiceChangesNothing()
    {
        var cfg = JsonConvert.DeserializeObject<Configuration>(V2)!;
        cfg.Migrate();
        var before = JsonConvert.SerializeObject(cfg);

        Assert.False(cfg.Migrate());
        Assert.Equal(before, JsonConvert.SerializeObject(cfg));
    }

    [Fact]
    public void V1CensorSelfFoldsIntoTheFilter()
    {
        var cfg = JsonConvert.DeserializeObject<Configuration>("""{ "Version": 1, "Filter": 1, "CensorSelf": true }""")!;
        cfg.Migrate();

        Assert.Equal(TargetFilter.Everyone, cfg.Filter);
        Assert.False(cfg.CensorSelf);
    }

    [Fact]
    public void SavedConfigLoadsBackWithoutDuplicatedLists()
    {
        // Newtonsoft appends to lists a field initialiser already filled, so
        // every list must start empty. A round trip shows it.
        var cfg = Configuration.Default();
        cfg.Styles.Add(new CensorStyle { Name = "S", Effects = { CensorEffect.Create(EffectKind.Bars) } });
        cfg.Rules[0].Effects.Add(CensorEffect.Create(EffectKind.Text));

        var back = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(cfg))!;

        Assert.False(back.Migrate());
        Assert.Single(back.DefaultEffects);
        Assert.Single(Assert.Single(back.Styles).Effects);
        Assert.Equal(cfg.Rules.Count, back.Rules.Count);
        Assert.Single(back.Rules[0].Effects);
        Assert.Empty(back.Rules[1].Effects);
    }

    [Fact]
    public void EffectsForFallsBackFromRuleToStyleToDefault()
    {
        var cfg = Configuration.Default();
        var rule = cfg.Rules[0];
        var style = new CensorStyle { Effects = { CensorEffect.Create(EffectKind.Noise) } };
        cfg.Styles.Add(style);

        Assert.Same(cfg.DefaultEffects, cfg.EffectsFor(rule));

        rule.StyleId = style.Id;
        Assert.Same(style.Effects, cfg.EffectsFor(rule));

        rule.Effects.Add(new CensorEffect());
        Assert.Same(rule.Effects, cfg.EffectsFor(rule));

        // A deleted style means the default again.
        rule.Effects.Clear();
        cfg.Styles.Clear();
        Assert.Same(cfg.DefaultEffects, cfg.EffectsFor(rule));
    }

    [Fact]
    public void NewLayerFieldsDefaultWhenMissingFromOlderSaves()
    {
        var e = JsonConvert.DeserializeObject<CensorEffect>("""{ "Kind": 8 }""")!;

        Assert.Equal(EffectKind.Pixelate, e.Kind);
        Assert.True(e.Smooth);
        Assert.False(e.PinGrid);
        Assert.Equal(0f, e.Feather);
        Assert.Equal(5, e.Rows);
    }

    [Fact]
    public void APairingFromBeforeV5IsReleasedButKeepsRefusingOldCodes()
    {
        var cfg = JsonConvert.DeserializeObject<Configuration>(
            """{ "Version": 3, "Control": { "ControllerKey": "abc", "ControllerSecret": "c2VjcmV0", "Live": true, "LastIssued": 5 } }""")!;
        Assert.True(cfg.Migrate());

        Assert.False(ControlCodes.Paired(cfg));
        Assert.Equal("", cfg.Control.ControllerSecret);
        Assert.False(cfg.Control.Live);
        Assert.Equal("abc", cfg.Control.IssuedKey);
        Assert.Equal(5, cfg.Control.LastIssued);
        Assert.Contains("new pairing key", cfg.Control.History[^1].What);
    }
}
