using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;
using Xunit;

namespace BoneCensor.Tests;

public class StyleShareTests
{
    [Fact]
    public void ExportThenImportGivesTheSameLayers()
    {
        var layers = new List<CensorEffect>
        {
            new() { Kind = EffectKind.Pixelate, CellSize = 9f, Feather = 0.3f, PinGrid = true },
            new() { Kind = EffectKind.Text, Wall = true, Text = "A\nB", Rows = 7, ShadowOffset = new Vector2(0.1f, -0.2f) },
        };

        var text = StyleShare.Export("Mine", layers);
        Assert.StartsWith(StyleShare.Prefix, text);

        Assert.True(StyleShare.TryImport(text, out var style, out var error), error);
        Assert.Equal("Mine", style.Name);
        Assert.NotEqual(Guid.Empty, style.Id);
        Assert.Equal(JsonConvert.SerializeObject(layers), JsonConvert.SerializeObject(style.Effects));
    }

    [Fact]
    public void ImportGivesAFreshIdEveryTime()
    {
        var text = StyleShare.Export("x", new List<CensorEffect> { new() });
        StyleShare.TryImport(text, out var a, out _);
        StyleShare.TryImport(text, out var b, out _);
        Assert.NotEqual(a.Id, b.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("BCS1:")]
    [InlineData("BCS1:not base64!!")]
    [InlineData("BCS1:AAAA")]
    public void GarbageIsRefusedWithAReason(string? text)
    {
        Assert.False(StyleShare.TryImport(text, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void AStyleWithoutLayersIsRefused()
    {
        Assert.False(StyleShare.TryImport(StyleShare.Export("empty", new List<CensorEffect>()), out _, out _));
    }

    [Fact]
    public void BadNumbersEnumsAndHugeTextAreMadeSafe()
    {
        var json = """
        { "Name": "evil", "Effects": [
          { "Kind": 99, "Opacity": "NaN", "Feather": "Infinity", "Shape": 42, "Cycle": -3,
            "Tint": { "X": "NaN", "Y": 0, "Z": 0, "W": 1 }, "Text": "TEXT", "Path": null } ] }
        """.Replace("TEXT", new string('x', 10000));

        Assert.True(StyleShare.TryImport(Pack(json), out var style, out var error), error);
        var e = Assert.Single(style.Effects);
        var fresh = new CensorEffect();

        Assert.Equal(fresh.Kind, e.Kind);
        Assert.Equal(fresh.Opacity, e.Opacity);
        Assert.Equal(fresh.Feather, e.Feather);
        Assert.Equal(fresh.Shape, e.Shape);
        Assert.Equal(fresh.Cycle, e.Cycle);
        Assert.Equal(fresh.Tint, e.Tint);
        Assert.Equal(StyleShare.MaxText, e.Text.Length);
        Assert.Equal(string.Empty, e.Path);
    }

    [Fact]
    public void LayerCountIsCapped()
    {
        var many = Enumerable.Range(0, 100).Select(_ => new CensorEffect()).ToList();
        Assert.True(StyleShare.TryImport(StyleShare.Export("many", many), out var style, out _));
        Assert.Equal(StyleShare.MaxLayers, style.Effects.Count);
    }

    [Fact]
    public void ADeflateBombIsRefused()
    {
        Assert.False(StyleShare.TryImport(Pack(new string(' ', 4 * 1024 * 1024)), out _, out var error));
        Assert.Contains("too large", error);
    }

    private static string Pack(string json)
    {
        using var buffer = new MemoryStream();
        using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(json));
        return StyleShare.Prefix + Convert.ToBase64String(buffer.ToArray());
    }

    [Theory]
    [InlineData(@"\\server\share\x.png")]
    [InlineData("//server/share/x.png")]
    [InlineData(@"\\?\UNC\server\share\x.png")]
    [InlineData(@"\??\UNC\server\share\x.png")]
    [InlineData("file://server/share/x.png")]
    public void SharedStickerPathsCantNameANetworkLocation(string path)
    {
        var e = StyleShare.Sanitise(new CensorEffect { Kind = EffectKind.Sticker, Path = path });
        Assert.Equal("", e.Path);
    }

    [Theory]
    [InlineData("stickers/pack/001 a.png")]
    [InlineData(@"C:\Users\me\Pictures\a.png")]
    [InlineData("/home/me/a.png")]
    public void SharedStickerPathsOnThisPcStay(string path)
    {
        Assert.Equal(path, StyleShare.Sanitise(new CensorEffect { Kind = EffectKind.Sticker, Path = path }).Path);
    }
}
