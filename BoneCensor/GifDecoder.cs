using System;
using System.Collections.Generic;

namespace BoneCensor;

/// An animated GIF as whole RGBA frames, each already composed over the
/// ones before it the way a browser would show it.
internal sealed class GifImage
{
    public int Width;
    public int Height;
    public readonly List<byte[]> Frames = new();

    /// How long each frame shows, in milliseconds.
    public readonly List<int> DelaysMs = new();

    public int TotalMs
    {
        get
        {
            var t = 0;
            foreach (var d in DelaysMs) t += d;
            return t;
        }
    }

    /// The frame showing `ms` into the loop.
    public int FrameAt(long ms) => FrameAt(DelaysMs, ms);

    /// The frame showing `ms` into a loop of frames lasting `delays`.
    public static int FrameAt(IReadOnlyList<int> delays, long ms)
    {
        var total = 0L;
        foreach (var d in delays) total += Math.Max(d, 0);
        if (delays.Count <= 1 || total <= 0) return 0;

        var at = ms % total;
        for (var i = 0; i < delays.Count; i++)
        {
            if (at < delays[i]) return i;
            at -= Math.Max(delays[i], 0);
        }

        return delays.Count - 1;
    }
}

/// Decodes GIF87a/89a: LZW, local and global palettes, transparency,
/// interlacing and the three disposal methods. Damaged files give the
/// frames decoded before the damage; nothing at all gives null. Pure, so
/// it can be tested.
internal static class GifDecoder
{
    /// Browsers show frames asking for less than this at 100 ms instead.
    private const int MinDelayMs = 20;

