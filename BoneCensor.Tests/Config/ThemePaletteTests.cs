using System;
using System.Linq;
using System.IO;
using System.Numerics;
using Newtonsoft.Json;
using Xunit;

namespace BoneCensor.Tests;

public class ThemePaletteTests
{
    private static void Readable(Palette p, string what, bool accent)
    {
        // Text on the surfaces it sits on, the quieter text steps, and the accent.
        foreach (var surface in new[] { p.Ink, p.Ink1, p.Ink2, p.Ink3 })
        {
            Assert.True(Palette.Contrast(p.Paper, surface) >= 7f, $"{what}: paper {Palette.Contrast(p.Paper, surface):F1}");
            Assert.True(Palette.Contrast(p.Paper2, surface) >= 4.5f, $"{what}: paper2 {Palette.Contrast(p.Paper2, surface):F1}");
        }

        Assert.True(Palette.Contrast(p.Paper3, p.Ink2) >= 2.8f, $"{what}: paper3");
        // A custom theme's accent is the user's own choice.
        if (accent) Assert.True(Palette.Contrast(p.Signal, p.Ink2) >= 3f, $"{what}: accent");
    }

    [Fact]
    public void BuiltInThemesAreReadable()
    {
        foreach (var (id, _, palette) in Palette.BuiltIn) Readable(palette, id, true);
    }

    [Fact]
    public void DerivedThemesAreReadable()
    {
        foreach (var bg in new[]
                 {
                     new Vector3(0.082f, 0.075f, 0.11f), Vector3.Zero, new Vector3(0.06f, 0.12f, 0.19f),
                     new Vector3(0.16f, 0.1f, 0.1f), new Vector3(0.94f, 0.94f, 0.91f), Vector3.One, new Vector3(0.85f, 0.89f, 0.94f),
                 })
            Readable(Palette.Derive(bg, new Vector3(1f, 0.29f, 0.17f)), bg.ToString(), false);
    }

    [Fact]
    public void ThemeFilesRoundTripAndFallBack()
    {
        var (name, p) = Palette.FromJson(Palette.BuiltIn[1].Palette.ToJson("Mine"));
        Assert.Equal("Mine", name);
        Assert.Equal(Palette.BuiltIn[1].Palette, p);

        // Missing and malformed tokens are the default theme's.
        var (_, partial) = Palette.FromJson("""{"signal": "#00ff00", "paper": "banana"}""");
        Assert.Equal(new Vector4(0f, 1f, 0f, 1f), partial.Signal);
        Assert.Equal(Palette.Redaction.Paper, partial.Paper);
        Assert.Equal(Palette.Redaction.Ink, partial.Ink);
        Assert.Equal(Palette.BuiltIn[4].Palette, Palette.FromJson("""{"light": true}""").Palette);
        Assert.Throws<JsonReaderException>(() => Palette.FromJson("not json"));
    }

    [Fact]
    public void UnknownNamesAreTheDefault()
    {
        var bg = new Vector3(0.1f, 0.1f, 0.1f);
        Assert.Equal(Palette.Redaction, Palette.Resolve("gone", bg, bg, null));
        Assert.Equal(Palette.Redaction, Palette.Resolve("file:no-such-theme", bg, bg, Path.GetTempPath()));
        Assert.Equal(Palette.BuiltIn[2].Palette, Palette.Resolve("amber", bg, bg, null));
    }

    /// A theme file dropped in the folder is listed and used; a path in the name can't reach outside it.
    [Fact]
    public void ThemeFilesInTheFolderAreListedAndUsed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "boneCensorThemes" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "mine.json"), Palette.BuiltIn[3].Palette.ToJson("My cold one"));
            File.WriteAllText(Path.Combine(dir, "broken.json"), "nope");
            var all = Palette.Available(dir);
            Assert.Contains(("file:mine", "My cold one"), all);
            Assert.Contains(("file:broken", "broken"), all);
            Assert.Equal("custom", all[^1].Id);
            var bg = new Vector3(0.1f, 0.1f, 0.1f);
            Assert.Equal(Palette.BuiltIn[3].Palette, Palette.Resolve("file:mine", bg, bg, dir));
            Assert.Equal(Palette.Redaction, Palette.Resolve("file:broken", bg, bg, dir));
            Assert.Equal(Palette.Redaction, Palette.Resolve("file:../mine", bg, bg, Path.Combine(dir, "sub")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// Older settings, saved before the look existed, load with the default look.
    [Fact]
    public void OlderSettingsGetTheDefaultLook()
    {
        var c = JsonConvert.DeserializeObject<Configuration>("""{"Version": 3, "Enabled": true}""")!;
        Assert.Equal("redaction", c.Theme);
        Assert.Equal(TitleFont.Serif, c.TitleFont);
        Assert.Equal(LabelFont.MartianMono, c.LabelFont);
        Assert.Equal(TextFont.Dalamud, c.TextFont);
        Assert.Equal(RevealMode.Ascii, c.Reveal);
    }
}

public class RevealTests
{
    /// The title is block characters at first, the same length, and itself when it's done.
    [Fact]
    public void TheTitleResolvesOutOfBlocks()
    {
        const string word = "Where it covers";
        Assert.Equal(Blocks(word), Reveal.Scramble(word, 0f, 0));
        var mid = Reveal.Scramble(word, 0.5f, 7);
        Assert.Equal(word.Length, mid.Length);
        Assert.NotEqual(word, mid);
        Assert.Equal(2, mid.Count(c => c == ' '));
        Assert.StartsWith(word[..4], mid);
        Assert.Equal(word, Reveal.Scramble(word, 1f, 0));
    }

    private static string Blocks(string s) => string.Concat(s.Select(c => c is ' ' ? ' ' : '░'));

    /// The rule is `n` characters at every point, and a plain line when it's done.
    [Fact]
    public void TheRuleIsAlwaysAsWideAsItsRow()
    {
        for (var step = 0; step <= 10; step++)
        {
            var (line, head, pad) = Reveal.RuleAt(40, step / 10f);
            Assert.Equal(40, line.Length + head.Length + pad.Length);
        }

        Assert.Equal(new string('─', 40), Reveal.RuleAt(40, 1f).Line);
    }

    [Fact]
    public void TheTokensMatchScreenCensorsCopy()
    {
        // screen-censor's assets/tokens.json is the source of truth; its checkout sits next to this one.
        // Tests run from BoneCensor.Tests/bin/<config>/<tfm>, so walk up to the repo's parent.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var theirs = Path.Combine(dir.FullName, "screen-censor", "assets", "tokens.json");
            if (!File.Exists(theirs)) continue;
            var ours = Path.Combine(dir.FullName, "bone-censor", "BoneCensor", "UI", "Theme", "tokens.json");
            Assert.True(File.Exists(ours), "the plugin's copy wasn't found");
            Assert.True(File.ReadAllText(theirs) == File.ReadAllText(ours), "run screen-censor's tools/sync-tokens.sh");
            return;
        }
    }

    [Fact]
    public void TheTokensHoldEveryBuiltInTheme()
    {
        Assert.Equal(new[] { "redaction", "phosphor", "amber", "cold", "paper" }, Palette.BuiltIn.Select(t => t.Id));
        Assert.Equal(0.65f, (float)Palette.Tokens["reveal"]!["title"]!);
    }
}
