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
    private readonly Vector2[] shapePts = new Vector2[4 * (ArcSegments + 1)];
    private readonly Vector2[] clipA = new Vector2[4 * (ArcSegments + 1) + 8];
    private readonly Vector2[] clipB = new Vector2[4 * (ArcSegments + 1) + 8];
    private readonly List<Blob> layerBlobs = new(16);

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
            case EffectKind.Blur:
                foreach (var b in blobs) Blur(dl, b, e.BlurStrength, e.Tint, e.Grain);
                break;

            case EffectKind.Pixelate:
                foreach (var b in blobs) Pixelate(dl, b, e);
                break;

            case EffectKind.Mosaic:
                foreach (var b in blobs) Mosaic(dl, b, e);
                break;

            case EffectKind.Box:
                foreach (var b in blobs) Box(dl, b, e);
                break;

            case EffectKind.Bars:
                foreach (var b in blobs) Bars(dl, b, t, e);
                break;

            case EffectKind.Noise:
                foreach (var b in blobs) Noise(dl, b, t, e);
                break;

            case EffectKind.Glitch:
                foreach (var b in blobs) Glitch(dl, b, t, e);
                break;

            case EffectKind.Sticker:
                Sticker(dl, blobs, t, e);
                break;

            case EffectKind.Text:
                Text(dl, region with { Seed = t.Seed }, e, PickLine(e, t.Seed));
                break;
        }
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
        if (!lines.TryGetValue(e.Text, out var options))
        {
            if (lines.Count > 256) lines.Clear();
            var list = new List<string>();
            foreach (var l in e.Text.Split('\n'))
                if (l.Trim().Length > 0) list.Add(l.Trim());
            lines[e.Text] = options = list.ToArray();
        }

        return options.Length == 0 ? string.Empty : options[Pick(e, seed, options.Length)];
    }

    // ================= per-blob layers =================

    /// AddBlurBehind ignores the draw list's clip rect, so a blur in a
    /// scrolled-away part of a window would still show outside it. Clip it
    /// here; a cut blob loses its rounding, which only happens mid-scroll.
    private static void Blur(ImDrawListPtr dl, in Blob b, float strength, Vector4 tint, float grain)
    {
        var lo = Vector2.Max(b.Min, dl.GetClipRectMin());
        var hi = Vector2.Min(b.Max, dl.GetClipRectMax());
        if (hi.X - lo.X < 1f || hi.Y - lo.Y < 1f) return;

        var rounding = lo == b.Min && hi == b.Max ? b.Rounding : 0f;
        ImGuiHelpers.AddBlurBehind(dl, lo, hi, strength, rounding, tint, default, grain);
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
            Blur(dl, b, 8f, new Vector4(0f, 0f, 0f, 0.25f), 0.17f);
            return;
        }

        var vpPos = ImGuiHelpers.MainViewport.Pos;
        var vpSize = ImGuiHelpers.MainViewport.Size;
        if (vpSize.X < 1f || vpSize.Y < 1f) return;

        var size = b.Max - b.Min;
        var cell = MathF.Max(MathF.Max(e.CellSize, 2f), MathF.Sqrt(size.X * size.Y / MaxCells));
        var col = Colour(Vector4.One, e.Opacity);
        var r = Math.Clamp(b.Rounding, 0f, MathF.Min(b.Half.X, b.Half.Y));
        var n = Shape(b);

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

            if (InsideRounded(lo, b, r) && InsideRounded(hi, b, r) &&
                InsideRounded(new Vector2(lo.X, hi.Y), b, r) && InsideRounded(new Vector2(hi.X, lo.Y), b, r))
            {
                dl.AddImage(tex.Handle, lo, hi, uv, uv, col);
                continue;
            }

            var m = ClipHalf(shapePts, n, clipA, Vector2.UnitX, lo.X);
            m = ClipHalf(clipA, m, clipB, -Vector2.UnitX, -hi.X);
            m = ClipHalf(clipB, m, clipA, Vector2.UnitY, lo.Y);
            m = ClipHalf(clipA, m, clipB, -Vector2.UnitY, -hi.Y);

            // Fan of triangles, each as a quad with its last corner doubled.
            for (var i = 1; i + 1 < m; i++)
                dl.AddImageQuad(tex.Handle, clipB[0], clipB[i], clipB[i + 1], clipB[i + 1], uv, uv, uv, uv, col);
        }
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
        Blur(dl, b, MathF.Max(e.BlurStrength, 4f), e.Tint, 0f);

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
        dl.AddRectFilled(b.Min, b.Max, Colour(e.Color, e.Opacity), b.Rounding);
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

        dl.AddImageRounded(tex.Handle, b.Min, b.Max, new Vector2(ox, oy), new Vector2(ox, oy) + span,
                           Colour(e.Color, e.Opacity), b.Rounding);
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

        var first = dl.VtxBuffer.Size;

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

        var angle = Upright(Radians(e.Angle) + (e.FollowBody ? t.BodyAngle : 0f));
        if (MathF.Abs(angle) < 1e-3f) return;

        var vtx = dl.VtxBuffer.Data;
        for (var i = first; i < dl.VtxBuffer.Size; i++)
            vtx[i].Pos = t.Origin + Rotate(vtx[i].Pos - t.Origin, angle);
    }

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

        // Corner centres, clockwise on screen from top-left, each with its arc.
        Span<Vector2> corners = stackalloc Vector2[4]
        {
            new(b.Min.X + r, b.Min.Y + r), new(b.Max.X - r, b.Min.Y + r),
            new(b.Max.X - r, b.Max.Y - r), new(b.Min.X + r, b.Max.Y - r),
        };

        var n = 0;
        for (var c = 0; c < 4; c++)
        {
            var a0 = MathF.PI + c * MathF.PI / 2f;
            for (var s = 0; s <= ArcSegments; s++)
            {
                var a = a0 + s * (MathF.PI / 2f) / ArcSegments;
                shapePts[n++] = corners[c] + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
            }
        }

        return n;
    }

    /// Fills the part of the shape (shapePts[..n]) whose projection on
    /// `axis` lies in [lo, hi], moved by `offset`.
    private void FillBand(ImDrawListPtr dl, int n, Vector2 axis, float lo, float hi, Vector2 offset, uint col)
    {
        var m = ClipHalf(shapePts, n, clipA, axis, lo);
        m = ClipHalf(clipA, m, clipB, -axis, -hi);
        if (m < 3) return;

        if (offset != Vector2.Zero)
            for (var i = 0; i < m; i++) clipB[i] += offset;

        dl.AddConvexPolyFilled(ref clipB[0], m, col);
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