    public static GifImage? Decode(byte[] data, int maxFrames = 300, long maxPixels = 32L * 1024 * 1024)
    {
        try
        {
            return DecodeUnchecked(data, maxFrames, maxPixels);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
        {
            return null;
        }
    }

    private static GifImage? DecodeUnchecked(byte[] d, int maxFrames, long maxPixels)
    {
        if (d.Length < 13 || d[0] != 'G' || d[1] != 'I' || d[2] != 'F') return null;

        var img = new GifImage { Width = U16(d, 6), Height = U16(d, 8) };
        if (img.Width == 0 || img.Height == 0 || (long)img.Width * img.Height > maxPixels) return null;

        var pos = 13;
        var packed = d[10];
        var global = (packed & 0x80) != 0 ? ReadPalette(d, ref pos, 2 << (packed & 7)) : null;

        var canvas = new byte[img.Width * img.Height * 4];
        byte[]? saved = null;

        // Graphic control for the next image, and the last image's cleanup.
        int delay = 0, disposal = 0, transparent = -1;
        int prevDisposal = 0, px = 0, py = 0, pw = 0, ph = 0;

        while (pos < d.Length && img.Frames.Count < maxFrames &&
               (long)(img.Frames.Count + 1) * img.Width * img.Height <= maxPixels)
        {
            try
            {
                if (!NextBlock()) break;
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
            {
                break;                                // cut short: keep what decoded
            }
        }

        return img.Frames.Count == 0 ? null : img;

        // One block; false at the end of the file or on a damaged block.
        bool NextBlock()
        {
            var block = d[pos++];
            if (block == 0x3B) return false;          // trailer

            if (block == 0x21)                        // extension
            {
                var label = d[pos++];
                if (label == 0xF9 && d[pos] >= 4)
                {
                    var flags = d[pos + 1];
                    disposal = (flags >> 2) & 7;
                    delay = U16(d, pos + 2) * 10;
                    transparent = (flags & 1) != 0 ? d[pos + 4] : -1;
                }

                SkipBlocks(d, ref pos);
                return true;
            }

            if (block != 0x2C) return false;          // not an image: damaged

            int x = U16(d, pos), y = U16(d, pos + 2), w = U16(d, pos + 4), h = U16(d, pos + 6);
            var imgPacked = d[pos + 8];
            pos += 9;
            var local = (imgPacked & 0x80) != 0 ? ReadPalette(d, ref pos, 2 << (imgPacked & 7)) : null;
            var palette = local ?? global;
            var interlaced = (imgPacked & 0x40) != 0;

            var minCode = d[pos++];
            var lzw = ReadBlocks(d, ref pos);
            if (palette == null || minCode is < 1 or > 11) return false;

            // The last frame's cleanup, before this one is drawn over it.
            if (prevDisposal == 2) Clear(canvas, img.Width, img.Height, px, py, pw, ph);
            else if (prevDisposal == 3 && saved != null) Buffer.BlockCopy(saved, 0, canvas, 0, canvas.Length);

            if (disposal == 3)
            {
                saved ??= new byte[canvas.Length];
                Buffer.BlockCopy(canvas, 0, saved, 0, canvas.Length);
            }

            var indices = new byte[w * h];
            var count = Lzw(lzw, minCode, indices);
            Draw(canvas, img.Width, img.Height, indices, count, x, y, w, h, interlaced, palette, transparent);

            img.Frames.Add((byte[])canvas.Clone());
            img.DelaysMs.Add(delay < MinDelayMs ? 100 : delay);

            prevDisposal = disposal;
            (px, py, pw, ph) = (x, y, w, h);
            delay = disposal = 0;
            transparent = -1;
            return true;
        }
    }

    private static int U16(byte[] d, int at) => d[at] | (d[at + 1] << 8);

    private static byte[] ReadPalette(byte[] d, ref int pos, int colours)
    {
        var p = new byte[colours * 3];
        Buffer.BlockCopy(d, pos, p, 0, p.Length);
        pos += p.Length;
        return p;
    }

    private static void SkipBlocks(byte[] d, ref int pos)
    {
        while (d[pos] != 0) pos += d[pos] + 1;
        pos++;
    }

    private static byte[] ReadBlocks(byte[] d, ref int pos)
    {
        var start = pos;
        var total = 0;
        while (d[pos] != 0)
        {
            total += d[pos];
            pos += d[pos] + 1;
        }

        pos++;
        var data = new byte[total];
        var at = 0;
        for (var p = start; d[p] != 0; p += d[p] + 1)
        {
            Buffer.BlockCopy(d, p + 1, data, at, d[p]);
            at += d[p];
        }

        return data;
    }

    /// Decodes into `output`; returns how many indices it got.
    private static int Lzw(byte[] data, int minCode, byte[] output)
    {
        var clear = 1 << minCode;
        var end = clear + 1;
        var size = minCode + 1;
        var next = clear + 2;

        var prefix = new short[4096];
        var suffix = new byte[4096];
        var stack = new byte[4097];
        for (var i = 0; i < clear; i++) suffix[i] = (byte)i;

        int old = -1, first = 0, outAt = 0;
        int bits = 0, bitCount = 0, at = 0;

        while (outAt < output.Length)
        {
            while (bitCount < size && at < data.Length)
            {
                bits |= data[at++] << bitCount;
                bitCount += 8;
            }

            if (bitCount < size) break;               // out of data
            var code = bits & ((1 << size) - 1);
            bits >>= size;
            bitCount -= size;

            if (code == clear)
            {
                size = minCode + 1;
                next = clear + 2;
                old = -1;
                continue;
            }

            if (code == end) break;

            if (old == -1)
            {
                if (code >= clear) break;             // damaged
                output[outAt++] = suffix[code];
                old = first = code;
                continue;
            }

            var current = code;
            var top = 0;
            if (code >= next)
            {
                if (code > next) break;               // damaged
                stack[top++] = (byte)first;
                code = old;
            }

            while (code >= clear)
            {
                stack[top++] = suffix[code];
                code = prefix[code];
            }

            first = suffix[code];
            stack[top++] = (byte)first;
            while (top > 0 && outAt < output.Length) output[outAt++] = stack[--top];

            if (next < 4096)
            {
                prefix[next] = (short)old;
                suffix[next] = (byte)first;
                next++;
                if (next == 1 << size && size < 12) size++;
            }

            old = current;
        }

        return outAt;
    }

    private static void Draw(byte[] canvas, int cw, int ch, byte[] indices, int count, int x, int y, int w, int h,
                             bool interlaced, byte[] palette, int transparent)
    {
        var colours = palette.Length / 3;
        for (var n = 0; n < count; n++)
        {
            var row = n / w;
            var col = n % w;
            if (interlaced) row = InterlacedRow(row, h);

            var cx = x + col;
            var cy = y + row;
            if (cx >= cw || cy >= ch) continue;

            var idx = indices[n];
            if (idx == transparent || idx >= colours) continue;

            var o = (cy * cw + cx) * 4;
            canvas[o] = palette[idx * 3];
            canvas[o + 1] = palette[idx * 3 + 1];
            canvas[o + 2] = palette[idx * 3 + 2];
            canvas[o + 3] = 255;
        }
    }

    /// Interlaced images store rows 0, 8, 16...; then 4, 12...; then 2, 6...;
    /// then 1, 3...; this maps a stored row to its place.
    internal static int InterlacedRow(int stored, int h)
    {
        var pass1 = (h + 7) / 8;
        if (stored < pass1) return stored * 8;
        stored -= pass1;

        var pass2 = (h + 3) / 8;
        if (stored < pass2) return stored * 8 + 4;
        stored -= pass2;

        var pass3 = (h + 1) / 4;
        if (stored < pass3) return stored * 4 + 2;
        stored -= pass3;

        return stored * 2 + 1;
    }

    private static void Clear(byte[] canvas, int cw, int ch, int x, int y, int w, int h)
    {
        for (var row = y; row < Math.Min(y + h, ch); row++)
        {
            var from = (row * cw + x) * 4;
            var len = Math.Min(w, cw - x) * 4;
            if (len > 0) Array.Clear(canvas, from, len);
        }
    }
}
