using Xunit;

namespace BoneCensor.Tests;

public class SilhouetteShapesTests
{
    [Fact]
    public void LayerShapeSilhouetteCutsToSkin()
    {
        var e = new CensorEffect { Kind = EffectKind.Blur, Shape = LayerShape.Silhouette };
        Assert.True(e.CutToSkin(RegionShape.Circle));
        Assert.False(e.CutToBody);
        Assert.True(e.NeedsSkin(RegionShape.Circle, cuts: true));
        Assert.False(e.NeedsBody(cuts: true));
    }

    [Fact]
    public void RegionSilhouetteCutsLayersThatKeepTheRegionsShape()
    {
        var keeps = new CensorEffect { Kind = EffectKind.Pixelate, Shape = LayerShape.Region };
        var own = new CensorEffect { Kind = EffectKind.Pixelate, Shape = LayerShape.Circle };
        Assert.True(keeps.CutToSkin(RegionShape.Silhouette));
        Assert.False(keeps.CutToSkin(RegionShape.Rounded));
        Assert.False(own.CutToSkin(RegionShape.Silhouette));
    }

    [Fact]
    public void BodySilhouetteCutsToTheWholeBody()
    {
        var e = new CensorEffect { Kind = EffectKind.Noise, Shape = LayerShape.BodySilhouette };
        Assert.True(e.CutToBody);
        Assert.False(e.CutToSkin(RegionShape.Silhouette));
        Assert.True(e.NeedsBody(cuts: true));
    }

    [Theory]
    [InlineData(EffectKind.Sticker, false)]
    [InlineData(EffectKind.Silhouette, false)]
    [InlineData(EffectKind.Blur, true)]
    [InlineData(EffectKind.Box, true)]
    public void OnlyLayersDrawnOverTheRegionCanBeCut(EffectKind kind, bool can)
        => Assert.Equal(can, new CensorEffect { Kind = kind }.CanBeCut);

    [Fact]
    public void TextIsCutOnlyAsAWall()
    {
        Assert.False(new CensorEffect { Kind = EffectKind.Text, Wall = false }.CanBeCut);
        Assert.True(new CensorEffect { Kind = EffectKind.Text, Wall = true }.CanBeCut);
    }

    // As an overlay nothing can be cut, so no triangles are projected for it.
    [Fact]
    public void CutsNeedNoTrianglesWithoutTheStencil()
    {
        var e = new CensorEffect { Kind = EffectKind.Blur, Shape = LayerShape.BodySilhouette };
        Assert.False(e.NeedsBody(cuts: false));
        Assert.False(new CensorEffect { Kind = EffectKind.Blur, Shape = LayerShape.Silhouette }
                         .NeedsSkin(RegionShape.Circle, cuts: false));
    }

    // The Silhouette layer itself fills triangles in either mode.
    [Fact]
    public void SilhouetteLayerAlwaysNeedsItsTriangles()
    {
        Assert.True(new CensorEffect { Kind = EffectKind.Silhouette }.NeedsSkin(RegionShape.Circle, cuts: false));
        Assert.True(new CensorEffect { Kind = EffectKind.Silhouette, WholeBody = true }.NeedsBody(cuts: false));
    }

    // Uncut (an overlay, models loading), a silhouette region is a rounded square.
    [Fact]
    public void SilhouetteRegionFallsBackToRounded()
        => Assert.Equal(Blob.RoundingFor(RegionShape.Rounded), Blob.RoundingFor(RegionShape.Silhouette));
}
