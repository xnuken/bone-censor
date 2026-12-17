using System.Collections.Generic;
using Xunit;

namespace BoneCensor.Tests;

public class StylePresetsTests
{
    public static IEnumerable<object[]> Presets()
    {
        foreach (var p in StylePresets.All) yield return new object[] { p.Name };
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void EveryPresetStartsWithALayerThatCoversTheWholeRegion(string name)
    {
        var layers = Find(name).Make();
        Assert.NotEmpty(layers);

        // The bottom layer is what stays if everything over it lets light
        // through, so it alone has to hide the skin.
        var bottom = layers[0];
        Assert.True(bottom.Enabled);
        Assert.Contains(bottom.Kind, new[]
        {
            EffectKind.Blur, EffectKind.Pixelate, EffectKind.Box, EffectKind.Mosaic, EffectKind.Ascii,
            EffectKind.Halftone, EffectKind.Crystallize, EffectKind.Frosted, EffectKind.Thermal, EffectKind.Crt,
        });
        Assert.True(bottom.Size >= 1f);
        Assert.Equal(1f, bottom.Opacity);
        Assert.Equal(LayerShape.Region, bottom.Shape);
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void EveryPresetHandsOutNewLayers(string name)
    {
        var p = Find(name);
        var a = p.Make();
        var b = p.Make();
        Assert.NotSame(a, b);
        for (var i = 0; i < a.Count; i++) Assert.NotSame(a[i], b[i]);
    }

    [Fact]
    public void NamesAreUnique()
    {
        var names = new HashSet<string>();
        foreach (var p in StylePresets.All) Assert.True(names.Add(p.Name), p.Name);
    }

    private static StylePresets.Preset Find(string name)
        => System.Array.Find(StylePresets.All, p => p.Name == name);
}
