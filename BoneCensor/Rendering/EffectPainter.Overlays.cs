using System;
using System.Collections.Generic;
using System.Numerics;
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
        var pick = Pick(e, t.Seed, options);
        var drift = Environment.TickCount64 / 1000.0 * e.Scroll * 2.0 * t.Extent;

        // Shadow and outline are copies of the glyphs. Laying a row out costs
        // far more than copying its quads, and with both on every row was laid
        // out 18 times (half the censor's frame time in a crowd, 2026-12-16).
        // So each row is laid out once, in channel 1, and the copies are
        // written from its quads into channel 0, which is drawn under it.
        Span<(Vector2 Offset, CopyOf Of, float Alpha)> copies = stackalloc (Vector2, CopyOf, float)[MaxTextCopies];
        var copyCount = TextCopies(e.Shadow, e.ShadowOffset, e.ShadowSoftness, e.OutlineWidth, size, angle, copies);

        var pad = new Vector2(reach + 2f * lineH);
        var cmd = BeginLoose(dl, centre - pad, centre + pad);
        if (copyCount > 0)
        {
            dl.ChannelsSplit(2);
            dl.ChannelsSetCurrent(1);
        }

        var first = dl.VtxBuffer.Size;
        var textCol = Colour(e.Color, e.Opacity);
        wallLines.Clear();

        var rows = Math.Min((int)MathF.Ceiling(reach / lineH) + 1, 100);
        for (var r = -rows; r <= rows; r++)
        {
            var (unit, unitW) = WallUnit(options.Values[e.WallSameLine ? pick : Mod(pick + r, options.Count)]);
            var w = unitW * scale;
            if (w < 1f) continue;

            // Alternate rows sit half a unit over, like brickwork, and drift
            // the other way.
            var odd = (r & 1) != 0;
            var shift = (odd ? w * 0.5 - drift : drift) % w;
            if (shift < 0) shift += w;

            var reps = (int)MathF.Ceiling(2f * reach / w) + 2;
            var at = new Vector2(centre.X - reach - (float)shift, centre.Y + r * lineH - size * 0.5f);
            var row = WallRow(unit, reps);
            wallLines.Add((at, row));
            cost.TextDraws++;
            dl.AddText(font, size, at, textCol, row);
        }

        var feather = Math.Clamp(e.Feather, 0f, 1f);
        glyphs.Clear();
        TurnAndFade(dl, first, centre, angle, blobs, feather, copyCount > 0);

        if (copyCount > 0)
        {
            // The copies need the texture each glyph came from. Dalamud's
            // atlases can span several; when this text used more than one,
            // the copies are laid out like the text instead.
            var tex = OneTexture(dl);
            dl.ChannelsSetCurrent(0);
            var shadowCol = Colour(e.ShadowColor, e.Opacity);
            var outlineCol = Colour(e.OutlineColor, e.Opacity);

            if (tex is { } one)
            {
                dl.PushTextureID(one);
                for (var c = 0; c < copyCount; c++)
                {
                    var (off, of, alpha) = copies[c];
                    CopyGlyphs(dl, off, Faded(of == CopyOf.Shadow ? shadowCol : outlineCol, alpha));
                }

                dl.PopTextureID();
            }
            else
            {
                var copiesFirst = dl.VtxBuffer.Size;
                for (var c = 0; c < copyCount; c++)
                {
                    var (off, of, alpha) = copies[c];
                    var col = Faded(of == CopyOf.Shadow ? shadowCol : outlineCol, alpha);
                    var laidOff = Rotate(off, -angle);       // turned with the text below
                    foreach (var (at, row) in wallLines)
                        dl.AddText(font, size, at + laidOff, col, row);
                }

                TurnAndFade(dl, copiesFirst, centre, angle, blobs, feather, false);
            }

            cost.TextDraws += copyCount * wallLines.Count;
            dl.ChannelsMerge();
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

    private readonly List<(Vector2 At, string Row)> wallLines = new(64);

    /// Turns the glyph quads from `first` on round `centre`, then fades each
    /// by how far its middle is inside the blobs: those off every blob
    /// vanish. With `collect`, the ones that show go into `glyphs`.
    private unsafe void TurnAndFade(ImDrawListPtr dl, int first, Vector2 centre, float angle, List<Blob> blobs,
                                    float feather, bool collect)
    {
        var vtx = dl.VtxBuffer.Data;
        var end = dl.VtxBuffer.Size;
        if (MathF.Abs(angle) >= 1e-3f)
            for (var i = first; i < end; i++)
                vtx[i].Pos = centre + Rotate(vtx[i].Pos - centre, angle);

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

            if (collect && a > 0f && n == 4)
                glyphs.Add(new Glyph(vtx[i].Pos, vtx[i + 1].Pos, vtx[i + 2].Pos, vtx[i + 3].Pos,
                                     vtx[i].Uv, vtx[i + 1].Uv, vtx[i + 2].Uv, vtx[i + 3].Uv, a));

            if (a >= 1f) continue;
            for (var j = 0; j < n; j++) vtx[i + j].Col = Faded(vtx[i + j].Col, a);
        }
    }

    /// The one texture the current channel's commands draw with, or null
    /// when they use more than one (or none).
    private static unsafe ImTextureID? OneTexture(ImDrawListPtr dl)
    {
        ImTextureID? tex = null;
        var cmds = dl.CmdBuffer.Data;
        for (var i = 0; i < dl.CmdBuffer.Size; i++)
        {
            if (cmds[i].ElemCount == 0) continue;
            if (tex is { } t && !t.Equals(cmds[i].TextureId)) return null;
            tex = cmds[i].TextureId;
        }

        return tex;
    }

    /// One glyph's quad as drawn, and how much of it shows.
    private readonly record struct Glyph(Vector2 P0, Vector2 P1, Vector2 P2, Vector2 P3,
                                         Vector2 Uv0, Vector2 Uv1, Vector2 Uv2, Vector2 Uv3, float Alpha);

    private readonly List<Glyph> glyphs = new(1024);

    /// Most quads reserved at once: one reservation must stay well inside
    /// 16-bit indices, which PrimReserve starts a new vertex offset for.
    private const int CopyChunk = 2048;

    /// Every glyph in `glyphs` again, moved by `offset`, in `col` faded as
    /// the glyph is.
    private void CopyGlyphs(ImDrawListPtr dl, Vector2 offset, uint col)
    {
        for (var start = 0; start < glyphs.Count; start += CopyChunk)
        {
            var count = Math.Min(CopyChunk, glyphs.Count - start);
            dl.PrimReserve(6 * count, 4 * count);
            for (var g = start; g < start + count; g++)
            {
                var q = glyphs[g];
                dl.PrimQuadUV(q.P0 + offset, q.P1 + offset, q.P2 + offset, q.P3 + offset,
                              q.Uv0, q.Uv1, q.Uv2, q.Uv3, Faded(col, q.Alpha));
            }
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
