using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor.UiPreview;

/// Draws ImGui's triangles into a picture, as the game's renderer would:
/// per-vertex colour times the texture, clipped, blended over what's there.
internal static unsafe class Raster
{
    internal sealed record Texture(int Width, int Height, byte[] Rgba);

    public static void Save(ImDrawDataPtr data, Dictionary<ulong, Texture> textures, int width, int height, string path)
    {
        // The game's world behind the window: a dark grey.
        var pixels = new Vector4[width * height];
        Array.Fill(pixels, new Vector4(0.12f, 0.12f, 0.13f, 1));
        var origin = data.DisplayPos;

        for (var l = 0; l < data.CmdListsCount; l++)
        {
            var list = new ImDrawListPtr(data.CmdLists[l]);
            for (var c = 0; c < list.CmdBuffer.Size; c++)
            {
                var cmd = list.CmdBuffer[c];
                if (cmd.UserCallback != null || cmd.ElemCount == 0) continue;
                textures.TryGetValue((ulong)cmd.TextureId.Handle, out var tex);
                var clip = cmd.ClipRect;
                var x0 = Math.Max(0, (int)MathF.Floor(clip.X - origin.X));
                var y0 = Math.Max(0, (int)MathF.Floor(clip.Y - origin.Y));
                var x1 = Math.Min(width, (int)MathF.Ceiling(clip.Z - origin.X));
                var y1 = Math.Min(height, (int)MathF.Ceiling(clip.W - origin.Y));
                if (x0 >= x1 || y0 >= y1) continue;

                for (var i = 0; i < cmd.ElemCount; i += 3)
                {
                    var a = list.VtxBuffer[(int)(list.IdxBuffer[(int)(cmd.IdxOffset + i)] + cmd.VtxOffset)];
                    var b = list.VtxBuffer[(int)(list.IdxBuffer[(int)(cmd.IdxOffset + i + 1)] + cmd.VtxOffset)];
                    var d = list.VtxBuffer[(int)(list.IdxBuffer[(int)(cmd.IdxOffset + i + 2)] + cmd.VtxOffset)];
                    Triangle(pixels, width, x0, y0, x1, y1, origin, a, b, d, tex);
                }
            }
        }

        WritePng(path, pixels, width, height);
    }

    private static Vector4 Colour(uint c) =>
        new Vector4(c & 0xFF, (c >> 8) & 0xFF, (c >> 16) & 0xFF, (c >> 24) & 0xFF) / 255f;

    private static float Edge(Vector2 a, Vector2 b, Vector2 p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    private static void Triangle(Vector4[] pixels, int width, int cx0, int cy0, int cx1, int cy1, Vector2 origin,
                                 ImDrawVert a, ImDrawVert b, ImDrawVert c, Texture? tex)
    {
        var pa = a.Pos - origin;
        var pb = b.Pos - origin;
        var pc = c.Pos - origin;
        var area = Edge(pa, pb, pc);
        if (MathF.Abs(area) < 1e-6f) return;
        if (area < 0)
        {
            (pb, pc) = (pc, pb);
            (b, c) = (c, b);
            area = -area;
        }

        var x0 = Math.Max(cx0, (int)MathF.Floor(MathF.Min(pa.X, MathF.Min(pb.X, pc.X))));
        var y0 = Math.Max(cy0, (int)MathF.Floor(MathF.Min(pa.Y, MathF.Min(pb.Y, pc.Y))));
        var x1 = Math.Min(cx1, (int)MathF.Ceiling(MathF.Max(pa.X, MathF.Max(pb.X, pc.X))));
        var y1 = Math.Min(cy1, (int)MathF.Ceiling(MathF.Max(pa.Y, MathF.Max(pb.Y, pc.Y))));
        var ca = Colour(a.Col);
        var cb = Colour(b.Col);
        var cc = Colour(c.Col);
        // Top-left rule, so pixels on an edge two triangles share are drawn once.
        static bool TopLeft(Vector2 from, Vector2 to) => (from.Y == to.Y && to.X < from.X) || to.Y < from.Y;
        var tlA = TopLeft(pb, pc);
        var tlB = TopLeft(pc, pa);
        var tlC = TopLeft(pa, pb);

        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            var p = new Vector2(x + 0.5f, y + 0.5f);
            var wa = Edge(pb, pc, p);
            var wb = Edge(pc, pa, p);
            var wc = Edge(pa, pb, p);
            if (wa < 0 || wb < 0 || wc < 0) continue;
            if ((wa == 0 && !tlA) || (wb == 0 && !tlB) || (wc == 0 && !tlC)) continue;
            wa /= area;
            wb /= area;
            wc /= area;

            var colour = ca * wa + cb * wb + cc * wc;
            if (tex != null)
            {
                var uv = a.Uv * wa + b.Uv * wb + c.Uv * wc;
                colour *= Sample(tex, uv);
            }
            if (colour.W <= 0) continue;

            ref var dst = ref pixels[y * width + x];
            var alpha = Math.Clamp(colour.W, 0, 1);
            dst = new Vector4(
                colour.X * alpha + dst.X * (1 - alpha),
                colour.Y * alpha + dst.Y * (1 - alpha),
                colour.Z * alpha + dst.Z * (1 - alpha),
                1);
        }
    }

