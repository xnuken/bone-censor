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

        Assert.Equal(new[] { "Denied", "Two lines" }, CaptionImport.Parse(json));
    }

    [Theory]
    [InlineData("""{ "entries": {} }""")]
    [InlineData("""{ "_name": "a sticker pack", "_stickers": [] }""")]
    [InlineData("not json")]
    public void FilesWithoutCaptionsFail(string json) =>
        Assert.Throws<InvalidDataException>(() => CaptionImport.Parse(json));
}
