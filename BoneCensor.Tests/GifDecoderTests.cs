using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BoneCensor.Tests;

public class GifDecoderTests
{
    // ---- against files from a real encoder (Pillow; see tools/) ----

    [Theory]
    [InlineData("flat.gif")]
    [InlineData("partial.gif")]
    public void MatchesPillowFrameForFrame(string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var gif = GifDecoder.Decode(File.ReadAllBytes(Path.Combine(dir, name)));
        var meta = JObject.Parse(File.ReadAllText(Path.Combine(dir, name + ".json")));
        var want = File.ReadAllBytes(Path.Combine(dir, name + ".rgba"));

        Assert.NotNull(gif);
        Assert.Equal((int)meta["width"]!, gif!.Width);
        Assert.Equal((int)meta["height"]!, gif.Height);
        Assert.Equal((int)meta["frames"]!, gif.Frames.Count);
        Assert.Equal(meta["delays"]!.Select(d => (int)d).ToArray(), gif.DelaysMs.ToArray());

        var size = gif.Width * gif.Height * 4;
        for (var f = 0; f < gif.Frames.Count; f++)
            AssertSameImage(want.AsSpan(f * size, size), gif.Frames[f], gif.Width, $"frame {f}");
    }

    // ---- against GIFs written here, for what Pillow won't write ----

    private static readonly byte[] Red = { 255, 0, 0, 255 };
    private static readonly byte[] Green = { 0, 255, 0, 255 };
    private static readonly byte[] Blue = { 0, 0, 255, 255 };
    private static readonly byte[] Clear = { 0, 0, 0, 0 };

    [Fact]
    public void InterlacedRowsLandInPlace()
    {
        // Each row is its own colour index, written in interlaced order.
        const int h = 11;
        var rows = Enumerable.Range(0, h).Select(r => GifDecoder.InterlacedRow(r, h)).ToArray();
        Assert.Equal(Enumerable.Range(0, h), rows.OrderBy(r => r));

        var pixels = new List<byte>();
        foreach (var r in rows) pixels.Add((byte)(r % 3));
        var gif = GifDecoder.Decode(new GifWriter(1, h).Frame(0, 0, 1, h, pixels.ToArray(), interlaced: true).Build());

        Assert.NotNull(gif);
        for (var y = 0; y < h; y++)
            Assert.Equal(Palette(y % 3), Pixel(gif!.Frames[0], 1, 0, y));
    }

    [Fact]
    public void DisposeToBackgroundClearsTheLastFramesRectangle()
    {
        var gif = GifDecoder.Decode(new GifWriter(4, 4)
            .Frame(0, 0, 2, 2, Fill(4, 0), disposal: 2)
            .Frame(2, 2, 2, 2, Fill(4, 1))
            .Build())!;

        Assert.Equal(Red, Pixel(gif.Frames[0], 4, 0, 0));
        Assert.Equal(Clear, Pixel(gif.Frames[1], 4, 0, 0));
        Assert.Equal(Green, Pixel(gif.Frames[1], 4, 3, 3));
    }

    [Fact]
    public void DisposeToPreviousPutsTheOldCanvasBack()
    {
        var gif = GifDecoder.Decode(new GifWriter(4, 4)
            .Frame(0, 0, 4, 4, Fill(16, 0))
            .Frame(0, 0, 2, 2, Fill(4, 1), disposal: 3)
            .Frame(3, 3, 1, 1, Fill(1, 2))
            .Build())!;

        Assert.Equal(Green, Pixel(gif.Frames[1], 4, 0, 0));
        Assert.Equal(Red, Pixel(gif.Frames[2], 4, 0, 0));
        Assert.Equal(Blue, Pixel(gif.Frames[2], 4, 3, 3));
    }

    [Fact]
    public void TransparentPixelsLeaveWhatIsUnder()
    {
        var gif = GifDecoder.Decode(new GifWriter(2, 1)
            .Frame(0, 0, 2, 1, new byte[] { 0, 0 })
            .Frame(0, 0, 2, 1, new byte[] { 3, 1 }, transparent: 3)
            .Build())!;

        Assert.Equal(Red, Pixel(gif.Frames[1], 2, 0, 0));
        Assert.Equal(Green, Pixel(gif.Frames[1], 2, 1, 0));
    }

    [Fact]
    public void ShortDelaysPlayAtATenthOfASecond()
    {
        var gif = GifDecoder.Decode(new GifWriter(1, 1)
            .Frame(0, 0, 1, 1, Fill(1, 0), delayCs: 1)
            .Frame(0, 0, 1, 1, Fill(1, 1), delayCs: 25)
            .Build())!;

        Assert.Equal(new[] { 100, 250 }, gif.DelaysMs);
        Assert.Equal(0, gif.FrameAt(99));
        Assert.Equal(1, gif.FrameAt(100));
        Assert.Equal(0, gif.FrameAt(350));
    }

