using Newtonsoft.Json.Linq;
using Xunit;

namespace BoneCensor.Tests;

public class MoodleExamplesTests
{
    [Fact]
    public void EachExampleIsAMoodleMoodlesWouldImport()
    {
        foreach (var e in MoodleExamples.All)
        {
            var j = JObject.Parse(MoodleExamples.Json(e));
            Assert.Equal(2, (int)j["Version"]!);          // not migrated as an old moodle
            Assert.Null(j["GUID"]);                         // Moodles gives it a new one
            Assert.True((uint)j["IconID"]! >= 200000);      // Moodles refuses older icons
            Assert.NotEmpty(MoodleMatch.Plain((string)j["Title"]!));
            Assert.True((bool)j["NoExpire"]!);
            Assert.Equal(0, (int)j["ChainTrigger"]!);
        }
    }

    [Fact]
    public void StatsExamplesOnlyUsePlaceholdersThatExist()
    {
        var cost = new FrameCost();
        var known = new MoodleStats(Configuration.Default(), cost, new EffectPainter(cost), null)
            .Values().ConvertAll(v => v.Name);
        foreach (var e in MoodleExamples.All)
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(e.Title + e.Description, @"\{(\w+)\}"))
                Assert.Contains(m.Groups[1].Value, known);
    }
}

public class MoodleTextTests
{
    [Fact]
    public void ReadyMadeMoodlesOnlyUseTagsMoodlesTakes()
    {
        foreach (var e in MoodleExamples.All)
        {
            Assert.Null(MoodleText.Problem(e.Title));
            Assert.Null(MoodleText.Problem(e.Description));
        }
    }

    [Theory]
    [InlineData("[color=Pink]a[/color]", null)]
    [InlineData("[color=pink][glow=DarkRed][i]a[/i][/glow][/color]", null)]
    [InlineData("[color=541]a[/color]", null)]
    [InlineData("[color=Purple]a[/color]", "unknown colour \"Purple\"")]
    [InlineData("a[/color]", "[/color] without [color]")]
    [InlineData("[color=Gold]a", "a tag isn't closed")]
    public void Problems(string text, string? problem) => Assert.Equal(problem, MoodleText.Problem(text));
}
