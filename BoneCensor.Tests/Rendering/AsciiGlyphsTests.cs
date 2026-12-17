using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace BoneCensor.Tests;

public class AsciiGlyphsTests
{
    [Fact]
    public void GlyphsGoFromEmptyToFull()
    {
        var cover = AsciiGlyphs.Coverage();
        Assert.Equal(0, cover[0]);
        for (var i = 1; i < cover.Length; i++) Assert.True(cover[i] >= cover[i - 1], AsciiGlyphs.Ramp);
        Assert.Equal(' ', AsciiGlyphs.Ramp[0]);
    }

    [Fact]
    public void AtlasHoldsEveryGlyphInARow()
    {
        var atlas = AsciiGlyphs.Atlas();
        Assert.Equal(AsciiGlyphs.AtlasWidth * AsciiGlyphs.Size, atlas.Length);

        var cover = AsciiGlyphs.Coverage();
        for (var g = 0; g < AsciiGlyphs.Count; g++)
        {
            var ink = 0;
            for (var y = 0; y < AsciiGlyphs.Size; y++)
            for (var x = 0; x < AsciiGlyphs.Size; x++)
                if (atlas[y * AsciiGlyphs.AtlasWidth + g * AsciiGlyphs.Size + x] == 255) ink++;
            Assert.Equal(cover[g], ink);
        }
    }

    // The shader indexes the atlas by a count it can't read from C#.
    [Fact]
    public void ShaderKnowsHowManyGlyphsThereAre()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BoneCensor.slnx"))) dir = dir.Parent;
        var src = File.ReadAllText(Path.Combine(dir!.FullName, "BoneCensor", "Rendering", "Gpu", "shapes.hlsl"));

        var m = Regex.Match(src, @"#define GLYPHS ([0-9.]+)");
        Assert.True(m.Success);
        Assert.Equal(AsciiGlyphs.Count, (int)double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    // ps_screen picks its look by Mode = kind - Ascii, in this order.
    [Fact]
    public void ShaderModesFollowTheKinds()
    {
        Assert.Equal(7, EffectKind.Crt - EffectKind.Ascii);
        Assert.True(new CensorEffect { Kind = EffectKind.Ascii }.ReadsImage);
        Assert.False(new CensorEffect { Kind = EffectKind.Silhouette }.ReadsImage);
    }
}
