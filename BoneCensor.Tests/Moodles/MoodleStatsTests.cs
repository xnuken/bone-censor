using System;
using System.IO;
using Xunit;

namespace BoneCensor.Tests;

public class MoodleStatsTests
{
    private static (MoodleStats Stats, Configuration Cfg) Make(string? folder = null)
    {
        var cfg = Configuration.Default();
        cfg.Moodles.Enabled = cfg.Moodles.ShowOnMe = cfg.Moodles.StatsOnMe = true;
        var cost = new FrameCost();
        return (new MoodleStats(cfg, cost, new EffectPainter(cost), folder), cfg);
    }

    private static string Value(MoodleStats s, string name)
        => s.Values().Find(v => v.Name == name).Value;

    [Fact]
    public void CountsPeopleAndRegionsOnceEach()
    {
        var (s, cfg) = Make();
        var chest = new CensorRule { Part = RulePart.Chest };
        var groin = new CensorRule { Part = RulePart.Genitals };

        for (var frame = 0; frame < 3; frame++)
        {
            s.Region("A One@World", chest);
            s.Region("A One@World", groin);
            s.Region("B Two@World", chest);
        }

        Assert.Equal("2", Value(s, "people"));
        Assert.Equal("2", Value(s, "people_session"));
        Assert.Equal("3", Value(s, "regions"));
        Assert.Equal("chest", Value(s, "part"));
        Assert.Equal("1", Value(s, "streak"));
        Assert.Equal("nobody", Value(s, "controller"));
        Assert.Equal("my own", Value(s, "profile"));

        s.NewSession();
        Assert.Equal("0", Value(s, "people_session"));
        Assert.Equal("2", Value(s, "people"));
    }

    [Fact]
    public void FillsPlaceholdersWithoutLettingValuesMakeTags()
    {
        var (s, _) = Make();
        var values = new System.Collections.Generic.List<(string, string, string)>
        {
            ("people", "12", ""),
            ("caption", "[color=red]boo[/color]", ""),
        };
        Assert.Equal("[color=43]12[/color] people, (color=red)boo(/color), {nope}",
                     s.Fill("[color=43]{people}[/color] people, {caption}, {nope}", values));
    }

    [Theory]
    [InlineData(5, "5s")]
    [InlineData(125, "2m")]
    [InlineData(3 * 3600 + 7 * 60, "3h 07m")]
    public void Durations(double seconds, string shown) => Assert.Equal(shown, MoodleStats.Duration(seconds));

    [Fact]
    public void KeepsTodayAcrossReloadsWithoutNames()
    {
        var dir = Directory.CreateTempSubdirectory("bonecensor-stats").FullName;
        try
        {
            var (s, _) = Make(dir);
            s.Region("Secret Name@World", new CensorRule());
            s.Save();

            var json = File.ReadAllText(Path.Combine(dir, "moodle-stats.json"));
            Assert.DoesNotContain("Secret", json);
            Assert.DoesNotContain("Key", json);

            var (again, _) = Make(dir);
            Assert.Equal("1", Value(again, "people"));
            Assert.Equal("0", Value(again, "people_session"));

            // The key wasn't kept, so the same person counts again.
            again.Region("Secret Name@World", new CensorRule());
            Assert.Equal("2", Value(again, "people"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public class MoodleStatsSavingTests
{
    [Fact]
    public void SavingLeavesNoTemporaryFileBehind()
    {
        var dir = Directory.CreateTempSubdirectory("bonecensor-stats").FullName;
        try
        {
            var cfg = Configuration.Default();
            cfg.Moodles.Enabled = cfg.Moodles.ShowOnMe = cfg.Moodles.StatsOnMe = true;
            var cost = new FrameCost();
            var s = new MoodleStats(cfg, cost, new EffectPainter(cost), dir);
            s.Region("A@B", new CensorRule());
            s.Save();
            s.Region("C@D", new CensorRule());
            s.Save();

            Assert.Equal(new[] { "moodle-stats.json" }, Array.ConvertAll(Directory.GetFiles(dir), Path.GetFileName));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
