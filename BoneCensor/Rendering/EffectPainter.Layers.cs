using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using static BoneCensor.CensorMath;

namespace BoneCensor;

/// The layers drawn once per blob of a region.
internal sealed partial class EffectPainter
{
    /// AddBlurBehind ignores the draw list's clip rect, so a blur in a
    /// scrolled-away part of a window would still show outside it. Clip it
    /// here; a cut blob loses its rounding, which only happens mid-scroll.
    /// Under the UI the blob goes whole: the replay clips to the screen and
    /// keeps the rounding. Clipped, a circle bigger than the screen (the
    /// camera up close) became its square box, cut into slabs by a
    /// silhouette mask.
    private void BlurRect(ImDrawListPtr dl, in Blob b, float strength, Vector4 tint, float grain, float fade = 0f)
    {
        if (under?.Is(dl) == true)
        {
            if (b.Max.X - b.Min.X < 1f || b.Max.Y - b.Min.Y < 1f) return;
            cost.BlurPasses++;
            under.AddBlur(dl, b.Min, b.Max, strength, b.Rounding, tint, grain, fade);
            return;
        }

        var lo = Vector2.Max(b.Min, dl.GetClipRectMin());
        var hi = Vector2.Min(b.Max, dl.GetClipRectMax());
        if (hi.X - lo.X < 1f || hi.Y - lo.Y < 1f) return;

        var rounding = lo == b.Min && hi == b.Max ? b.Rounding : 0f;
        cost.BlurPasses++;
        ImGuiHelpers.AddBlurBehind(dl, lo, hi, strength, rounding, tint, default, grain);
    }

    /// AddBlurBehind has no soft edge, so a feathered blur is nested steps,
    /// each blurring over the last. The middle ends up blurred harder than
    /// an unfeathered one, never softer; the rim gets only the weakest step.
    /// Under the UI the blur is our own shader, which fades its edge itself:
    /// one pass, at the strength asked for.
    ///
    /// Grain: Dalamud's comes from a fixed noise image and the under-UI
    /// blur's from the pixel alone, so neither ever changes. With shaders,
    /// the blur goes without and BlurGrain lays fresh grain over it instead.
    private void Blur(ImDrawListPtr dl, in Blob b, in PaintTarget t, float strength, Vector4 tint, float grain,
                      float feather, float grainSpeed = 24f)
    {
        var ownGrain = grain > 0f && gpu.Usable && OnGpu(dl);
        var blurGrain = ownGrain ? 0f : grain;

        var w = Math.Clamp(feather, 0f, 1f) * MathF.Min(b.Half.X, b.Half.Y);
        if (w < 0.75f) BlurRect(dl, b, strength, tint, blurGrain);
        else if (under?.Is(dl) == true) BlurRect(dl, b, strength, tint, blurGrain, w);
        else
        {
            // Every step is a full blur pass, so small regions (far away) get
            // fewer: under 6 px a step, the steps wouldn't show anyway.
            var steps = Math.Clamp((int)(w / 6f), 2, 4);

            // Per-step tint that stacks up to the asked-for tint in the middle.
            var stepTint = tint with { W = 1f - MathF.Pow(1f - Math.Clamp(tint.W, 0f, 1f), 1f / steps) };
            for (var k = 0; k < steps; k++)
            {
                var inset = new Vector2(w * k / steps);
                var step = new Blob(b.Min + inset, b.Max - inset, MathF.Max(b.Rounding - inset.X, 0f));
                BlurRect(dl, step, strength * (k + 1) / steps, stepTint, blurGrain / steps);
            }
        }

        if (ownGrain) BlurGrain(dl, b, t, grain, grainSpeed);
    }

