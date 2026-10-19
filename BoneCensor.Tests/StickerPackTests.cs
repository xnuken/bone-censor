using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Xunit;

namespace BoneCensor.Tests;

public class StickerPackTests : IDisposable
{
    private static readonly byte[] Png = { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 1, 2, 3 };
    private static readonly byte[] Gif = "GIF89a..."u8.ToArray();
    private static readonly byte[] Webp = "RIFF....WEBP"u8.ToArray();

    private readonly string dir = Path.Combine(Path.GetTempPath(), "bonecensor-pack-" + Guid.NewGuid().ToString("N"));

    public StickerPackTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, true);

    private static string Url(string mime, byte[] b) => $"data:{mime};base64,{Convert.ToBase64String(b)}";

    private string WritePack(string? name, params object?[] stickers)
    {
        var path = Path.Combine(dir, "pack.pstp");
        File.WriteAllText(path, JsonConvert.SerializeObject(new { _name = name, _stickers = stickers, _enabled = true }));
        return path;
    }

    [Fact]
    public void WritesEachImageInPackOrder()
    {
        var pack = WritePack("My: pack",
            new { name = "b/side", url = Url("image/png", Png), chance = 1 },
            new { name = "a", url = Url("image/gif", Gif) },
            new { name = "a", url = Url("image/png", Png) });

        var r = StickerPack.Import(pack, Path.Combine(dir, "out"));

        Assert.Equal(3, r.Written);
        Assert.Equal(0, r.Skipped);
        Assert.Equal("My: pack", r.Name);
        Assert.Equal("My_ pack", Path.GetFileName(r.Folder));
        var files = Directory.GetFiles(r.Folder).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { "001 b_side.png", "002 a.gif", "003 a.png", StickerPack.SidecarName }, files);
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(r.Folder, "001 b_side.png")));
    }

    [Fact]
    public void ChanceAndPartsGoInTheSidecar()
    {
        var pack = WritePack("parts",
            new { name = "face", url = Url("image/png", Png), chance = 0.25,
                  klasses = new object?[] { new { key = "FACEFEMALE", index = 12 }, new { key = (string?)null, index = -1 }, null } },
            new { name = "keyed", url = Url("image/png", Png),
                  klasses = new[] { new { key = "BELLYCOVERED" } } },
            new { name = "plain", url = Url("image/png", Png) });

        var r = StickerPack.Import(pack, dir);
        var side = StickerPack.ReadSidecar(r.Folder);

        Assert.Equal(0.25f, side["001 face.png"].Chance);
        Assert.Equal(PartFit.Both(BodyParts.FaceFeminine), side["001 face.png"].Fit);
        Assert.Equal(new PartFit(BodyParts.None, BodyParts.Belly), side["002 keyed.png"].Fit);
        Assert.Equal(1f, side["003 plain.png"].Chance);
        Assert.Equal(PartFit.None, side["003 plain.png"].Fit);
    }

    [Fact]
    public void OldSidecarsCountTheirPartsAsBoth()
    {
        File.WriteAllText(Path.Combine(dir, StickerPack.SidecarName),
                          """{ "stickers": { "a.png": { "chance": 0.5, "parts": 256 } } }""");
        var a = StickerPack.ReadSidecar(dir)["a.png"];
        Assert.Equal(PartFit.Both(BodyParts.Belly), a.Fit);
        Assert.False(a.Off);
    }

    [Fact]
    public void SidecarWritesRoundTrip()
    {
        var entries = new System.Collections.Generic.Dictionary<string, StickerPack.SidecarEntry>
        {
            ["a.png"] = new() { Chance = 0.25f, Fit = new PartFit(BodyParts.Feet, BodyParts.None), Off = true },
        };

        StickerPack.WriteSidecar(dir, entries);
        var a = StickerPack.ReadSidecar(dir)["a.png"];
        Assert.Equal(0.25f, a.Chance);
        Assert.Equal(new PartFit(BodyParts.Feet, BodyParts.None), a.Fit);
        Assert.True(a.Off);
    }

    [Fact]
    public void UpdatingAPackReplacesItAndKeepsWhatWasTurnedOff()
    {
        var root = Path.Combine(dir, "packs");
        var pack = WritePack("same", new { name = "a", url = Url("image/png", Png) },
                                     new { name = "b", url = Url("image/png", Png) });
        var first = StickerPack.Import(pack, root);
        Assert.Equal("same", StickerPack.PeekFolderName(pack));

        var side = StickerPack.ReadSidecar(first.Folder);
        side["002 b.png"].Off = true;
        StickerPack.WriteSidecar(first.Folder, side);
        File.WriteAllText(Path.Combine(first.Folder, "stale.png"), "old");

        pack = WritePack("same", new { name = "a", url = Url("image/png", Png), chance = 0.5 },
                                 new { name = "b", url = Url("image/png", Png) });
        var second = StickerPack.Import(pack, root, replace: true);

        Assert.Equal(first.Folder, second.Folder);
        Assert.Single(StickerPack.List(root));
        Assert.False(File.Exists(Path.Combine(second.Folder, "stale.png")));
        var now = StickerPack.ReadSidecar(second.Folder);
        Assert.Equal(0.5f, now["001 a.png"].Chance);
        Assert.True(now["002 b.png"].Off);

        // Without replace it's a copy beside it.
        Assert.Equal("same (2)", Path.GetFileName(StickerPack.Import(pack, root).Folder));
    }

    [Fact]
    public void AFailedUpdateLeavesTheOldPack()
    {
        var root = Path.Combine(dir, "packs");
        var first = StickerPack.Import(WritePack("keep", new { name = "a", url = Url("image/png", Png) }), root);

        var broken = WritePack("keep", new { name = "webp", url = Url("image/webp", Webp) });
        Assert.Throws<InvalidDataException>(() => StickerPack.Import(broken, root, replace: true));

        Assert.True(File.Exists(Path.Combine(first.Folder, "001 a.png")));
        Assert.Single(StickerPack.List(root));
        Assert.Single(Directory.GetDirectories(root));
    }

    [Fact]
    public void BrokenSidecarIsIgnored()
    {
        File.WriteAllText(Path.Combine(dir, StickerPack.SidecarName), "{ not json");
        Assert.Empty(StickerPack.ReadSidecar(dir));
        Assert.Empty(StickerPack.ReadSidecar(Path.Combine(dir, "missing")));
    }

    [Fact]
    public void ListsAndDeletesPacks()
    {
        var root = Path.Combine(dir, "packs");
        var pack = WritePack("one", new { name = "a", url = Url("image/png", Png) });
        var r = StickerPack.Import(pack, root);

        var listed = Assert.Single(StickerPack.List(root));
        Assert.Equal("one", listed.Name);
        Assert.Equal(1, listed.Images);

        Assert.Throws<InvalidOperationException>(() => StickerPack.Delete(root, root));
        Assert.Throws<InvalidOperationException>(() => StickerPack.Delete(dir, root));
        StickerPack.Delete(r.Folder, root);
        Assert.Empty(StickerPack.List(root));
    }

    [Fact]
    public void TypeComesFromTheBytesNotTheUrl()
    {
        var pack = WritePack("x",
            new { name = "lies", url = Url("image/png", Gif) },
            new { name = "webp", url = Url("image/webp", Webp) },
            new { name = "remote", url = "https://example.com/a.png" },
            new { name = "nothing", url = (string?)null });

        var r = StickerPack.Import(pack, dir);

        Assert.Equal(1, r.Written);
        Assert.Equal(3, r.Skipped);
        Assert.True(File.Exists(Path.Combine(r.Folder, "001 lies.gif")));
    }

    [Fact]
    public void ImportingTwiceMakesASecondFolder()
    {
        var pack = WritePack("same", new { name = "a", url = Url("image/png", Png) });

        var first = StickerPack.Import(pack, dir);
        var second = StickerPack.Import(pack, dir);

        Assert.Equal("same", Path.GetFileName(first.Folder));
        Assert.Equal("same (2)", Path.GetFileName(second.Folder));
    }

    [Fact]
    public void PackWithoutImagesFailsAndLeavesNoFolder()
    {
        var pack = WritePack("empty", new { name = "webp", url = Url("image/webp", Webp) });

        Assert.Throws<InvalidDataException>(() => StickerPack.Import(pack, Path.Combine(dir, "out")));
        Assert.False(Directory.Exists(Path.Combine(dir, "out", "empty")));
    }

    [Theory]
    [InlineData("  trailing dots... ", "trailing dots")]
    [InlineData("a<b>c|d?e*f\"g", "a_b_c_d_e_f_g")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void SafeNameWorksOnWindows(string? input, string expected) =>
        Assert.Equal(expected, StickerPack.SafeName(input));
}
