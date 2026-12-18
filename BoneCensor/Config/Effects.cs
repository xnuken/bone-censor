using System;
using System.Collections.Generic;
using System.Numerics;

namespace BoneCensor;

/// One kind of censor layer. Values are fixed so the UI combo string maps
/// straight onto them; append, never reorder.
public enum EffectKind
{
    Blur = 0,
    Mosaic = 1,
    Box = 2,
    Bars = 3,
    Sticker = 4,
    Noise = 5,
    Text = 6,
    Glitch = 7,
    Pixelate = 8,
    Silhouette = 9,

    // Drawn by one shader from the game image (shapes.hlsl ps_screen).
    Ascii = 10,
    Halftone = 11,
    Crystallize = 12,
    Swirl = 13,
    Frosted = 14,
    Thermal = 15,
    Sketch = 16,
    Crt = 17,
}

/// Outline every layer of a region is drawn inside.
public enum RegionShape
{
    Circle = 0,
    Rounded = 1,
    Square = 2,

    /// The skin under the region, from the equipped models. Drawn under the
    /// game's UI only (a stencil); otherwise, and until the models load, a
    /// rounded square.
    Silhouette = 3,
}

/// A layer's own outline, or the region's.
public enum LayerShape
{
    Region = 0,
    Circle = 1,
    Rounded = 2,
    Square = 3,

    /// The skin under the region, as RegionShape.Silhouette.
    Silhouette = 4,

    /// The character's whole outline, hair and clothes included; drawn
    /// once per character. Same conditions as Silhouette.
    BodySilhouette = 5,
}

/// How a layer with several options (text lines, the images of a sticker
/// folder) chooses which one to show.
public enum CycleMode
{
    /// One pick per region that never changes.
    PickOnce = 0,
    /// Next option every CycleSeconds.
    InOrder = 1,
    /// A different random option every CycleSeconds.
    Random = 2,
    /// Next option each time the region comes back into view.
    NextOnShow = 3,
    /// A different random option each time the region comes back into view.
    RandomOnShow = 4,
}

/// A named effect stack that any number of rules can link to; editing it
/// restyles all of them.
[Serializable]
public class CensorStyle
{
    public Guid Id = Guid.NewGuid();
    public string Name = "New style";
    public List<CensorEffect> Effects = new();
}

/// One layer of a region's effect stack. Flat on purpose: every kind's
/// settings live side by side so the config serializes without type names,
/// and switching a layer's kind keeps whatever it had. Each field says which
/// kinds read it.
[Serializable]
public class CensorEffect
{
    public EffectKind Kind = EffectKind.Blur;
    public bool Enabled = true;

    /// Box, Bars, Sticker, Noise, Text, Glitch, Pixelate, Silhouette, the
    /// image shader kinds (Ascii and on), and the Mosaic grid. Blur can't
    /// fade; use its tint instead.
    public float Opacity = 1f;

    // ---- every layer drawn over the region's pieces (not Sticker; Text only as a wall) ----

    /// This layer's outline; Region keeps the rule's.
    public LayerShape Shape = LayerShape.Region;

    /// Grows or shrinks this layer around the region's centre.
    public float Size = 1f;

    /// Soft edge: the outer part of the layer fades out, as a share of its
    /// radius. 0 = hard edge. Blur fades in a few steps. Text reads it only
    /// as a wall.
    public float Feather;

    // ---- Sticker, Text, Noise, Glitch ----

    /// Same pick and pattern on every region and character, instead of
    /// each region choosing its own.
    public bool Sync;

    // ---- Sticker (folder), Text (several lines) ----

    public CycleMode Cycle = CycleMode.PickOnce;

    /// For the timed cycle modes.
    public float CycleSeconds = 3f;

    // ---- Blur, Mosaic ----

    /// Dalamud's AddBlurBehind defaults to 1.5f. Higher is blurrier.
    public float BlurStrength = 4f;

    /// MUST be Vector4: AddBlurBehind takes tintColor as Vector4 (RGBA 0..1).
    public Vector4 Tint = new(0f, 0f, 0f, 0.25f);

    /// Blur only: Dalamud's built-in grain that hides banding. Its default is 0.17.
    public float Grain = 0.17f;

    /// Blur only: how often the grain changes, a second; 0 holds it still.
    public float GrainSpeed = 24f;

