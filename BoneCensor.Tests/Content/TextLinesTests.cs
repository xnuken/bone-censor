using Xunit;

namespace BoneCensor.Tests;

public class TextLinesTests
{
    [Fact]
    public void SplitTrimsAndDropsBlankLines() =>
        Assert.Equal(new[] { "Denied", "Nope" }, TextLines.Split(" Denied \r\n\n   \nNope"));

    [Fact]
    public void LinesTurnedOffAreLeftOut() =>
        Assert.Equal(new[] { "A", "C" }, TextLines.Enabled("A\nB\nC", "B\nnot a line"));

    [Fact]
    public void NothingOffKeepsEveryLine() =>
        Assert.Equal(new[] { "A", "B" }, TextLines.Enabled("A\nB", string.Empty));

    [Fact]
    public void EverythingOffLeavesNothing() =>
        Assert.Empty(TextLines.Enabled("A\nB", "B\nA"));
}
