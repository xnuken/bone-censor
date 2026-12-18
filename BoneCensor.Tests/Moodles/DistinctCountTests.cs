using System;
using System.IO;
using Xunit;

namespace BoneCensor.Tests;

public class DistinctCountTests
{
    private static ulong H(int i)
    {
        // A well-mixed 64-bit hash of i (splitmix64), as HMAC output would be.
        var z = (ulong)i + 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(10, 0)]
    [InlineData(100, 3)]
    [InlineData(1000, 30)]
    [InlineData(20000, 650)]
    public void CountsCloseToTheTruth(int n, int within)
    {
        var c = new DistinctCount(12);
        for (var i = 0; i < n; i++) c.Add(H(i));
        Assert.InRange(c.Count(), n - within, n + within);
    }

    [Fact]
    public void AddingTheSameThingAgainChangesNothing()
    {
        var c = new DistinctCount(12);
        for (var round = 0; round < 5; round++)
            for (var i = 0; i < 50; i++) c.Add(H(i));
        Assert.Equal(50, c.Count());
    }

    [Fact]
    public void SavesAndLoads()
    {
        var c = new DistinctCount(12);
        for (var i = 0; i < 300; i++) c.Add(H(i));
        var again = DistinctCount.Load(c.Save(), 12);
        Assert.Equal(c.Count(), again.Count());
        Assert.Equal(c.Save(), again.Save());

        Assert.Equal(0, DistinctCount.Load("not base64!", 12).Count());
        Assert.Equal(0, DistinctCount.Load(Convert.ToBase64String(new byte[3]), 12).Count());   // wrong size
    }
}

public class MoodleStatsFileTests
{
    [Fact]
    public void AnOldFileLosesItsHashedNamesButKeepsTheStreak()
    {
        var dir = Directory.CreateTempSubdirectory("bonecensor-stats").FullName;
        try
        {
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            File.WriteAllText(Path.Combine(dir, "moodle-stats.json"),
                $$"""{"Day":"{{today}}","People":["ABCDEF123456"],"Regions":["ABCDEF123456|x"],"Seconds":30.0,"Codes":2,"Parts":{"Chest":1},"LastActiveDay":"{{today}}","Streak":4,"LastIssuedSeen":5}""");

            var cfg = Configuration.Default();
            cfg.Moodles.Enabled = cfg.Moodles.ShowOnMe = cfg.Moodles.StatsOnMe = true;
            var cost = new FrameCost();
            var s = new MoodleStats(cfg, cost, new EffectPainter(cost), dir);
            var values = s.Values();
            Assert.Equal("4", values.Find(v => v.Name == "streak").Value);
            Assert.Equal("2", values.Find(v => v.Name == "codes").Value);
            Assert.Equal("0", values.Find(v => v.Name == "people").Value);

            s.Save();
            var json = File.ReadAllText(Path.Combine(dir, "moodle-stats.json"));
            Assert.DoesNotContain("ABCDEF123456", json);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
