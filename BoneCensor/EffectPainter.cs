using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;

namespace BoneCensor;

/// One screen-space piece of a region: a rounded rectangle. A circle is a
/// square rounded by half its size.
internal readonly record struct Blob(Vector2 Min, Vector2 Max, float Rounding)
{
    public Vector2 Centre => (Min + Max) * 0.5f;
    public Vector2 Half => (Max - Min) * 0.5f;

    public static Blob Of(Vector2 centre, float r, RegionShape shape)
        => new(centre - new Vector2(r), centre + new Vector2(r), r * RoundingFor(shape));

    public static float RoundingFor(RegionShape shape)
        => shape switch { RegionShape.Circle => 1f, RegionShape.Rounded => 0.35f, _ => 0f };
}

/// What a whole region looks like on screen, for the layers that are drawn
/// once per region (stickers, text) or have to line up across its blobs
/// (bars, glitch bands). Seed is stable per character and rule.
internal readonly record struct PaintTarget(Vector2 Origin, float Extent, float BodyAngle, int Seed);

/// Draws effect stacks. Everything is ImGui draw calls over the game. Blur
/// reads what is underneath through Dalamud's AddBlurBehind; Pixelate reads
/// a capture of the game frame. Glitches don't move real pixels and are
/// faked on top instead.
internal sealed class EffectPainter : IDisposable
{
    private const int NoiseSize = 256;
    private const int ArcSegments = 8;

    /// Pixelate cells per blob, beyond which cells grow instead.
    private const int MaxCells = 4096;

    /// Frames without a Pixelate layer before the screen capture is dropped;
    /// it copies the whole frame every frame while it lives.
    private const int ScreenIdleFrames = 120;