    // ---- Mosaic, Pixelate, Ascii, Halftone, Crystallize, Thermal, Crt; Frosted's grain ----

    /// Cell size in screen pixels.
    public float CellSize = 12f;

    // ---- Pixelate ----

    /// Average four samples per cell instead of one, so fine detail doesn't
    /// flicker as the camera moves.
    public bool Smooth = true;

    /// The grid moves and turns with the region instead of staying put on
    /// the screen. Also the grid kinds of the image shaders.
    public bool PinGrid;

    /// Alpha of the grid lines between cells. 0 = none.
    public float GridAlpha = 0.25f;

    // ---- Box, Bars, Text, Noise, Silhouette; Sticker's fill when the image won't load ----

    public Vector4 Color = new(0f, 0f, 0f, 1f);

    // ---- Box, Text ----

    public Vector4 OutlineColor = new(1f, 1f, 1f, 1f);

    /// Pixels. 0 = no outline.
    public float OutlineWidth;

    // ---- Bars, Glitch ----

    /// Bars: stripes across the region. Glitch: bands per update.
    public int Count = 3;

    /// Bars: share of each stripe's slot that is bar, 0..1.
    public float Fill = 0.5f;

    // ---- Bars, Sticker, Text, Halftone (the dot grid) ----

    /// Degrees, clockwise on screen.
    public float Angle;

    /// Measure Angle from the body's left-right axis instead of the screen.
    public bool FollowBody;

    // ---- Sticker, Text ----

    /// Width as a share of the region's width.
    public float Scale = 1f;

    // ---- Sticker ----

    /// An image file, or a folder to pick one from per character.
    public string Path = string.Empty;

    public bool KeepAspect = true;

    // ---- Text ----

    /// One option per line; Cycle picks between them.
    public string Text = "CENSORED";

    /// Lines of Text that are turned off, one per line. Kept when the line
    /// is, so it can be turned back on.
    public string TextOff = string.Empty;

    /// Each caption's chance and body parts, where they aren't 1 and any.
    /// See TextLines.ReadMeta.
    public string TextMeta = string.Empty;

    /// Fill the layer with rows of the text instead of writing it once.
    public bool Wall;

    /// Every wall row shows the one chosen line, instead of each row
    /// starting on the next line of the list.
    public bool WallSameLine;

    /// Wall rows across the region's height.
    public int Rows = 5;

    /// Wall rows slide sideways, alternate rows the other way, in region
    /// widths per second. 0 = still.
    public float Scroll;

    public bool Shadow;
    public Vector4 ShadowColor = new(0f, 0f, 0f, 0.6f);

    /// As a share of the text height, in screen directions.
    public Vector2 ShadowOffset = new(0.05f, 0.07f);

    /// 0 = a hard copy of the text, 1 = widely spread.
    public float ShadowSoftness = 0.25f;

    // ---- Silhouette ----

    /// Fill the whole character's outline instead of just the skin under
    /// the region. Drawn once per character, however many regions have it.
    public bool WholeBody;

    /// Pixels each triangle is pushed outwards, to close seams and cover
    /// for the posed model being a little off. Also any layer cut to a
    /// silhouette shape.
    public float Grow = 1.5f;

    /// Pixels the silhouette's edge fades out over, drawn under the UI;
    /// 0 = a crisp, anti-aliased edge. Also any layer cut to a silhouette
    /// shape.
    public float Softness;

    // ---- Noise ----

    /// Pixels per grain.
    public float GrainSize = 2f;

    public bool Monochrome = true;

    // ---- Noise, Glitch ----

    /// Updates per second.
    public float Speed = 12f;

    // ---- Glitch ----

    /// How far bands shift sideways, as a share of the region's width.
    public float Intensity = 0.25f;

    // ---- Ascii, Halftone, Sketch ----

    /// Ascii, Halftone: glyphs and dots in Ink instead of the image's own
    /// colours. Sketch always uses Ink.
    public bool UseInk;

    /// Straight alpha.
    public Vector4 Ink = new(0.45f, 1f, 0.55f, 1f);

    /// Behind the glyphs, dots and lines; its alpha lets the layers under
    /// this one show through.
    public Vector4 Background = new(0f, 0f, 0f, 1f);

    // ---- Ascii, Halftone, Thermal ----

