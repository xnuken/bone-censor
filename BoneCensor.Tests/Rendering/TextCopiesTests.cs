using System;
using System.Numerics;
using Xunit;
using static BoneCensor.CensorMath;

namespace BoneCensor.Tests;

public class TextCopiesTests
{
    private static (Vector2 Offset, CopyOf Of, float Alpha)[] Copies(bool shadow, float softness, float outline,
                                                                       float angle = 0f)
    {
        var into = new (Vector2, CopyOf, float)[MaxTextCopies];
        var n = TextCopies(shadow, new Vector2(0.05f, 0.07f), softness, outline, 20f, angle, into);
        return into[..n];
    }

    [Fact]
    public void PlainTextHasNoCopies() => Assert.Empty(Copies(false, 0.25f, 0f));

    [Fact]
    public void HardShadowIsOneCopyAtTheOffset()
    {
        var c = Assert.Single(Copies(true, 0f, 0f));
        Assert.Equal(CopyOf.Shadow, c.Of);
        Assert.Equal(1f, c.Alpha);
        Assert.Equal(new Vector2(1f, 1.4f), c.Offset);
    }

    [Fact]
    public void SoftShadowIsAHalfCopyAndARing()
    {
        var c = Copies(true, 1f, 0f);
        Assert.Equal(9, c.Length);
        Assert.Equal(0.5f, c[0].Alpha);
        Assert.All(c[1..], x => Assert.Equal(0.2f, x.Alpha));
        // The ring sits softness x size x 0.15 = 3 px round the offset.
        Assert.All(c[1..], x => Assert.Equal(3f, Vector2.Distance(x.Offset, c[0].Offset), 3));
    }

    [Fact]
    public void ShadowFallsTheSameWayWhateverTheAngle()
    {
        var flat = Copies(true, 0f, 0f);
        var turned = Copies(true, 0f, 0f, MathF.PI / 3f);
        Assert.Equal(flat[0].Offset, turned[0].Offset);
    }

    [Fact]
    public void OutlineIsEightCopiesAtItsWidthAboveTheShadow()
    {
        var c = Copies(true, 1f, 2f, 0.4f);
        Assert.Equal(MaxTextCopies, c.Length);
        Assert.All(c[9..], x => Assert.Equal(CopyOf.Outline, x.Of));
        Assert.All(c[9..], x => Assert.Equal(2f, x.Offset.Length(), 4));
    }
}