    private readonly Dictionary<string, (bool Exists, long CheckedAt)> fileExists = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string[] Files, long CheckedAt)> folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> lines = new(StringComparer.Ordinal);

    // Text wall: one line plus its gap and that unit's width at the base
    // font size; and whole rows of a unit repeated.
    private readonly Dictionary<string, (string Unit, float Width)> wallUnits = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Unit, int Reps), string> wallRows = new();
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

    private const int ShapeMax = 4 * (ArcSegments + 1);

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

    public void Dispose()
    {
        noiseGrey?.Dispose();
        noiseColour?.Dispose();
        DropScreen();
    }

    /// Once per frame, before any Paint.
    public void BeginFrame()
    {
        ++frame;
        if (screen != null && frame - screenUsed > ScreenIdleFrames) DropScreen();

        if (frame % 600 != 0) return;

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

    private void PaintOne(ImDrawListPtr dl, List<Blob> regionBlobs, in PaintTarget region, CensorEffect e)
    {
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
                Text(dl, region with { Seed = t.Seed }, e, PickLine(e, t.Seed));
                return;
        }

        foreach (var b in blobs)
        {
            SetFade(b, e.Feather);
            switch (e.Kind)
            {
                case EffectKind.Blur:     Blur(dl, b, e.BlurStrength, e.Tint, e.Grain, e.Feather); break;
                case EffectKind.Pixelate: Pixelate(dl, b, e); break;
                case EffectKind.Mosaic:   Mosaic(dl, b, e); break;
                case EffectKind.Box:      Box(dl, b, e); break;
                case EffectKind.Bars:     Bars(dl, b, t, e); break;
                case EffectKind.Noise:    Noise(dl, b, t, e); break;
                case EffectKind.Glitch:   Glitch(dl, b, t, e); break;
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
                LayerShape.Rounded => MathF.Min(h.X, h.Y) * Blob.RoundingFor(RegionShape.Rounded),
                LayerShape.Square  => 0f,
                _                  => b.Rounding * size,
            };
            layerBlobs.Add(new Blob(c - h, c + h, rounding));
        }

        return layerBlobs;
    }

    // ================= choosing between options =================

    /// Which of `n` options to show now under the layer's cycle mode.
    private int Pick(CensorEffect e, int seed, int n)
    {
        if (n <= 1) return 0;

        // Per-region start offset so unsynced regions don't all agree.
        var offset = (int)(Rand(seed, 0, 991) * n);
        var interval = MathF.Max(e.CycleSeconds, 0.1f);
        var tick = (long)(Environment.TickCount64 / (interval * 1000.0));

        return e.Cycle switch
        {
            CycleMode.InOrder      => (int)((tick + offset) % n),
            CycleMode.Random       => Shuffled(seed, tick, n),
            CycleMode.NextOnShow   => (shows + offset) % n,
            CycleMode.RandomOnShow => Shuffled(seed, shows, n),
            _                      => offset,
        };
    }

    /// Random order without repeats: each run of n steps is a fresh shuffle
    /// of all options, and a shuffle never starts on the option the
    /// previous one ended on.
    private static int Shuffled(int seed, long step, int n)
    {
        if (n > 256) return (int)(Rand(seed, step, 997) * n);

        var round = step / n;
        var pos = (int)(step % n);
        Span<int> cur = stackalloc int[n];
        Shuffle(seed, round, cur);

        if (round > 0)
        {
            Span<int> prev = stackalloc int[n];
            Shuffle(seed, round - 1, prev);
            if (cur[0] == prev[n - 1]) (cur[0], cur[1]) = (cur[1], cur[0]);
        }

        return cur[pos];
    }

    private static void Shuffle(int seed, long round, Span<int> into)
    {
        for (var i = 0; i < into.Length; i++) into[i] = i;
        for (var i = into.Length - 1; i > 0; i--)
        {
            var j = (int)(Rand(seed, round, 500 + i) * (i + 1));
            (into[i], into[j]) = (into[j], into[i]);
        }
    }

    private string PickLine(CensorEffect e, int seed)
    {
        var options = Lines(e.Text);
        return options.Length == 0 ? string.Empty : options[Pick(e, seed, options.Length)];
    }

    /// The non-empty lines of a text layer, cached per text.
    private string[] Lines(string text)
    {
        if (lines.TryGetValue(text, out var options)) return options;

        if (lines.Count > 256) lines.Clear();
        var list = new List<string>();
        foreach (var l in text.Split('\n'))
            if (l.Trim().Length > 0) list.Add(l.Trim());
        return lines[text] = list.ToArray();
    }

    // ================= per-blob layers =================

    /// AddBlurBehind ignores the draw list's clip rect, so a blur in a
    /// scrolled-away part of a window would still show outside it. Clip it
    /// here; a cut blob loses its rounding, which only happens mid-scroll.
    private static void BlurRect(ImDrawListPtr dl, in Blob b, float strength, Vector4 tint, float grain)
    {
        var lo = Vector2.Max(b.Min, dl.GetClipRectMin());
        var hi = Vector2.Min(b.Max, dl.GetClipRectMax());
        if (hi.X - lo.X < 1f || hi.Y - lo.Y < 1f) return;

        var rounding = lo == b.Min && hi == b.Max ? b.Rounding : 0f;
        ImGuiHelpers.AddBlurBehind(dl, lo, hi, strength, rounding, tint, default, grain);
    }

    /// AddBlurBehind has no soft edge, so a feathered blur is nested steps,
    /// each blurring over the last. The middle ends up blurred harder than
    /// an unfeathered one, never softer; the rim gets only the weakest step.
    private static void Blur(ImDrawListPtr dl, in Blob b, float strength, Vector4 tint, float grain, float feather)
    {
        var w = Math.Clamp(feather, 0f, 1f) * MathF.Min(b.Half.X, b.Half.Y);
        if (w < 0.75f)
        {
            BlurRect(dl, b, strength, tint, grain);
            return;
        }

        const int Steps = 4;
        // Per-step tint that stacks up to the asked-for tint in the middle.
        var stepTint = tint with { W = 1f - MathF.Pow(1f - Math.Clamp(tint.W, 0f, 1f), 1f / Steps) };
        for (var k = 0; k < Steps; k++)
        {
            var inset = new Vector2(w * k / Steps);
            var step = new Blob(b.Min + inset, b.Max - inset, MathF.Max(b.Rounding - inset.X, 0f));
            BlurRect(dl, step, strength * (k + 1) / Steps, stepTint, grain / Steps);
        }
    }

    /// Real pixelation: every cell is drawn with the capture's texture at a
    /// single UV, its centre, so the whole cell is that one colour. Cells
    /// on the shape's edge are cut to it.
    private void Pixelate(ImDrawListPtr dl, in Blob b, CensorEffect e)
    {
        var tex = ScreenTexture();
        if (tex == null)
        {
            // Not captured yet, or capture unavailable: still covered.
            Blur(dl, b, 8f, new Vector4(0f, 0f, 0f, 0.25f), 0.17f, e.Feather);
            return;
        }

        var vpPos = ImGuiHelpers.MainViewport.Pos;
        var vpSize = ImGuiHelpers.MainViewport.Size;
        if (vpSize.X < 1f || vpSize.Y < 1f) return;

        var size = b.Max - b.Min;
        var cell = MathF.Max(MathF.Max(e.CellSize, 2f), MathF.Sqrt(size.X * size.Y / MaxCells));
        var col = Colour(Vector4.One, e.Opacity);
        var n = Shape(b);

        // Cells wholly inside this are drawn as they are; the rest are cut to
        // the shape and, when feathered, faded.
        var solid = fadeOn
            ? new Blob(b.Min + new Vector2(fadeW), b.Max - new Vector2(fadeW), MathF.Max(fadeR - fadeW, 0f))
            : b;
        var r = Math.Clamp(solid.Rounding, 0f, MathF.Min(solid.Half.X, solid.Half.Y));

        // Small cells fade well enough from their corners alone; big ones
        // need cutting along the fade.
        var quickFade = cell * 3f <= fadeW;

        if (fadeOn) dl.PushTextureID(tex.Handle);

        // Grid anchored to the screen, so neighbouring blobs share cells.
        var x0 = vpPos.X + MathF.Floor((b.Min.X - vpPos.X) / cell) * cell;
        var y0 = vpPos.Y + MathF.Floor((b.Min.Y - vpPos.Y) / cell) * cell;

        for (var y = y0; y < b.Max.Y; y += cell)
        for (var x = x0; x < b.Max.X; x += cell)
        {
            var uv = Vector2.Clamp((new Vector2(x, y) + new Vector2(cell * 0.5f) - vpPos) / vpSize,
                                   Vector2.Zero, Vector2.One);
            var lo = Vector2.Max(new Vector2(x, y), b.Min);
            var hi = Vector2.Min(new Vector2(x + cell, y + cell), b.Max);

            if (InsideRounded(lo, solid, r) && InsideRounded(hi, solid, r) &&
                InsideRounded(new Vector2(lo.X, hi.Y), solid, r) && InsideRounded(new Vector2(hi.X, lo.Y), solid, r))
            {
                dl.AddImage(tex.Handle, lo, hi, uv, uv, col);
                continue;
            }

            var m = ClipHalf(shapePts, n, clipA, Vector2.UnitX, lo.X);
            m = ClipHalf(clipA, m, clipB, -Vector2.UnitX, -hi.X);
            m = ClipHalf(clipB, m, clipA, Vector2.UnitY, lo.Y);
            m = ClipHalf(clipA, m, clipB, -Vector2.UnitY, -hi.Y);

            if (fadeOn && quickFade) Emit(dl, clipB, m, col, uv, Vector2.Zero);
            else if (fadeOn) FillFaded(dl, clipB, m, col, uv, Vector2.Zero);
            else
            {
                // Fan of triangles, each as a quad with its last corner doubled.
                for (var i = 1; i + 1 < m; i++)
                    dl.AddImageQuad(tex.Handle, clipB[0], clipB[i], clipB[i + 1], clipB[i + 1], uv, uv, uv, uv, col);
            }
        }

        if (fadeOn) dl.PopTextureID();
    }

    private static bool InsideRounded(Vector2 p, in Blob b, float r)
    {
        var q = Vector2.Abs(p - b.Centre) - (b.Half - new Vector2(r));
        if (q.X <= 0f || q.Y <= 0f) return q.X <= r + 1e-3f && q.Y <= r + 1e-3f;
        return q.LengthSquared() <= r * r + 1e-3f;
    }

    /// Fake pixelation: blur, then lay a hard pixel grid over it, clipped to
    /// the shape. Reads as a mosaic without needing a downsample shader.
    private void Mosaic(ImDrawListPtr dl, in Blob b, CensorEffect e)
    {
        Blur(dl, b, MathF.Max(e.BlurStrength, 4f), e.Tint, 0f, e.Feather);

        var alpha = e.GridAlpha * e.Opacity;
        if (alpha <= 0.001f) return;

        var col = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, alpha));
        var cell = MathF.Max(e.CellSize, 3f);
        var n = Shape(b);

        // Screen-anchored, so neighbouring blobs share one grid.
        for (var x = MathF.Floor(b.Min.X / cell) * cell; x < b.Max.X; x += cell)
            FillBand(dl, n, Vector2.UnitX, x - 0.5f, x + 0.5f, Vector2.Zero, col);
        for (var y = MathF.Floor(b.Min.Y / cell) * cell; y < b.Max.Y; y += cell)
            FillBand(dl, n, Vector2.UnitY, y - 0.5f, y + 0.5f, Vector2.Zero, col);
    }

    private void Box(ImDrawListPtr dl, in Blob b, CensorEffect e)
    {
        if (fadeOn) FillFaded(dl, shapePts, Shape(b), Colour(e.Color, e.Opacity), white, Vector2.Zero);
        else dl.AddRectFilled(b.Min, b.Max, Colour(e.Color, e.Opacity), b.Rounding);

        if (e.OutlineWidth > 0f)
            dl.AddRect(b.Min, b.Max, Colour(e.OutlineColor, e.Opacity), b.Rounding, ImDrawFlags.None, e.OutlineWidth);
    }

    /// Stripes laid out over the whole region, so the blobs of a capsule show
    /// one continuous set, each clipped to its own blob.
    private void Bars(ImDrawListPtr dl, in Blob b, in PaintTarget t, CensorEffect e)
    {
        var count = Math.Clamp(e.Count, 1, 32);
        var angle = Radians(e.Angle) + (e.FollowBody ? t.BodyAngle : 0f);
        var across = new Vector2(-MathF.Sin(angle), MathF.Cos(angle));    // perpendicular to the bars

        var slot = 2f * t.Extent / count;
        var half = slot * Math.Clamp(e.Fill, 0.02f, 1f) * 0.5f;
        var start = Vector2.Dot(t.Origin, across) - t.Extent;
        var col = Colour(e.Color, e.Opacity);
        var n = Shape(b);

        for (var k = 0; k < count; k++)
        {
            var mid = start + (k + 0.5f) * slot;
            FillBand(dl, n, across, mid - half, mid + half, Vector2.Zero, col);
        }
    }

    /// Grain from a pre-made noise texture, jumped to a new spot `Speed` times
    /// a second. UVs stay inside the texture so no wrap sampler is assumed;
    /// a region too big for the requested grain gets coarser grain instead.
    private void Noise(ImDrawListPtr dl, in Blob b, in PaintTarget t, CensorEffect e)
    {
        var tex = NoiseTexture(e.Monochrome);
        if (tex == null) return;

        var size = b.Max - b.Min;
        var grain = MathF.Max(MathF.Max(e.GrainSize, 1f), MathF.Max(size.X, size.Y) / NoiseSize);
        var span = size / (grain * NoiseSize);

        var step = Step(e.Speed);
        var ox = Rand(t.Seed, step, 1) * (1f - span.X);
        var oy = Rand(t.Seed, step, 2) * (1f - span.Y);

        var col = Colour(e.Color, e.Opacity);
        if (!fadeOn || size.X < 1f || size.Y < 1f)
        {
            dl.AddImageRounded(tex.Handle, b.Min, b.Max, new Vector2(ox, oy), new Vector2(ox, oy) + span, col, b.Rounding);
            return;
        }

        var uvPerPx = span / size;
        dl.PushTextureID(tex.Handle);
        FillFaded(dl, shapePts, Shape(b), col, new Vector2(ox, oy) - b.Min * uvPerPx, uvPerPx);
        dl.PopTextureID();
    }

    /// Bands of the shape knocked sideways in split colour, reshuffled
    /// `Speed` times a second. Doesn't move real pixels; meant over a blur.
    private void Glitch(ImDrawListPtr dl, in Blob b, in PaintTarget t, CensorEffect e)
    {
        var step = Step(e.Speed);
        var count = Math.Clamp(e.Count, 1, 24);
        var shift = e.Intensity * t.Extent;
        var top = t.Origin.Y - t.Extent;
        var n = Shape(b);

        var red  = Colour(new Vector4(1f, 0.1f, 0.3f, 0.55f), e.Opacity);
        var cyan = Colour(new Vector4(0.1f, 1f, 1f, 0.5f), e.Opacity);

        for (var i = 0; i < count; i++)
        {
            var y = top + Rand(t.Seed, step, 10 + i) * 2f * t.Extent;
            var h = t.Extent * (0.03f + 0.12f * Rand(t.Seed, step, 40 + i));
            var dx = (Rand(t.Seed, step, 70 + i) * 2f - 1f) * shift;

            var grey = Rand(t.Seed, step, 100 + i);
            var slab = Colour(new Vector4(grey, grey, grey, 0.35f), e.Opacity);

            FillBand(dl, n, Vector2.UnitY, y, y + h, Vector2.Zero, slab);
            FillBand(dl, n, Vector2.UnitY, y, y + h, new Vector2(dx, 0f), red);
            FillBand(dl, n, Vector2.UnitY, y, y + h, new Vector2(-dx * 0.6f, 0f), cyan);
        }
    }

    // ================= once-per-region layers =================

    private void Sticker(ImDrawListPtr dl, List<Blob> blobs, in PaintTarget t, CensorEffect e)
    {
        var tex = StickerFor(e, t.Seed);
        if (tex == null)
        {
            // Fail closed: no image still means covered.
            foreach (var b in blobs)
                dl.AddRectFilled(b.Min, b.Max, Colour(e.Color with { W = 1f }, 1f), b.Rounding);
            return;
        }

        var w = 2f * t.Extent * MathF.Max(e.Scale, 0.05f);
        var h = w;
        if (e.KeepAspect && tex.Width > 0 && tex.Height > 0)
        {
            var aspect = tex.Width / (float)tex.Height;
            if (aspect >= 1f) h = w / aspect;
            else w = h * aspect;
        }

        var angle = Upright(Radians(e.Angle) + (e.FollowBody ? t.BodyAngle : 0f));
        var hx = Rotate(new Vector2(w * 0.5f, 0f), angle);
        var hy = Rotate(new Vector2(0f, h * 0.5f), angle);
        var c = t.Origin;

        dl.AddImageQuad(tex.Handle, c - hx - hy, c + hx - hy, c + hx + hy, c - hx + hy,
                        new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f),
                        Colour(Vector4.One, e.Opacity));
    }

    /// Default font scaled to fit; rotation is applied to the glyph vertices
    /// afterwards, since ImGui has no rotated text.
    private static unsafe void Text(ImDrawListPtr dl, in PaintTarget t, CensorEffect e, string text)
    {
        if (text.Length == 0) return;

        var font = ImGui.GetFont();
        var baseSize = ImGui.GetFontSize();
        var measured = ImGui.CalcTextSize(text);
        if (measured.X < 1f || baseSize < 1f) return;

        var width = 2f * t.Extent * MathF.Max(e.Scale, 0.05f);
        var size = MathF.Min(baseSize * width / measured.X, 2f * t.Extent * 0.8f / measured.Y * baseSize);
        var extent = measured * (size / baseSize);
        var at = t.Origin - extent * 0.5f;
        var angle = Upright(Radians(e.Angle) + (e.FollowBody ? t.BodyAngle : 0f));

        var clipMin = dl.GetClipRectMin();
        var clipMax = dl.GetClipRectMax();
        var reach = new Vector2(extent.Length() + 2f * size);
        var cmd = BeginLoose(dl, t.Origin - reach, t.Origin + reach);
        var first = dl.VtxBuffer.Size;

        DrawStyled(dl, font, size, at, text, e, angle);

        if (MathF.Abs(angle) >= 1e-3f)
        {
            var vtx = dl.VtxBuffer.Data;
            for (var i = first; i < dl.VtxBuffer.Size; i++)
                vtx[i].Pos = t.Origin + Rotate(vtx[i].Pos - t.Origin, angle);
        }

        EndLoose(dl, cmd, clipMin, clipMax);
    }

    /// Rows of the text repeated edge to edge over the layer's blobs, turned
    /// as a whole and cut to the blobs glyph by glyph. Each row starts on the
    /// next line of the list.
    private unsafe void TextWall(ImDrawListPtr dl, List<Blob> blobs, in PaintTarget t, CensorEffect e)
    {
        var options = Lines(e.Text);
        if (options.Length == 0) return;

        var font = ImGui.GetFont();
        var baseSize = ImGui.GetFontSize();
        if (baseSize < 1f) return;

        var lo = blobs[0].Min;
        var hi = blobs[0].Max;
        foreach (var b in blobs)
        {
            lo = Vector2.Min(lo, b.Min);
            hi = Vector2.Max(hi, b.Max);
        }

        var clipMin = Vector2.Max(lo, dl.GetClipRectMin());
        var clipMax = Vector2.Min(hi, dl.GetClipRectMax());
        if (clipMax.X <= clipMin.X || clipMax.Y <= clipMin.Y) return;

        var centre = (lo + hi) * 0.5f;
        var reach = ((hi - lo) * 0.5f).Length();    // covers the box at any angle
        var lineH = 2f * t.Extent / Math.Clamp(e.Rows, 1, 40);
        if (lineH < 2f) return;

        var size = lineH * 0.8f;
        var scale = size / baseSize;
        var angle = Upright(Radians(e.Angle) + (e.FollowBody ? t.BodyAngle : 0f));
        var pick = Pick(e, t.Seed, options.Length);
        var drift = Environment.TickCount64 / 1000.0 * e.Scroll * 2.0 * t.Extent;

        var pad = new Vector2(reach + 2f * lineH);
        var cmd = BeginLoose(dl, centre - pad, centre + pad);
        var first = dl.VtxBuffer.Size;

        var rows = Math.Min((int)MathF.Ceiling(reach / lineH) + 1, 100);
        for (var r = -rows; r <= rows; r++)
        {
            var (unit, unitW) = WallUnit(options[Mod(pick + r, options.Length)]);
            var w = unitW * scale;
            if (w < 1f) continue;

            // Alternate rows sit half a unit over, like brickwork, and drift
            // the other way.
            var odd = (r & 1) != 0;
            var shift = (odd ? w * 0.5 - drift : drift) % w;
            if (shift < 0) shift += w;

            var reps = (int)MathF.Ceiling(2f * reach / w) + 2;
            var at = new Vector2(centre.X - reach - (float)shift, centre.Y + r * lineH - size * 0.5f);
            DrawStyled(dl, font, size, at, WallRow(unit, reps), e, angle);
        }

        var vtx = dl.VtxBuffer.Data;
        var end = dl.VtxBuffer.Size;
        if (MathF.Abs(angle) >= 1e-3f)
            for (var i = first; i < end; i++)
                vtx[i].Pos = centre + Rotate(vtx[i].Pos - centre, angle);

        // Every glyph is one quad. Keep those whose middle is on a blob,
        // faded towards its edge when feathered.
        var feather = Math.Clamp(e.Feather, 0f, 1f);
        for (var i = first; i < end; i += 4)
        {
            var n = Math.Min(4, end - i);
            var mid = Vector2.Zero;
            for (var j = 0; j < n; j++) mid += vtx[i + j].Pos;
            mid /= n;

            var a = 0f;
            foreach (var b in blobs)
            {
                var minHalf = MathF.Min(b.Half.X, b.Half.Y);
                a = MathF.Max(a, EdgeAlpha(b, Math.Clamp(b.Rounding, 0f, minHalf), feather * minHalf, mid));
            }

            if (a >= 1f) continue;
            for (var j = 0; j < n; j++) vtx[i + j].Col = Faded(vtx[i + j].Col, a);
        }

        EndLoose(dl, cmd, clipMin, clipMax);
    }

    private (string Unit, float Width) WallUnit(string line)
    {
        if (wallUnits.TryGetValue(line, out var u)) return u;
        if (wallUnits.Count > 256) wallUnits.Clear();
        var unit = line + WallGap;
        return wallUnits[line] = (unit, ImGui.CalcTextSize(unit).X);
    }

    private string WallRow(string unit, int reps)
    {
        if (wallRows.TryGetValue((unit, reps), out var row)) return row;
        if (wallRows.Count > 512) wallRows.Clear();
        return wallRows[(unit, reps)] = string.Concat(System.Linq.Enumerable.Repeat(unit, reps));
    }

    /// Shadow, outline, then the text, laid out at `at` before the caller
    /// turns it by `angle`. The shadow offset is turned back first, so it
    /// keeps falling the same way on screen.
    private static void DrawStyled(ImDrawListPtr dl, ImFontPtr font, float size, Vector2 at, string text,
                                   CensorEffect e, float angle)
    {
        if (e.Shadow)
        {
            var off = Rotate(e.ShadowOffset * size, -angle);
            var soft = Math.Clamp(e.ShadowSoftness, 0f, 1f) * size * 0.15f;
            if (soft < 0.5f)
            {
                dl.AddText(font, size, at + off, Colour(e.ShadowColor, e.Opacity), text);
            }
            else
            {
                // A faint ring of copies round a half-strength one reads as a blur.
                dl.AddText(font, size, at + off, Colour(e.ShadowColor, e.Opacity * 0.5f), text);
                var ring = Colour(e.ShadowColor, e.Opacity * 0.2f);
                for (var i = 0; i < 8; i++)
                {
                    var a = i * MathF.PI / 4f;
                    dl.AddText(font, size, at + off + new Vector2(MathF.Cos(a), MathF.Sin(a)) * soft, ring, text);
                }
            }
        }

        if (e.OutlineWidth > 0f)
        {
            var oc = Colour(e.OutlineColor, e.Opacity);
            var o = e.OutlineWidth;
            for (var i = 0; i < 8; i++)
            {
                var a = i * MathF.PI / 4f;
                dl.AddText(font, size, at + new Vector2(MathF.Cos(a), MathF.Sin(a)) * o, oc, text);
            }
        }

        dl.AddText(font, size, at, Colour(e.Color, e.Opacity), text);
    }

    /// ImGui drops glyphs outside the clip rect while laying text out, which
    /// is before we turn it. Lay out under a rect wide enough for any turn,
    /// then hand the draw commands the rect they should really clip to.
    private static int BeginLoose(ImDrawListPtr dl, Vector2 min, Vector2 max)
    {
        dl.PushClipRect(min, max, false);
        return dl.CmdBuffer.Size - 1;
    }

    private static unsafe void EndLoose(ImDrawListPtr dl, int firstCmd, Vector2 min, Vector2 max)
    {
        var clip = new Vector4(min.X, min.Y, MathF.Max(max.X, min.X), MathF.Max(max.Y, min.Y));
        var cmds = dl.CmdBuffer.Data;
        for (var i = Math.Max(firstCmd, 0); i < dl.CmdBuffer.Size; i++) cmds[i].ClipRect = clip;
        dl.PopClipRect();
    }

    private static int Mod(int a, int n) => (a % n + n) % n;

    // ================= geometry =================

    /// The blob's outline as a convex polygon in shapePts; returns its size.
    private int Shape(in Blob b)
    {
        var half = b.Half;
        var r = Math.Clamp(b.Rounding, 0f, MathF.Min(half.X, half.Y));
        if (r < 0.5f)
        {
            shapePts[0] = b.Min;
            shapePts[1] = new Vector2(b.Max.X, b.Min.Y);
            shapePts[2] = b.Max;
            shapePts[3] = new Vector2(b.Min.X, b.Max.Y);
            return 4;
        }

        return Arcs(shapePts, b.Min, b.Max, r);
    }

    /// A rounded rect as ShapeMax points, clockwise on screen from the
    /// top-left arc. Always that many, even unrounded (each corner's points
    /// then coincide), so two of them pair up point for point.
    private static int Arcs(Vector2[] into, Vector2 min, Vector2 max, float r)
    {
        Span<Vector2> corners = stackalloc Vector2[4]
        {
            new(min.X + r, min.Y + r), new(max.X - r, min.Y + r),
            new(max.X - r, max.Y - r), new(min.X + r, max.Y - r),
        };

        var n = 0;
        for (var c = 0; c < 4; c++)
        {
            var a0 = MathF.PI + c * MathF.PI / 2f;
            for (var s = 0; s <= ArcSegments; s++)
            {
                var a = a0 + s * (MathF.PI / 2f) / ArcSegments;
                into[n++] = corners[c] + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
            }
        }

        return n;
    }

    // ================= feathering =================

    /// Feathering for the fills that follow, over `feather` of the blob's
    /// radius. Off when that comes to under a pixel.
    private void SetFade(in Blob b, float feather)
    {
        var minHalf = MathF.Min(b.Half.X, b.Half.Y);
        fadeW = Math.Clamp(feather, 0f, 1f) * minHalf;
        fadeOn = fadeW >= 0.75f;
        if (!fadeOn) return;

        fadeBlob = b;
        fadeR = Math.Clamp(b.Rounding, 0f, minHalf);
        white = ImGui.GetFontTexUvWhitePixel();
        Arcs(fadeOuter, b.Min, b.Max, fadeR);
        Arcs(fadeInner, b.Min + new Vector2(fadeW), b.Max - new Vector2(fadeW), MathF.Max(fadeR - fadeW, 0f));
    }

    /// Fills the convex polygon src[..n], fading out towards the edge of the
    /// SetFade blob. The polygon is cut to the blob's solid middle and to
    /// each quad of its rim, so wherever the fade bends there is a vertex
    /// to carry it. Texture coordinates are uvAt + position * uvPerPx.
    private void FillFaded(ImDrawListPtr dl, Vector2[] src, int n, uint col, Vector2 uvAt, Vector2 uvPerPx)
    {
        if (n < 3) return;

        var lo = src[0];
        var hi = src[0];
        for (var i = 1; i < n; i++)
        {
            lo = Vector2.Min(lo, src[i]);
            hi = Vector2.Max(hi, src[i]);
        }

        var piece = ClipConvex(src, n, fadeInner, ShapeMax, fadeBlob.Centre, out var m);
        Emit(dl, piece, m, col, uvAt, uvPerPx);

        for (var k = 0; k < ShapeMax; k++)
        {
            var k1 = (k + 1) % ShapeMax;
            fadeQuad[0] = fadeOuter[k];
            fadeQuad[1] = fadeOuter[k1];
            fadeQuad[2] = fadeInner[k1];
            fadeQuad[3] = fadeInner[k];

            // Corners of an unrounded blob collapse to slivers; skip them.
            var d1 = fadeQuad[2] - fadeQuad[0];
            var d2 = fadeQuad[3] - fadeQuad[1];
            if (MathF.Abs(d1.X * d2.Y - d1.Y * d2.X) < 0.02f) continue;

            var qlo = Vector2.Min(Vector2.Min(fadeQuad[0], fadeQuad[1]), Vector2.Min(fadeQuad[2], fadeQuad[3]));
            var qhi = Vector2.Max(Vector2.Max(fadeQuad[0], fadeQuad[1]), Vector2.Max(fadeQuad[2], fadeQuad[3]));
            if (qhi.X < lo.X || qlo.X > hi.X || qhi.Y < lo.Y || qlo.Y > hi.Y) continue;

            var inside = (fadeQuad[0] + fadeQuad[1] + fadeQuad[2] + fadeQuad[3]) * 0.25f;
            piece = ClipConvex(src, n, fadeQuad, 4, inside, out m);
            Emit(dl, piece, m, col, uvAt, uvPerPx);
        }
    }

    /// src[..n] cut to the convex polygon poly[..pn]; `inside` is any point
    /// inside poly. The result is in one of the fade scratch arrays.
    private Vector2[] ClipConvex(Vector2[] src, int n, Vector2[] poly, int pn, Vector2 inside, out int m)
    {
        Array.Copy(src, fadeA, n);
        var cur = fadeA;
        var next = fadeB;
        m = n;

        for (var i = 0; i < pn && m >= 3; i++)
        {
            var a = poly[i];
            var edge = poly[(i + 1) % pn] - a;
            if (edge.LengthSquared() < 1e-6f) continue;

            var nrm = new Vector2(-edge.Y, edge.X);
            if (Vector2.Dot(inside - a, nrm) < 0f) nrm = -nrm;
            m = ClipHalf(cur, m, next, nrm, Vector2.Dot(nrm, a));
            (cur, next) = (next, cur);
        }

        return cur;
    }

    /// A convex polygon as a fan, each vertex faded by its own distance to
    /// the SetFade blob's edge, drawn with the draw list's current texture.
    private void Emit(ImDrawListPtr dl, Vector2[] pts, int m, uint col, Vector2 uvAt, Vector2 uvPerPx)
    {
        if (m < 3) return;

        dl.PrimReserve(3 * (m - 2), 3 * (m - 2));
        for (var i = 1; i + 1 < m; i++)
        {
            FadedVtx(dl, pts[0], col, uvAt, uvPerPx);
            FadedVtx(dl, pts[i], col, uvAt, uvPerPx);
            FadedVtx(dl, pts[i + 1], col, uvAt, uvPerPx);
        }
    }

    private void FadedVtx(ImDrawListPtr dl, Vector2 p, uint col, Vector2 uvAt, Vector2 uvPerPx)
        => dl.PrimVtx(p, uvAt + p * uvPerPx, Faded(col, EdgeAlpha(fadeBlob, fadeR, fadeW, p)));

    /// 1 deep inside the blob, falling to 0 at its edge over `w` pixels.
    /// Under a pixel of feather it is just inside (1) or out (0).
    private static float EdgeAlpha(in Blob b, float r, float w, Vector2 p)
    {
        var q = Vector2.Abs(p - b.Centre) - (b.Half - new Vector2(r));
        var dist = Vector2.Max(q, Vector2.Zero).Length() + MathF.Min(MathF.Max(q.X, q.Y), 0f) - r;
        return w < 0.75f ? (dist <= 0.5f ? 1f : 0f) : Math.Clamp(-dist / w, 0f, 1f);
    }

    private static uint Faded(uint col, float a)
        => (col & 0x00FFFFFFu) | ((uint)MathF.Round((col >> 24) * Math.Clamp(a, 0f, 1f)) << 24);

    /// Fills the part of the shape (shapePts[..n]) whose projection on
    /// `axis` lies in [lo, hi], moved by `offset`.
    private void FillBand(ImDrawListPtr dl, int n, Vector2 axis, float lo, float hi, Vector2 offset, uint col)
    {
        var m = ClipHalf(shapePts, n, clipA, axis, lo);
        m = ClipHalf(clipA, m, clipB, -axis, -hi);
        if (m < 3) return;

        if (offset != Vector2.Zero)
            for (var i = 0; i < m; i++) clipB[i] += offset;

        if (fadeOn) FillFaded(dl, clipB, m, col, white, Vector2.Zero);
        else dl.AddConvexPolyFilled(ref clipB[0], m, col);
    }

    /// Sutherland-Hodgman against one half-plane: keeps dot(p, axis) >= d.
    private static int ClipHalf(Vector2[] src, int n, Vector2[] dst, Vector2 axis, float d)
    {
        var m = 0;
        for (var i = 0; i < n; i++)
        {
            var a = src[i];
            var b = src[(i + 1) % n];
            var da = Vector2.Dot(a, axis) - d;
            var db = Vector2.Dot(b, axis) - d;

            if (da >= 0f) dst[m++] = a;
            if ((da >= 0f) != (db >= 0f) && m < dst.Length)
                dst[m++] = a + (b - a) * (da / (da - db));
            if (m >= dst.Length) break;
        }

        return m;
    }

    private static Vector2 Rotate(Vector2 v, float a)
    {
        var (s, c) = MathF.SinCos(a);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    private static float Radians(float degrees) => degrees * (MathF.PI / 180f);

    /// Keeps text and stickers the right way up when the body axis points
    /// screen-left (a character facing away).
    private static float Upright(float a)
    {
        a = MathF.IEEERemainder(a, 2f * MathF.PI);
        if (a > MathF.PI / 2f) a -= MathF.PI;
        else if (a < -MathF.PI / 2f) a += MathF.PI;
        return a;
    }

    // ================= randomness =================

    private static long Step(float perSecond)
        => perSecond <= 0f ? 0 : (long)(Environment.TickCount64 * (double)perSecond / 1000.0);

    /// Deterministic 0..1 from (seed, step, index).
    private static float Rand(int seed, long step, int index)
    {
        var h = (uint)seed * 0x9E3779B1u ^ (uint)step * 0x85EBCA77u ^ (uint)index * 0xC2B2AE3Du;
        h ^= h >> 16; h *= 0x7FEB352Du;
        h ^= h >> 15; h *= 0x846CA68Bu;
        h ^= h >> 16;
        return (h & 0xFFFFFF) / (float)0x1000000;
    }

    private static uint Colour(Vector4 c, float opacity)
        => ImGui.GetColorU32(c with { W = Math.Clamp(c.W * opacity, 0f, 1f) });

    // ================= textures =================

    /// The game frame as drawn before any ImGui, kept up to date by Dalamud
    /// while it lives. Null until the first capture lands.
    private IDalamudTextureWrap? ScreenTexture()
    {
        if (screenFailed) return null;
        screenUsed = frame;

        if (screen == null)
        {
            try
            {
                screen = Svc.Textures.CreateFromImGuiViewportAsync(
                    new ImGuiViewportTextureArgs
                    {
                        ViewportId = ImGui.GetMainViewport().ID,
                        AutoUpdate = true,
                        TakeBeforeImGuiRender = true,
                    },
                    "BoneCensor screen");
            }
            catch (Exception ex)
            {
                screenFailed = true;
                Svc.Log.Warning(ex, "[BoneCensor] Could not capture the screen; Pixelate falls back to blur");
                return null;
            }
        }

        if (screen.IsFaulted || screen.IsCanceled)
        {
            screenFailed = true;
            Svc.Log.Warning(screen.Exception, "[BoneCensor] Screen capture failed; Pixelate falls back to blur");
            screen = null;
            return null;
        }

        return screen.IsCompletedSuccessfully ? screen.Result : null;
    }

    private void DropScreen()
    {
        var task = screen;
        screen = null;
        task?.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) t.Result.Dispose();
        });
    }

    private IDalamudTextureWrap? NoiseTexture(bool grey)
    {
        if (noiseFailed) return null;
        if (grey ? noiseGrey != null : noiseColour != null) return grey ? noiseGrey : noiseColour;

        try
        {
            var bytes = new byte[NoiseSize * NoiseSize * 4];
            var rng = new Random(grey ? 1 : 2);
            for (var i = 0; i < bytes.Length; i += 4)
            {
                if (grey)
                {
                    var v = (byte)rng.Next(256);
                    bytes[i] = bytes[i + 1] = bytes[i + 2] = v;
                }
                else
                {
                    bytes[i] = (byte)rng.Next(256);
                    bytes[i + 1] = (byte)rng.Next(256);
                    bytes[i + 2] = (byte)rng.Next(256);
                }

                bytes[i + 3] = 255;
            }

            var tex = Svc.Textures.CreateFromRaw(RawImageSpecification.Rgba32(NoiseSize, NoiseSize), bytes,
                                                 "BoneCensor noise");
            if (grey) noiseGrey = tex;
            else noiseColour = tex;
            return tex;
        }
        catch (Exception ex)
        {
            noiseFailed = true;
            Svc.Log.Warning(ex, "[BoneCensor] Could not create the noise texture; noise layers are off");
            return null;
        }
    }

    /// A file, or one file of a folder chosen by the layer's cycle mode.
    private IDalamudTextureWrap? StickerFor(CensorEffect e, int seed)
    {
        var path = e.Path;
        if (string.IsNullOrWhiteSpace(path)) return null;

        var file = path;
        var files = FolderFiles(path);
        if (files != null)
        {
            if (files.Length == 0) return null;
            file = files[Pick(e, seed, files.Length)];
        }
        else if (!FileExists(path))
        {
            return null;
        }

        var key = (seed, e);
        if (Svc.Textures.GetFromFile(file).GetWrapOrDefault() is { } ready)
        {
            if (lastSticker.Count > 512) lastSticker.Clear();
            lastSticker[key] = file;
            return ready;
        }

        return lastSticker.TryGetValue(key, out var shown) && shown != file
            ? Svc.Textures.GetFromFile(shown).GetWrapOrDefault()
            : null;
    }

    /// Disk hits; painting runs per region per frame. Re-checked every couple
    /// of seconds so newly saved images still show up.
    private bool FileExists(string path)
    {
        var now = Environment.TickCount64;
        if (fileExists.TryGetValue(path, out var e) && now - e.CheckedAt < 2000) return e.Exists;

        var exists = File.Exists(path);
        fileExists[path] = (exists, now);
        return exists;
    }

    /// Null when `path` isn't a folder.
    private string[]? FolderFiles(string path)
    {
        var now = Environment.TickCount64;
        if (folders.TryGetValue(path, out var e) && now - e.CheckedAt < 2000) return e.Files;

        string[]? files = null;
        try
        {
            if (Directory.Exists(path))
            {
                var list = new List<string>();
                foreach (var f in Directory.EnumerateFiles(path))
                {
                    var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg") list.Add(f);
                }

                list.Sort(StringComparer.OrdinalIgnoreCase);
                files = list.ToArray();
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[BoneCensor] Can't list sticker folder {path}");
            files = Array.Empty<string>();
        }

        folders[path] = (files!, now);
        return files;
    }
}