    /// Bilinear, clamped, as the game samples the font atlas.
    private static Vector4 Sample(Texture t, Vector2 uv)
    {
        var fx = uv.X * t.Width - 0.5f;
        var fy = uv.Y * t.Height - 0.5f;
        var ix = (int)MathF.Floor(fx);
        var iy = (int)MathF.Floor(fy);
        var tx = fx - ix;
        var ty = fy - iy;
        Vector4 At(int x, int y)
        {
            x = Math.Clamp(x, 0, t.Width - 1);
            y = Math.Clamp(y, 0, t.Height - 1);
            var i = (y * t.Width + x) * 4;
            return new Vector4(t.Rgba[i], t.Rgba[i + 1], t.Rgba[i + 2], t.Rgba[i + 3]) / 255f;
        }
        var top = Vector4.Lerp(At(ix, iy), At(ix + 1, iy), tx);
        var bottom = Vector4.Lerp(At(ix, iy + 1), At(ix + 1, iy + 1), tx);
        return Vector4.Lerp(top, bottom, ty);
    }

    // ---- PNG ----------------------------------------------------------------

    private static void WritePng(string path, Vector4[] pixels, int width, int height)
    {
        var raw = new byte[(width * 3 + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var row = y * (width * 3 + 1);
            raw[row] = 0;
            for (var x = 0; x < width; x++)
            {
                var p = pixels[y * width + x];
                raw[row + 1 + x * 3] = (byte)Math.Clamp(p.X * 255 + 0.5f, 0, 255);
                raw[row + 2 + x * 3] = (byte)Math.Clamp(p.Y * 255 + 0.5f, 0, 255);
                raw[row + 3 + x * 3] = (byte)Math.Clamp(p.Z * 255 + 0.5f, 0, 255);
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);

        using var file = File.Create(path);
        file.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var header = new byte[13];
        BigEndian(header, 0, (uint)width);
        BigEndian(header, 4, (uint)height);
        header[8] = 8;  // bits per channel
        header[9] = 2;  // RGB
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", compressed.ToArray());
        Chunk(file, "IEND", Array.Empty<byte>());
    }

    private static void BigEndian(byte[] b, int at, uint v)
    {
        b[at] = (byte)(v >> 24);
        b[at + 1] = (byte)(v >> 16);
        b[at + 2] = (byte)(v >> 8);
        b[at + 3] = (byte)v;
    }

    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var head = new byte[8];
        BigEndian(head, 0, (uint)data.Length);
        for (var i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
        s.Write(head);
        s.Write(data);
        var crc = 0xFFFFFFFFu;
        for (var i = 4; i < 8; i++) crc = CrcTable[(crc ^ head[i]) & 0xFF] ^ (crc >> 8);
        foreach (var x in data) crc = CrcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        var tail = new byte[4];
        BigEndian(tail, 0, ~crc);
        s.Write(tail);
    }
}
