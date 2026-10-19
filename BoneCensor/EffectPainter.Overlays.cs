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
            var (unit, unitW) = WallUnit(options[e.WallSameLine ? pick : Mod(pick + r, options.Length)]);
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
