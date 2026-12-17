using System.Collections.Generic;
using Xunit;

namespace BoneCensor.Tests;

public class MoodleMatchTests
{
    [Theory]
    [InlineData("[color=red]Censored[/color]", "Censored")]
    [InlineData("[glow=7][i]Very  Shy[/i][/glow]", "Very Shy")]
    [InlineData("  Plain  ", "Plain")]
    [InlineData("[b]not a moodle tag[/b]", "[b]not a moodle tag[/b]")]
    [InlineData(null, "")]
    public void PlainDropsMoodlesFormatting(string? title, string plain)
        => Assert.Equal(plain, MoodleMatch.Plain(title));

    [Fact]
    public void TitlesMatchWithoutFormattingOrCase()
    {
        Assert.True(MoodleMatch.Same("[color=43]Censor Me[/color]", "censor me"));
        Assert.False(MoodleMatch.Same("Censor Me", "Censor Me Not"));
        Assert.False(MoodleMatch.Same("", ""));
    }

    [Fact]
    public void AnyFindsOneWantedAmongThoseShowing()
    {
        var showing = new[] { "Sleepy", "[color=red]Shy[/color]" };
        Assert.True(MoodleMatch.Any(showing, new List<string> { "shy" }));
        Assert.False(MoodleMatch.Any(showing, new List<string> { "Bold" }));
        Assert.False(MoodleMatch.Any(showing, new List<string>()));
        Assert.False(MoodleMatch.Any(showing, null));
    }

    [Theory]
    // filter, censor moodle, skip moodle -> censored
    [InlineData(true,  false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true,  false, true)]   // a censoring moodle wins over the filter
    [InlineData(true,  false, true,  false)]  // a skipping one leaves them out
    [InlineData(true,  true,  true,  true)]   // both: censored
    [InlineData(false, false, true,  false)]
    public void Decide(bool byFilter, bool censor, bool skip, bool censored)
        => Assert.Equal(censored, MoodleMatch.Decide(byFilter, censor, skip));

    [Fact]
    public void CleanKeepsPlainUniqueClippedTitles()
    {
        var many = new List<string> { "[color=1]A[/color]", "a", " ", "B", new string('x', 200) };
        for (var i = 0; i < 50; i++) many.Add($"T{i}");

        var clean = MoodleMatch.Clean(many);
        Assert.Equal("A", clean[0]);
        Assert.Equal("B", clean[1]);
        Assert.Equal(MoodleMatch.MaxTitleLength, clean[2].Length);
        Assert.Equal(MoodleMatch.MaxTitles, clean.Count);
        Assert.Empty(MoodleMatch.Clean(null));
    }
}

public class MoodleSettingsTests
{
    [Fact]
    public void MoodlesAreOffByDefault()
    {
        var cfg = Configuration.Default();
        Assert.False(cfg.Moodles.Enabled);
        Assert.False(cfg.Moodles.ShowOnMe);
        Assert.Empty(cfg.MoodlesCensor);
        Assert.Empty(cfg.MoodlesSkip);
    }

    [Fact]
    public void ProfilesKeepWhoIsCensoredByMoodle()
    {
        var cfg = Configuration.Default();
        cfg.MoodlesCensor.Add("Shy");
        var p = Profiles.Capture(cfg, "Shy ones");

        cfg.MoodlesCensor.Clear();
        Profiles.Restore(cfg, p, ControlAreas.All);
        Assert.Equal(new[] { "Shy" }, cfg.MoodlesCensor);
    }

    [Fact]
    public void AProfileSavedBeforeMoodlesLoadsWithEmptyLists()
    {
        var json = """{"Who":{"Filter":2,"NameList":["A"]}}""";
        var p = Newtonsoft.Json.JsonConvert.DeserializeObject<Profile>(json, StyleShare.Settings)!;
        var cfg = Configuration.Default();
        p.Who.ApplyTo(cfg);
        Assert.Empty(cfg.MoodlesCensor);
        Assert.Empty(cfg.MoodlesSkip);
    }
}