    /// Multiplies the image's brightness before it picks a glyph, dot size
    /// or heat colour; the game is mostly darker than mid-grey.
    public float Brightness = 1.6f;

    // ---- Crystallize ----

    /// How dark the seams between the crystals are, 0..1.
    public float Seams = 0.35f;

    // ---- Swirl ----

    /// Turns at the middle of the region.
    public float Twist = 1.25f;

    // ---- Frosted, Crt ----

    /// Frosted: how far each grain looks away, in pixels. Crt: how far the
    /// colours split, in pixels.
    public float Spread = 14f;

    // ---- Frosted ----

    /// Colour laid over the glass; its alpha sets how strong.
    public Vector4 Frost = new(0.85f, 0.9f, 1f, 0.12f);

    // ---- Sketch ----

    /// Pixels between the taps that find edges: thicker, rougher lines.
    public float LineWidth = 1.5f;

    /// Multiplies how strong an edge has to be to draw.
    public float EdgeGain = 3f;

    public CensorEffect Clone() => (CensorEffect)MemberwiseClone();

    /// Drawn by ps_screen from the game image, so layers under it don't show
    /// through (except through a see-through Background).
    internal bool ReadsImage => Kind >= EffectKind.Ascii;

    /// Kinds that are drawn over the region's pieces, so they can be cut to a
    /// silhouette shape; stickers and single captions sit on the region.
    internal bool CanBeCut => Kind is not (EffectKind.Sticker or EffectKind.Silhouette) &&
                              !(Kind == EffectKind.Text && !Wall);

    /// This layer is cut to the skin under the region (its shape, or the
    /// region's).
    internal bool CutToSkin(RegionShape region)
        => CanBeCut && (Shape == LayerShape.Silhouette ||
                        Shape == LayerShape.Region && region == RegionShape.Silhouette);

    /// This layer is cut to the whole body.
    internal bool CutToBody => CanBeCut && Shape == LayerShape.BodySilhouette;

    /// Needs the skin under the region on screen: a Silhouette layer, or one
    /// cut to it when cuts can be drawn.
    internal bool NeedsSkin(RegionShape region, bool cuts)
        => Kind == EffectKind.Silhouette ? !WholeBody : cuts && CutToSkin(region);

    /// Needs the whole body on screen.
    internal bool NeedsBody(bool cuts)
        => Kind == EffectKind.Silhouette ? WholeBody : cuts && CutToBody;

    /// A layer of `kind` with settings that look right on their own.
    public static CensorEffect Create(EffectKind kind)
    {
        var e = new CensorEffect { Kind = kind };
        switch (kind)
        {
            case EffectKind.Noise:
                e.Color = new Vector4(1f, 1f, 1f, 1f);
                e.Opacity = 0.45f;
                break;
            case EffectKind.Text:
                e.Color = new Vector4(1f, 1f, 1f, 1f);
                e.OutlineColor = new Vector4(0f, 0f, 0f, 1f);
                e.OutlineWidth = 2f;
                e.Scale = 0.9f;
                break;
            case EffectKind.Glitch:
                e.Count = 6;
                e.Opacity = 0.8f;
                e.Speed = 10f;
                break;
            case EffectKind.Bars:
                e.FollowBody = true;
                break;
            case EffectKind.Pixelate:
                e.CellSize = 10f;
                break;
            case EffectKind.Ascii:
                e.CellSize = 10f;
                break;
            case EffectKind.Halftone:
                e.CellSize = 8f;
                e.Angle = 45f;
                e.UseInk = true;
                e.Ink = new Vector4(0.08f, 0.08f, 0.1f, 1f);
                e.Background = new Vector4(0.95f, 0.93f, 0.86f, 1f);
                e.Brightness = 1.8f;
                break;
            case EffectKind.Crystallize:
                e.CellSize = 16f;
                break;
            case EffectKind.Frosted:
                e.CellSize = 3f;
                break;
            case EffectKind.Thermal:
                e.CellSize = 5f;
                break;
            case EffectKind.Sketch:
                e.Ink = new Vector4(0.1f, 0.1f, 0.14f, 1f);
                e.Background = new Vector4(0.95f, 0.93f, 0.86f, 1f);
                break;
            case EffectKind.Crt:
                e.CellSize = 6f;
                e.Spread = 4f;
                break;
        }

        return e;
    }
}
