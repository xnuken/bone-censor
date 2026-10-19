using System.IO;
using Xunit;

namespace BoneCensor.Tests;

public class CaptionImportTests
{
    [Fact]
    public void KeepsFileOrderAndDropsRepeats()
    {
        const string json = """
            {
              "entries": {
                "a": { "value": "Denied", "chance": 1, "tags": ["t"], "onContent": [0, 1] },
                "b": { "value": "  Two\r\nlines ", "chance": 0.5 },
                "c": { "value": "Denied" },
                "d": { "value": 5 },
                "e": { "value": "   " },
                "f": null
              },
              "tags": { "t": { "name": "General", "color": "#49C093" } }
            }
            """;

        var read = CaptionImport.Parse(json);
        Assert.Equal(new[] { "Denied", "Two lines" }, read.ConvertAll(c => c.Value));
        Assert.Equal(new[] { 1f, 0.5f }, read.ConvertAll(c => c.Chance));
    }

    [Fact]
    public void OnContentBecomesBodyParts()
    {
        const string json = """
            {
              "entries": {
                "a": { "value": "Eyes only", "onContent": [20] },
                "b": { "value": "Chest", "onContent": [4, 5, 10, 11] },
                "c": { "value": "Anywhere" },
                "d": { "value": "Never", "chance": -1 }
              }
            }
            """;

        var read = CaptionImport.Parse(json);
        Assert.Equal(BodyParts.Eyes, read[0].Parts);
        Assert.Equal(BodyParts.BreastsFeminine | BodyParts.ChestMasculine, read[1].Parts);
        Assert.Equal(BodyParts.None, read[2].Parts);
        Assert.Equal(0f, read[3].Chance);
    }

    [Theory]
    [InlineData("""{ "entries": {} }""")]
    [InlineData("""{ "_name": "a sticker pack", "_stickers": [] }""")]
    [InlineData("not json")]
    public void FilesWithoutCaptionsFail(string json) =>
        Assert.Throws<InvalidDataException>(() => CaptionImport.Parse(json));
}
