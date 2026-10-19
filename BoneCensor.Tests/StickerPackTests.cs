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
        Assert.Equal(new[] { "001 b_side.png", "002 a.gif", "003 a.png" }, files);
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(r.Folder, "001 b_side.png")));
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