    /// A pixel's worth of grey grain over a blur, hashed anew `speed` times
    /// a second, faded with the blob's feather. Strength as the
    /// under-UI blur's was: about ±Grain/8 on a mid-grey.
    private void BlurGrain(ImDrawListPtr dl, in Blob b, in PaintTarget t, float grain, float speed)
    {
        var p = BlobParams(b, GpuShapes.Kind.Noise);
        p.Colour = new Vector4(1f, 1f, 1f, Math.Clamp(grain, 0f, 1f) * 0.25f);
        p.GridOrigin = t.Origin - new Vector2(t.Extent);
        p.Cell = 1f;
        p.Mono = 1f;
        p.Time = (uint)(Rand(t.Seed, Step(speed), 5) * 0x1000000);
        gpu.Queue(dl, p);
    }

    /// Where inside a cell Pixelate samples the frame, in cell units: the
    /// middle, or four points averaged so fine detail doesn't flicker.
    private static readonly Vector2[] SharpSamples = { new(0.5f, 0.5f) };
    private static readonly Vector2[] SmoothSamples =
        { new(0.25f, 0.25f), new(0.75f, 0.25f), new(0.25f, 0.75f), new(0.75f, 0.75f) };

    /// Real pixelation: every cell is drawn with the capture's texture at a
    /// single UV, so the whole cell is that one colour. Smoothing draws the
    /// cell once per sample, the k-th at 1/k opacity, which averages them.
    /// The grid sits on the screen, or on the region and turned with the
    /// body. Cells on the shape's edge are cut to it.
    private unsafe void Pixelate(ImDrawListPtr dl, in Blob b, in PaintTarget t, CensorEffect e)
    {
        if (!Screen(dl, out var tex))
        {
            // Not captured yet, or capture unavailable: still covered.
            Blur(dl, b, t, 8f, new Vector4(0f, 0f, 0f, 0.25f), 0.17f, e.Feather);
            return;
        }

        var vpPos = ImGuiHelpers.MainViewport.Pos;
        var vpSize = ImGuiHelpers.MainViewport.Size;
        if (vpSize.X < 1f || vpSize.Y < 1f) return;

        var size = b.Max - b.Min;
        var cell = MathF.Max(MathF.Max(e.CellSize, 2f), MathF.Sqrt(size.X * size.Y / MaxCells));
        var samples = e.Smooth ? SmoothSamples : SharpSamples;
        var n = Shape(b);

        // The grid: an origin and the two cell edges, one cell long.
        Vector2 origin, ax, ay;
        if (e.PinGrid)
        {
            var (sin, cos) = MathF.SinCos(t.BodyAngle);
            origin = t.Origin;
            ax = new Vector2(cos, sin) * cell;
            ay = new Vector2(-sin, cos) * cell;
        }
        else
        {
            // On the screen, so neighbouring blobs share cells.
            origin = vpPos;
            ax = new Vector2(cell, 0f);
            ay = new Vector2(0f, cell);
        }

        // On the GPU when it can: one quad, the cells worked out per pixel.
        // Only on the background list, whose display is the main viewport's;
        // the settings previews draw on the CPU.
        if (OnGpu(dl))
        {
            var p = BlobParams(b, GpuShapes.Kind.Pixelate);
            p.ViewPos = vpPos;
            p.ViewSize = vpSize;
            p.GridOrigin = origin;
            p.GridX = ax / cell;
            p.GridY = ay / cell;
            p.Cell = cell;
            p.Opacity = Math.Clamp(e.Opacity, 0f, 1f);
            p.Smooth = e.Smooth ? 1f : 0f;
            p.Frame = (nint)tex.Handle;

            if (gpu.Queue(dl, p))
            {
                cost.PixelQuads++;
                return;
            }
        }

        // Cells covering the blob, in grid steps.
        var ux = ax / (cell * cell);
        var uy = ay / (cell * cell);
        float i0 = float.MaxValue, i1 = float.MinValue, j0 = float.MaxValue, j1 = float.MinValue;
        foreach (var corner in stackalloc Vector2[] { b.Min, b.Max, new(b.Min.X, b.Max.Y), new(b.Max.X, b.Min.Y) })
        {
            var d = corner - origin;
            var gi = Vector2.Dot(d, ux);
            var gj = Vector2.Dot(d, uy);
            i0 = MathF.Min(i0, gi); i1 = MathF.Max(i1, gi);
            j0 = MathF.Min(j0, gj); j1 = MathF.Max(j1, gj);
        }

        // Cells wholly inside this are drawn whole; the rest are cut to the
        // shape and, when feathered, faded.
        var solid = fadeOn
            ? new Blob(b.Min + new Vector2(fadeW), b.Max - new Vector2(fadeW), MathF.Max(fadeR - fadeW, 0f))
            : b;
        var r = Math.Clamp(solid.Rounding, 0f, MathF.Min(solid.Half.X, solid.Half.Y));

        // Small cells fade well enough from their corners alone; big ones
        // need cutting along the fade.
        var quickFade = cell * 3f <= fadeW;

        dl.PushTextureID(tex);

        for (var j = (int)MathF.Floor(j0); j < (int)MathF.Ceiling(j1); j++)
        for (var i = (int)MathF.Floor(i0); i < (int)MathF.Ceiling(i1); i++)
        {
            var p0 = origin + ax * i + ay * j;
            var p1 = p0 + ax;
            var p2 = p1 + ay;
            var p3 = p0 + ay;

            var whole = InsideRounded(p0, solid, r) && InsideRounded(p1, solid, r) &&
                        InsideRounded(p2, solid, r) && InsideRounded(p3, solid, r);
            var m = 0;
            if (!whole)
            {
                // The shape cut to this cell's four sides.
                var axis = ax / cell;
                var down = ay / cell;
                m = ClipHalf(shapePts, n, clipA, axis, Vector2.Dot(p0, axis));
                m = ClipHalf(clipA, m, clipB, -axis, -Vector2.Dot(p1, axis));
                m = ClipHalf(clipB, m, clipA, down, Vector2.Dot(p0, down));
                m = ClipHalf(clipA, m, clipB, -down, -Vector2.Dot(p3, down));
                if (m < 3) continue;
            }

            for (var s = 0; s < samples.Length; s++)
            {
                var at = p0 + ax * samples[s].X + ay * samples[s].Y;
                var uv = Vector2.Clamp((at - vpPos) / vpSize, Vector2.Zero, Vector2.One);
                var col = Colour(Vector4.One, e.Opacity / (s + 1));
                cost.PixelQuads++;

                if (whole) dl.AddImageQuad(tex, p0, p1, p2, p3, uv, uv, uv, uv, col);
                else if (fadeOn && quickFade) Emit(dl, clipB, m, col, uv, Vector2.Zero);
                else if (fadeOn) FillFaded(dl, clipB, m, col, uv, Vector2.Zero);
                else
                    // Fan of triangles, each as a quad with its last corner doubled.
                    for (var k = 1; k + 1 < m; k++)
                        dl.AddImageQuad(tex, clipB[0], clipB[k], clipB[k + 1], clipB[k + 1], uv, uv, uv, uv, col);
            }
        }

        dl.PopTextureID();
    }

