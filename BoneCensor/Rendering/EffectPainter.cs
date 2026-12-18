using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using static BoneCensor.CensorMath;

namespace BoneCensor;

/// Draws effect stacks. Everything is ImGui draw calls over the game. Blur
/// reads what is underneath through Dalamud's AddBlurBehind; Pixelate reads
/// a capture of the game frame. Glitches don't move real pixels and are
/// faked on top instead.
internal sealed partial class EffectPainter : IDisposable
{
    // The last caption a text layer drew, and when, for the stats moodle.
    private string? caption;
    private long captionAt;

    /// The caption a text layer drew within the last `seconds`, or null.
    public string? RecentCaption(int seconds)
        => caption != null && Environment.TickCount64 - captionAt <= seconds * 1000L ? caption : null;

    private const int NoiseSize = 256;

    /// Pixelate cells per blob, beyond which cells grow instead.
    private const int MaxCells = 4096;

    /// Frames without a Pixelate layer before the screen capture is dropped;
    /// it copies the whole frame every frame while it lives.
    private const int ScreenIdleFrames = 120;

    private readonly ImageCache images = new();
    private readonly Dictionary<string, (Choice[]? Files, long CheckedAt)> folders = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Text, string Off, string Meta), Choice[]> lines = new();
    private readonly Dictionary<string, string> resolved = new(StringComparer.Ordinal);

    // The options a region of one part chooses from, per option list.
    private readonly Dictionary<(Choice[] All, BodyParts Parts, Exposure Skin), Choices> narrowed = new();

    // Text wall: one line plus its gap and that unit's width at the base
    // font size; and whole rows of a unit repeated.
    private const string WallGap = "   ";

    // Last sticker image actually drawn per region and layer, shown while the
    // next one of a cycling folder is still loading.
    private readonly Dictionary<(int Seed, CensorEffect Layer), string> lastSticker = new();

    // Per region (PaintTarget.Seed): the last frame it was painted and how
    // many times it has come back into view, for the on-show cycle modes.
    private readonly Dictionary<int, (long Frame, int Shows)> seen = new();
    private long frame;
    private int shows;

    /// Seed for layers set to look the same on every region.
    private const int SyncSeed = 0x5EED;
    private IDalamudTextureWrap? noiseGrey;
    private IDalamudTextureWrap? noiseColour;
    private bool noiseFailed;

    // Live copy of the game frame (before ImGui), for Pixelate.
    private Task<IDalamudTextureWrap>? screen;
    private long screenUsed;
    private bool screenFailed;

    // Scratch polygons. Framework thread only.
    private readonly Vector2[] shapePts = new Vector2[ShapeMax];
    private readonly Vector2[] clipA = new Vector2[ShapeMax + 8];
    private readonly Vector2[] clipB = new Vector2[ShapeMax + 8];
    private readonly List<Blob> layerBlobs = new(16);

    // Feathering of the blob being painted, set by SetFade. The blob is cut
    // into its solid middle (fadeInner) and a ring of quads between that and
    // its outline (fadeOuter), point for point.
    private bool fadeOn;
    private Blob fadeBlob;
    private float fadeR, fadeW;
    private Vector2 white;
    private readonly Vector2[] fadeOuter = new Vector2[ShapeMax];
    private readonly Vector2[] fadeInner = new Vector2[ShapeMax];
    private readonly Vector2[] fadeQuad = new Vector2[4];
    private readonly Vector2[] fadeA = new Vector2[2 * ShapeMax + 16];
    private readonly Vector2[] fadeB = new Vector2[2 * ShapeMax + 16];

    private readonly FrameCost cost;

    public EffectPainter(FrameCost cost) => this.cost = cost;

    private readonly GpuShapes gpu = new();
    private UnderUi? under;

    /// What the GPU path is doing, for the Debug tab.
    public string GpuStatus => gpu.Status;

    /// Drawing under the game's UI; see UnderUi. Made on first use, since
    /// it hooks the game's renderer.
    public UnderUi Under => under ??= new UnderUi(gpu);

    /// Whether the under-UI hook has been made, so its status is worth showing.
    public bool HasUnder => under != null;

    public void Dispose()
    {
        // First: it stops the render thread drawing with anything below.
        under?.Dispose();
        gpu.Dispose();
        noiseGrey?.Dispose();
        noiseColour?.Dispose();
        DropScreen();
        DropAnimations();
        images.Dispose();
    }

    /// Once per frame, before any Paint.
    public void BeginFrame()
    {
        ++frame;
        gpu.BeginFrame();
        if (screen != null && frame - screenUsed > ScreenIdleFrames) DropScreen();

        bodiesDrawn.Clear();
        if (frame % 600 != 0) return;

        PruneAnimations();

        var stale = new List<int>();
        foreach (var (k, v) in seen)
            if (frame - v.Frame > 600) stale.Add(k);
        foreach (var k in stale) seen.Remove(k);
    }

    /// Paints `effects` bottom to top over every blob. A stack with nothing
    /// enabled paints a plain blur, so a region is never left uncovered.
    public void Paint(ImDrawListPtr dl, List<Blob> blobs, in PaintTarget t, List<CensorEffect> effects)
    {
        if (blobs.Count == 0) return;

        // A region missing from the previous frame has just come back.
        if (!seen.TryGetValue(t.Seed, out var v)) v = (frame, 0);
        else if (v.Frame < frame - 1) v = (frame, v.Shows + 1);
        else v = (frame, v.Shows);
        seen[t.Seed] = v;
        shows = v.Shows;

        var any = false;
        foreach (var e in effects)
        {
            if (!e.Enabled) continue;
            any = true;
            PaintOne(dl, blobs, t, e);
        }

        if (!any) PaintOne(dl, blobs, t, Fallback);
    }

    private static readonly CensorEffect Fallback = new();

    // A Tracy zone per kind of layer, inside "painting effects".
    private static readonly nint[] LayerZones = MakeLayerZones();
    private static readonly nint TextWallZone = Tracy.Location("layer: text wall");

    private static nint[] MakeLayerZones()
    {
        var kinds = Enum.GetValues<EffectKind>();
        var zones = new nint[kinds.Max(k => (int)k) + 1];
        foreach (var k in kinds) zones[(int)k] = Tracy.Location($"layer: {k.ToString().ToLowerInvariant()}");
        return zones;
    }

    private void PaintOne(ImDrawListPtr dl, List<Blob> regionBlobs, in PaintTarget region, CensorEffect e)
    {
        using var zone = Tracy.Scope(e.Kind == EffectKind.Text && e.Wall ? TextWallZone : LayerZones[(int)e.Kind]);
        if (Cut(dl, regionBlobs, region, e)) return;
        cost.Layers++;
        var blobs = BlobsFor(regionBlobs, e);
        var size = Math.Clamp(e.Size, 0.1f, 4f);
        var t = region with
        {
            Extent = region.Extent * size,
            Seed = e.Sync ? SyncSeed : region.Seed,
        };

        switch (e.Kind)
        {
            case EffectKind.Sticker:
                Sticker(dl, blobs, t, e);
                return;

            case EffectKind.Text when e.Wall:
                TextWall(dl, blobs, t, e);
                return;

            case EffectKind.Text:
                var line = PickLine(e, t);
                caption = line;
                captionAt = Environment.TickCount64;
                Text(dl, region with { Seed = t.Seed }, e, line);
                return;

            case EffectKind.Silhouette:
                Silhouette(dl, regionBlobs, blobs, region, e);
                return;
        }

        foreach (var b in blobs)
        {
            SetFade(b, e.Feather);
            switch (e.Kind)
            {
                case EffectKind.Blur:     Blur(dl, b, t, e.BlurStrength, e.Tint, e.Grain, e.Feather, e.GrainSpeed); break;
                case EffectKind.Pixelate: Pixelate(dl, b, t, e); break;
                case EffectKind.Mosaic:   Mosaic(dl, b, e); break;
                case EffectKind.Box:      Box(dl, b, e); break;
                case EffectKind.Bars:     Bars(dl, b, t, e); break;
                case EffectKind.Noise:    Noise(dl, b, t, e); break;
                case EffectKind.Glitch:   Glitch(dl, b, t, e); break;
                default:                  if (e.ReadsImage) Shade(dl, b, t, e); break;
            }
        }

        fadeOn = false;
    }

    /// The region's blobs in this layer's shape and size.
    private List<Blob> BlobsFor(List<Blob> blobs, CensorEffect e)
    {
        var size = Math.Clamp(e.Size, 0.1f, 4f);
        if (e.Shape == LayerShape.Region && MathF.Abs(size - 1f) < 1e-3f) return blobs;

        layerBlobs.Clear();
        foreach (var b in blobs)
        {
            var c = b.Centre;
            var h = b.Half * size;
            var rounding = e.Shape switch
            {
                LayerShape.Circle  => MathF.Min(h.X, h.Y),
                // A silhouette that can't be cut (an overlay, models loading).
                LayerShape.Rounded or LayerShape.Silhouette or LayerShape.BodySilhouette
                    => MathF.Min(h.X, h.Y) * Blob.RoundingFor(RegionShape.Rounded),
                LayerShape.Square  => 0f,
                _                  => b.Rounding * size,
            };
            layerBlobs.Add(new Blob(c - h, c + h, rounding));
        }

        return layerBlobs;
    }

    // ================= choosing between options =================

    /// Which of `choices` to show now under the layer's cycle mode. Chances
    /// weigh the random and one-pick modes; the in-order ones go through
    /// every option in turn.
    private int Pick(CensorEffect e, int seed, in Choices choices)
    {
        var n = choices.Count;
        if (n <= 1) return 0;

        // Per-region start offset so unsynced regions don't all agree.
        var offset = (int)(Rand(seed, 0, 991) * n);
        var interval = MathF.Max(e.CycleSeconds, 0.1f);
        var tick = (long)(Environment.TickCount64 / (interval * 1000.0));

        if (choices.Weights is { } w)
            return e.Cycle switch
            {
                CycleMode.InOrder      => (int)((tick + offset) % n),
                CycleMode.Random       => WeightedStep(seed, tick, w),
                CycleMode.NextOnShow   => (shows + offset) % n,
                CycleMode.RandomOnShow => WeightedStep(seed, shows, w),
                _                      => Weighted(Rand(seed, 0, 991), w),
            };

        return e.Cycle switch
        {
            CycleMode.InOrder      => (int)((tick + offset) % n),
            CycleMode.Random       => Shuffled(seed, tick, n),
            CycleMode.NextOnShow   => (shows + offset) % n,
            CycleMode.RandomOnShow => Shuffled(seed, shows, n),
            _                      => offset,
        };
    }

    private string PickLine(CensorEffect e, in PaintTarget t)
    {
        var options = Lines(e, t);
        return options.Count == 0 ? string.Empty : options.Values[Pick(e, t.Seed, options)];
    }

    /// The captions of a text layer that are turned on and suit the region,
    /// cached per text.
    private Choices Lines(CensorEffect e, in PaintTarget t)
    {
        var key = (e.Text, e.TextOff, e.TextMeta);
        if (!lines.TryGetValue(key, out var all))
        {
            if (lines.Count > 256) lines.Clear();
            lines[key] = all = TextLines.Choices(e.Text, e.TextOff, e.TextMeta);
        }

        return Narrow(all, t);
    }

    private Choices Narrow(Choice[] all, in PaintTarget t)
    {
        var key = (all, t.Parts, t.Parts == BodyParts.None ? Exposure.Unknown : t.Skin);
        if (narrowed.TryGetValue(key, out var c)) return c;
        if (narrowed.Count > 512) narrowed.Clear();
        return narrowed[key] = Choices.For(all, key.Parts, key.Item3);
    }

    /// A layer's sticker path as a full path; stored paths can be relative
    /// to the settings folder.
    private string Resolved(string path)
    {
        if (resolved.TryGetValue(path, out var full)) return full;
        if (resolved.Count > 256) resolved.Clear();
        return resolved[path] = StickerPaths.Resolve(path);
    }

    // ================= helpers =================

    private static long Step(float perSecond)
        => perSecond <= 0f ? 0 : (long)(Environment.TickCount64 * (double)perSecond / 1000.0);

    private static uint Colour(Vector4 c, float opacity)
        => ImGui.GetColorU32(c with { W = Math.Clamp(c.W * opacity, 0f, 1f) });
}
