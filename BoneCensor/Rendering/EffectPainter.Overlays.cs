using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using static BoneCensor.CensorMath;

namespace BoneCensor;

/// The layers drawn once per region: stickers and text.
internal sealed partial class EffectPainter
{
    private void Sticker(ImDrawListPtr dl, List<Blob> blobs, in PaintTarget t, CensorEffect e)
    {
        var tex = StickerFor(e, t);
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
    private unsafe void Text(ImDrawListPtr dl, in PaintTarget t, CensorEffect e, string text)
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
    /// next line of the list, or all repeat the chosen one.
    private unsafe void TextWall(ImDrawListPtr dl, List<Blob> blobs, in PaintTarget t, CensorEffect e)
    {
        var options = Lines(e, t);
        if (options.Count == 0) return;

        var font = ImGui.GetFont();
        if (font.FontSize < 1f) return;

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
        var scale = size / font.FontSize;
        var angle = Upright(Radians(e.Angle) + (e.FollowBody ? t.BodyAngle : 0f));
        var pick = Pick(e, t.Seed, options);
        var drift = Environment.TickCount64 / 1000.0 * e.Scroll * 2.0 * t.Extent;
        var feather = Math.Clamp(e.Feather, 0f, 1f);

        // The glyph quads are placed here, already turned, rather than laid
        // out with AddText and turned after: laying out cost most of the
        // wall, and most of the square it covered was outside the blobs
        // (drawn at alpha 0). Only glyphs that show are kept, with how much.
        var ux = Rotate(Vector2.UnitX, angle) * scale;
        var uy = Rotate(Vector2.UnitY, angle) * scale;
        var cullLo = lo - Vector2.One;          // EdgeAlpha counts half a pixel out as in
        var cullHi = hi + Vector2.One;
        glyphs.Clear();
        var zone = Tracy.Begin(PlaceZone);

        var rows = Math.Min((int)MathF.Ceiling(reach / lineH) + 1, 100);
        for (var r = -rows; r <= rows; r++)
        {
            var run = WallRun(font, options.Values[e.WallSameLine ? pick : Mod(pick + r, options.Count)]);
            var w = run.Width * scale;
            if (w < 1f || run.Glyphs.Length == 0) continue;
            cost.TextDraws++;

            // Alternate rows sit half a unit over, like brickwork, and drift
            // the other way.
            var odd = (r & 1) != 0;
            var shift = (odd ? w * 0.5 - drift : drift) % w;
            if (shift < 0) shift += w;

            // Row origin relative to the centre, in font units (ux, uy carry the scale).
            var y = (r * lineH - size * 0.5f) / scale;
            var reps = (int)MathF.Ceiling(2f * reach / w) + 2;
            for (var k = 0; k < reps; k++)
            {
                var x = (-reach - (float)shift + k * w) / scale;
                var origin = centre + ux * x + uy * y;
                foreach (var g in run.Glyphs)
                {
                    var p0 = origin + ux * g.Min.X + uy * g.Min.Y;
                    var p2 = origin + ux * g.Max.X + uy * g.Max.Y;
                    var mid = (p0 + p2) * 0.5f;
                    if (mid.X < cullLo.X || mid.Y < cullLo.Y || mid.X > cullHi.X || mid.Y > cullHi.Y) continue;

                    var a = 0f;
                    foreach (var b in blobs)
                    {
                        var minHalf = MathF.Min(b.Half.X, b.Half.Y);
                        a = MathF.Max(a, EdgeAlpha(b, Math.Clamp(b.Rounding, 0f, minHalf), feather * minHalf, mid));
                        if (a >= 1f) break;
                    }

                    if (a <= 0f) continue;
                    var p1 = origin + ux * g.Max.X + uy * g.Min.Y;
                    var p3 = origin + ux * g.Min.X + uy * g.Max.Y;
                    glyphs.Add(new Glyph(p0, p1, p2, p3, g.Uv0, new Vector2(g.Uv1.X, g.Uv0.Y), g.Uv1,
                                         new Vector2(g.Uv0.X, g.Uv1.Y), a, g.Texture));
                }
            }
        }

        Tracy.Value(zone, (ulong)glyphs.Count);
        Tracy.End(zone);
        if (glyphs.Count == 0) return;
        using var emitZone = Tracy.Scope(EmitZone);

        Span<(Vector2 Offset, CopyOf Of, float Alpha)> copies = stackalloc (Vector2, CopyOf, float)[MaxTextCopies];
        var copyCount = TextCopies(e.Shadow, e.ShadowOffset, e.ShadowSoftness, e.OutlineWidth, size, angle, copies);
        cost.TextDraws += copyCount * (2 * rows + 1);

        var pad = new Vector2(reach + 2f * lineH);
        var cmd = BeginLoose(dl, centre - pad, centre + pad);

        // Copies first, so they lie under the text. Where a glyph is
        // feathered, each group of copies (shadow, outline) is faded so the
        // group as a whole shows as much as the glyph does.
        int shadowN = 0, outlineN = 0;
        float shadowSum = 0f, outlineSum = 0f;
        for (var c = 0; c < copyCount; c++)
        {
            if (copies[c].Of == CopyOf.Shadow) { shadowN++; shadowSum += copies[c].Alpha; }
            else { outlineN++; outlineSum += copies[c].Alpha; }
        }

        if (copyCount > 0)
        {
            shadowFade.Clear();
            outlineFade.Clear();
            foreach (var g in glyphs)
            {
                shadowFade.Add(shadowN > 0 ? CopyFade(g.Alpha, shadowN, shadowSum / shadowN) : 0f);
                outlineFade.Add(outlineN > 0 ? CopyFade(g.Alpha, outlineN, outlineSum / outlineN) : 0f);
            }
        }

        var shadowCol = Colour(e.ShadowColor, e.Opacity);
        var outlineCol = Colour(e.OutlineColor, e.Opacity);
        for (var c = 0; c < copyCount; c++)
        {
            var (off, of, alpha) = copies[c];
            var shadow = of == CopyOf.Shadow;
            EmitGlyphs(dl, font, off, Faded(shadow ? shadowCol : outlineCol, alpha), shadow ? shadowFade : outlineFade);
        }

        EmitGlyphs(dl, font, Vector2.Zero, Colour(e.Color, e.Opacity), null);
        EndLoose(dl, cmd, clipMin, clipMax);
    }

    private static readonly nint PlaceZone = Tracy.Location("wall: place glyphs");
    private static readonly nint EmitZone = Tracy.Location("wall: emit");

    /// One glyph of a wall unit, in the font's own units from the pen.
    private readonly record struct RunGlyph(Vector2 Min, Vector2 Max, Vector2 Uv0, Vector2 Uv1, int Texture);

    private sealed class Run(RunGlyph[] glyphs, float width)
    {
        public readonly RunGlyph[] Glyphs = glyphs;
        public readonly float Width = width;
    }

    // Wall units by line, for the font they were made with: remade when the
    // font or its atlas changes (UVs and textures move on a rebuild).
    private readonly Dictionary<string, Run> wallRuns = new(StringComparer.Ordinal);
    private nint wallRunsFont;
    private nint wallRunsTex;

    /// `line` and the gap after it, as glyph quads at the font's size.
    private unsafe Run WallRun(ImFontPtr font, string line)
    {
        var atlas = font.ContainerAtlas;
        var tex = atlas.Textures.Size > 0 ? (nint)atlas.Textures[0].TexID.Handle : 0;
        if ((nint)font.Handle != wallRunsFont || tex != wallRunsTex || wallRuns.Count > 256)
        {
            wallRuns.Clear();
            wallRunsFont = (nint)font.Handle;
            wallRunsTex = tex;
        }

        if (wallRuns.TryGetValue(line, out var run)) return run;

        var list = new List<RunGlyph>(line.Length);
        var pen = 0f;
        foreach (var rune in (line + WallGap).EnumerateRunes())
        {
            var raw = font.FindGlyph((ushort)Math.Min(rune.Value, 0xFFFF));
            if (raw == null) continue;
            var g = new ImFontGlyphPtr(raw);
            if (g.Visible != 0)
                list.Add(new RunGlyph(new Vector2(pen + g.X0, g.Y0), new Vector2(pen + g.X1, g.Y1),
                                      new Vector2(g.U0, g.V0), new Vector2(g.U1, g.V1), (int)g.TextureIndex));
            pen += g.AdvanceX;
        }

        return wallRuns[line] = new Run(list.ToArray(), pen);
    }

    /// One glyph's quad as drawn, and how much of it shows.
    private readonly record struct Glyph(Vector2 P0, Vector2 P1, Vector2 P2, Vector2 P3,
                                         Vector2 Uv0, Vector2 Uv1, Vector2 Uv2, Vector2 Uv3, float Alpha,
                                         int Texture);

    private readonly List<Glyph> glyphs = new(1024);

    // Per glyph, the fade for its shadow and outline copies (see CopyFade).
    private readonly List<float> shadowFade = new(1024);
    private readonly List<float> outlineFade = new(1024);

    /// Most quads reserved at once: one reservation must stay well inside
    /// 16-bit indices, which PrimReserve starts a new vertex offset for.
    private const int CopyChunk = 2048;

    /// Every glyph in `glyphs`, moved by `offset`, in `col` faded as the
    /// glyph is (or by `fade`, per glyph, for copies), each with its atlas
    /// texture.
    private unsafe void EmitGlyphs(ImDrawListPtr dl, ImFontPtr font, Vector2 offset, uint col, List<float>? fade)
    {
        var all = CollectionsMarshal.AsSpan(glyphs);
        var fades = fade != null ? CollectionsMarshal.AsSpan(fade) : default;
        var rgb = col & 0x00FFFFFFu;
        var alpha = (float)(col >> 24);
        var atlas = font.ContainerAtlas;
        var texCount = atlas.Textures.Size;
        for (var tex = 0; tex < texCount; tex++)
        {
            var count = 0;
            foreach (ref readonly var g in all)
                if (g.Texture == tex) count++;
            if (count == 0) continue;

            dl.PushTextureID(atlas.Textures[tex].TexID);
            var g0 = 0;
            while (count > 0)
            {
                var n = Math.Min(CopyChunk, count);
                dl.PrimReserve(6 * n, 4 * n);

                // Written straight into what PrimReserve set aside, as
                // PrimQuadUV would: one native call a quad, 18 a glyph with
                // outline and soft shadow, was most of the wall's time.
                var list = dl.Handle;
                var vtx = list->VtxWritePtr;
                var idx = list->IdxWritePtr;
                var at = list->VtxCurrentIdx;
                for (var left = n; left > 0; g0++)
                {
                    ref readonly var q = ref all[g0];
                    if (q.Texture != tex) continue;
                    var a = fade != null ? fades[g0] : q.Alpha;
                    var c = rgb | ((uint)(alpha * Math.Clamp(a, 0f, 1f) + 0.5f) << 24);
                    vtx[0].Pos = q.P0 + offset; vtx[0].Uv = q.Uv0; vtx[0].Col = c;
                    vtx[1].Pos = q.P1 + offset; vtx[1].Uv = q.Uv1; vtx[1].Col = c;
                    vtx[2].Pos = q.P2 + offset; vtx[2].Uv = q.Uv2; vtx[2].Col = c;
                    vtx[3].Pos = q.P3 + offset; vtx[3].Uv = q.Uv3; vtx[3].Col = c;
                    idx[0] = (ushort)at;
                    idx[1] = (ushort)(at + 1);
                    idx[2] = (ushort)(at + 2);
                    idx[3] = (ushort)at;
                    idx[4] = (ushort)(at + 2);
                    idx[5] = (ushort)(at + 3);
                    vtx += 4;
                    idx += 6;
                    at += 4;
                    left--;
                }

                list->VtxWritePtr = vtx;
                list->IdxWritePtr = idx;
                list->VtxCurrentIdx = at;
                count -= n;
            }

            dl.PopTextureID();
        }
    }

    /// Shadow, outline, then the text, laid out at `at` before the caller
    /// turns it by `angle`. The shadow offset is turned back first, so it
    /// keeps falling the same way on screen.
    private void DrawStyled(ImDrawListPtr dl, ImFontPtr font, float size, Vector2 at, string text,
                            CensorEffect e, float angle)
    {
        if (e.Shadow)
        {
            var off = Rotate(e.ShadowOffset * size, -angle);
            var soft = Math.Clamp(e.ShadowSoftness, 0f, 1f) * size * 0.15f;
            if (soft < 0.5f)
            {
                cost.TextDraws++;
                dl.AddText(font, size, at + off, Colour(e.ShadowColor, e.Opacity), text);
            }
            else
            {
                // A faint ring of copies round a half-strength one reads as a blur.
                cost.TextDraws++;
                dl.AddText(font, size, at + off, Colour(e.ShadowColor, e.Opacity * 0.5f), text);
                var ring = Colour(e.ShadowColor, e.Opacity * 0.2f);
                cost.TextDraws += 8;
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
            cost.TextDraws += 8;
            for (var i = 0; i < 8; i++)
            {
                var a = i * MathF.PI / 4f;
                dl.AddText(font, size, at + new Vector2(MathF.Cos(a), MathF.Sin(a)) * o, oc, text);
            }
        }

        cost.TextDraws++;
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
}
