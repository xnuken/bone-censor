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

    [Theory]
    [InlineData(8, 1f)]
    [InlineData(9, 0.233f)]
    [InlineData(1, 1f)]
    public void FadedCopiesStackToTheGlyphsShare(int n, float copyAlpha)
    {
        var whole = 1f - MathF.Pow(1f - copyAlpha, n);
        foreach (var a in new[] { 0.1f, 0.5f, 0.9f })
        {
            var each = copyAlpha * CopyFade(a, n, copyAlpha);
            var stacked = 1f - MathF.Pow(1f - each, n);
            Assert.Equal(a * whole, stacked, 4);
        }
    }

    [Fact]
    public void CopyFadeLeavesTheEndsAlone()
    {
        Assert.Equal(1f, CopyFade(1f, 8, 1f));
        Assert.Equal(0f, CopyFade(0f, 8, 1f));
        // Each outline copy at half the glyph's share would stack to 99.6%.
        Assert.True(CopyFade(0.5f, 8, 1f) < 0.1f);
    }
}