    /// Fake pixelation: blur, then lay a hard pixel grid over it, clipped to
    /// the shape. Reads as a mosaic without needing a downsample shader.
    private void Mosaic(ImDrawListPtr dl, in Blob b, CensorEffect e)
    {
        Blur(dl, b, default, MathF.Max(e.BlurStrength, 4f), e.Tint, 0f, e.Feather);   // no grain, so no target needed

        var alpha = e.GridAlpha * e.Opacity;
        if (alpha <= 0.001f) return;

        var col = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, alpha));
        var cell = MathF.Max(e.CellSize, 3f);

        if (OnGpu(dl))
        {
            var p = BlobParams(b, GpuShapes.Kind.Grid);
            p.Colour = GpuShapes.Rgba(col);
            p.Cell = cell;
            if (gpu.Queue(dl, p)) return;
        }

        var n = Shape(b);

        // Screen-anchored, so neighbouring blobs share one grid.
        for (var x = MathF.Floor(b.Min.X / cell) * cell; x < b.Max.X; x += cell)
            FillBand(dl, n, Vector2.UnitX, x - 0.5f, x + 0.5f, Vector2.Zero, col);
        for (var y = MathF.Floor(b.Min.Y / cell) * cell; y < b.Max.Y; y += cell)
            FillBand(dl, n, Vector2.UnitY, y - 0.5f, y + 0.5f, Vector2.Zero, col);
    }

    // ---- the GPU path (GpuShapes) ------------------------------------------

    /// Whether `dl` can take GPU draws: the background list, whose display
    /// is the main viewport's. The settings previews draw on the CPU.
    /// While drawing under the UI there's no ImGui frame, so only our list.
    private unsafe bool OnGpu(ImDrawListPtr dl)
        => under?.Active == true ? under.Is(dl) : dl.Handle == ImGui.GetBackgroundDrawList().Handle;

    /// The parameters every GPU draw of a blob shares: where, its shape, and
    /// its feather as set by SetFade.
    private GpuShapes.Params BlobParams(in Blob b, GpuShapes.Kind kind)
    {
        var vp = ImGui.GetMainViewport();
        return new GpuShapes.Params
        {
            DisplayPos = vp.Pos,
            DisplaySize = vp.Size,
            QuadMin = b.Min,
            QuadMax = b.Max,
            BlobCentre = b.Centre,
            BlobHalf = b.Half,
            Rounding = Math.Clamp(b.Rounding, 0f, MathF.Min(b.Half.X, b.Half.Y)),
            FadeW = fadeOn ? fadeW : 0f,
            Kind = kind,
        };
    }

    /// The whole blob filled and feathered on the GPU: `tex` at
    /// uvAt + position * uvPerPx times `col`, or `col` alone when tex is 0.
    /// False when it has to be drawn on the CPU.
    private bool GpuFill(ImDrawListPtr dl, in Blob b, uint col, nint tex, Vector2 uvAt, Vector2 uvPerPx)
    {
        if (!OnGpu(dl)) return false;
        var p = BlobParams(b, tex == 0 ? GpuShapes.Kind.Solid : GpuShapes.Kind.Fill);
        p.Colour = GpuShapes.Rgba(col);
        p.UvAt = uvAt;
        p.UvPerPx = uvPerPx;
        p.Frame = tex;
        return gpu.Queue(dl, p);
    }

    private void Box(ImDrawListPtr dl, in Blob b, CensorEffect e)
    {
        var fill = Colour(e.Color, e.Opacity);
        if (fadeOn)
        {
            if (!GpuFill(dl, b, fill, 0, Vector2.Zero, Vector2.Zero))
                FillFaded(dl, shapePts, Shape(b), fill, white, Vector2.Zero);
        }
        else dl.AddRectFilled(b.Min, b.Max, fill, b.Rounding);

        if (e.OutlineWidth <= 0f) return;

        // Feathered, the outline frames the solid middle; on the rim it
        // would fade away with everything else.
        var inset = fadeOn ? new Vector2(fadeW) : Vector2.Zero;
        var rounding = fadeOn ? MathF.Max(fadeR - fadeW, 0f) : b.Rounding;
        dl.AddRect(b.Min + inset, b.Max - inset, Colour(e.OutlineColor, e.Opacity), rounding, ImDrawFlags.None,
                   e.OutlineWidth);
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

        if (OnGpu(dl))
        {
            var p = BlobParams(b, GpuShapes.Kind.Bars);
            p.Colour = GpuShapes.Rgba(col);
            p.GridX = across;
            p.GridY = new Vector2(start, 0f);
            p.Cell = slot;
            p.Amount = 2f * half;
            p.Mode = count;
            if (gpu.Queue(dl, p)) return;
        }

        var n = Shape(b);
        for (var k = 0; k < count; k++)
        {
            var mid = start + (k + 0.5f) * slot;
            FillBand(dl, n, across, mid - half, mid + half, Vector2.Zero, col);
        }
    }

    /// Grain `GrainSize` px square, new `Speed` times a second. On the GPU
    /// each grain is hashed from its cell and the update, so every update is
    /// fresh grain. On the CPU (settings preview, no shaders) a pre-made
    /// texture is jumped to a new spot and flipped instead; its UVs stay
    /// inside the texture so no wrap sampler is assumed, and a region too big
    /// for the requested grain gets coarser grain.
    private void Noise(ImDrawListPtr dl, in Blob b, in PaintTarget t, CensorEffect e)
    {
        var step = Step(e.Speed);
        var col = Colour(e.Color, e.Opacity);

        if (OnGpu(dl))
        {
            var p = BlobParams(b, GpuShapes.Kind.Noise);
            p.Colour = GpuShapes.Rgba(col);
            // The region's corner, so a capsule's blobs share one grain.
            p.GridOrigin = t.Origin - new Vector2(t.Extent);
            p.Cell = MathF.Max(e.GrainSize, 1f);
            p.Mono = e.Monochrome ? 1f : 0f;
            // A whole number under 2^24, so the float carries it exactly.
            p.Time = (uint)(Rand(t.Seed, step, 0) * 0x1000000);
            if (gpu.Queue(dl, p)) return;
        }

        var tex = NoiseTexture(e.Monochrome);
        if (tex == null) return;

        var size = b.Max - b.Min;
        var grain = MathF.Max(MathF.Max(e.GrainSize, 1f), MathF.Max(size.X, size.Y) / NoiseSize);
        var span = size / (grain * NoiseSize);

        var uv0 = new Vector2(Rand(t.Seed, step, 1) * (1f - span.X), Rand(t.Seed, step, 2) * (1f - span.Y));
        var uv1 = uv0 + span;
        // Flipped either way at random, so the same patch doesn't just slide.
        if (Rand(t.Seed, step, 3) < 0.5f) (uv0.X, uv1.X) = (uv1.X, uv0.X);
        if (Rand(t.Seed, step, 4) < 0.5f) (uv0.Y, uv1.Y) = (uv1.Y, uv0.Y);

        if (!fadeOn || size.X < 1f || size.Y < 1f)
        {
            dl.AddImageRounded(tex.Handle, b.Min, b.Max, uv0, uv1, col, b.Rounding);
            return;
        }

        var uvPerPx = (uv1 - uv0) / size;
        var uvAt = uv0 - b.Min * uvPerPx;
        dl.PushTextureID(tex.Handle);
        FillFaded(dl, shapePts, Shape(b), col, uvAt, uvPerPx);
        dl.PopTextureID();
    }

    /// Bands of the shape knocked sideways in split colour, reshuffled
    /// `Speed` times a second. Doesn't move real pixels (the capture is
    /// uncensored, so moved pixels would show it); meant over a blur. On the
    /// GPU one quad hashes its own bands, so they differ from the CPU's.
    private void Glitch(ImDrawListPtr dl, in Blob b, in PaintTarget t, CensorEffect e)
    {
        var step = Step(e.Speed);
        var count = Math.Clamp(e.Count, 1, 24);
        var shift = e.Intensity * t.Extent;
        var top = t.Origin.Y - t.Extent;

        if (OnGpu(dl))
        {
            var p = BlobParams(b, GpuShapes.Kind.Glitch);
            // Wide enough for the bands' shifts either way.
            p.QuadMin.X -= MathF.Abs(shift);
            p.QuadMax.X += MathF.Abs(shift);
            p.GridY = new Vector2(0f, top);
            p.Cell = t.Extent;
            p.Amount = shift;
            p.Mode = count;
            p.Opacity = Math.Clamp(e.Opacity, 0f, 1f);
            p.Time = (uint)(Rand(t.Seed, step, 0) * 0x1000000);
            if (gpu.Queue(dl, p)) return;
        }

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
}