    [Fact]
    public void DamageKeepsTheFramesBeforeIt()
    {
        var bytes = new GifWriter(2, 2)
            .Frame(0, 0, 2, 2, Fill(4, 0))
            .Frame(0, 0, 2, 2, Fill(4, 1))
            .Build();

        // Cut halfway into the second frame.
        var cut = bytes.AsSpan(0, bytes.Length - 8).ToArray();
        var gif = GifDecoder.Decode(cut);

        Assert.NotNull(gif);
        Assert.Equal(Red, Pixel(gif!.Frames[0], 2, 1, 1));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { (byte)'P', (byte)'N', (byte)'G' })]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 0, 0, 0, 0, 0, 0, 0 })]
    public void NotAGifGivesNull(byte[] bytes) => Assert.Null(GifDecoder.Decode(bytes));

    [Fact]
    public void FrameAndPixelLimitsHold()
    {
        var w = new GifWriter(2, 2);
        for (var i = 0; i < 10; i++) w.Frame(0, 0, 2, 2, Fill(4, (byte)(i % 3)));
        var bytes = w.Build();

        Assert.Equal(4, GifDecoder.Decode(bytes, maxFrames: 4)!.Frames.Count);
        Assert.Equal(3, GifDecoder.Decode(bytes, maxPixels: 12)!.Frames.Count);
        Assert.Null(GifDecoder.Decode(bytes, maxPixels: 3));
    }

    // ---- helpers ----

    private static byte[] Fill(int n, byte index) => Enumerable.Repeat(index, n).ToArray();

    private static byte[] Palette(int index) => index switch { 0 => Red, 1 => Green, 2 => Blue, _ => Clear };

    private static byte[] Pixel(byte[] frame, int width, int x, int y)
        => frame.AsSpan((y * width + x) * 4, 4).ToArray();

    private static void AssertSameImage(ReadOnlySpan<byte> want, byte[] got, int width, string what)
    {
        for (var i = 0; i < want.Length; i += 4)
        {
            // Pillow leaves colour under fully transparent pixels undefined.
            if (want[i + 3] == 0 && got[i + 3] == 0) continue;
            if (want.Slice(i, 4).SequenceEqual(got.AsSpan(i, 4))) continue;

            var p = i / 4;
            Assert.Fail($"{what}: pixel ({p % width}, {p / width}) is " +
                        $"{string.Join(",", got.AsSpan(i, 4).ToArray())}, want {string.Join(",", want.Slice(i, 4).ToArray())}");
        }
    }

    /// Writes GIFs with a 4-colour global palette (red, green, blue, black),
    /// LZW-coded without compression: a clear code every two pixels keeps
    /// every code 3 bits wide.
    private sealed class GifWriter(int width, int height)
    {
        private readonly List<byte> body = new();

        public GifWriter Frame(int x, int y, int w, int h, byte[] pixels, int disposal = 1, int transparent = -1,
                               int delayCs = 10, bool interlaced = false)
        {
            body.AddRange(new byte[]
            {
                0x21, 0xF9, 4, (byte)((disposal << 2) | (transparent >= 0 ? 1 : 0)),
                (byte)delayCs, (byte)(delayCs >> 8), (byte)Math.Max(transparent, 0), 0,
            });

            body.Add(0x2C);
            foreach (var v in new[] { x, y, w, h }) { body.Add((byte)v); body.Add((byte)(v >> 8)); }
            body.Add((byte)(interlaced ? 0x40 : 0));

            const int minCode = 2, clear = 4, end = 5;
            body.Add(minCode);

            var bits = new List<bool>();
            void Code(int c) { for (var b = 0; b < 3; b++) bits.Add(((c >> b) & 1) != 0); }
            for (var i = 0; i < pixels.Length; i++)
            {
                if (i % 2 == 0) Code(clear);
                Code(pixels[i]);
            }

            Code(end);

            var data = new List<byte>();
            for (var i = 0; i < bits.Count; i += 8)
            {
                byte v = 0;
                for (var b = 0; b < 8 && i + b < bits.Count; b++) if (bits[i + b]) v |= (byte)(1 << b);
                data.Add(v);
            }

            for (var i = 0; i < data.Count; i += 255)
            {
                var n = Math.Min(255, data.Count - i);
                body.Add((byte)n);
                body.AddRange(data.GetRange(i, n));
            }

            body.Add(0);
            return this;
        }

        public byte[] Build()
        {
            var gif = new List<byte>();
            gif.AddRange("GIF89a"u8.ToArray());
            gif.AddRange(new[] { (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), (byte)0x81, (byte)0, (byte)0 });
            gif.AddRange(new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0 });
            gif.AddRange(body);
            gif.Add(0x3B);
            return gif.ToArray();
        }
    }
}
