using System;
using System.Linq;

namespace BoneCensor;

/// The characters the ASCII layer draws, as 8x8 bitmaps in one row: an R8
/// texture GpuShapes uploads once. Sorted by how much of their cell they
/// fill, so shapes.hlsl picks the glyph for a cell's brightness by index
/// alone (darkest = the space). GLYPHS in shapes.hlsl must equal Count.
internal static class AsciiGlyphs
{
    public const int Size = 8;

    // '#' = ink. Rows top to bottom.
    private static readonly (char Char, string[] Rows)[] Bitmaps =
    {
        (' ', new[] { "........", "........", "........", "........", "........", "........", "........", "........" }),
        ('.', new[] { "........", "........", "........", "........", "........", "...##...", "...##...", "........" }),
        (':', new[] { "........", "...##...", "...##...", "........", "........", "...##...", "...##...", "........" }),
        ('-', new[] { "........", "........", "........", ".######.", ".######.", "........", "........", "........" }),
        ('=', new[] { "........", "........", ".######.", "........", "........", ".######.", "........", "........" }),
        ('+', new[] { "........", "...##...", "...##...", ".######.", ".######.", "...##...", "...##...", "........" }),
        ('*', new[] { "........", ".##..##.", "..####..", "########", "..####..", ".##..##.", "........", "........" }),
        ('%', new[] { "##....##", "##...##.", "....##..", "...##...", "..##....", ".##...##", "##....##", "........" }),
        ('#', new[] { ".##.##..", ".##.##..", "########", ".##.##..", "########", ".##.##..", ".##.##..", "........" }),
        ('@', new[] { ".######.", "##....##", "##.####.", "##.##.##", "##.####.", "##......", ".######.", "........" }),
    };

    public static int Count => Bitmaps.Length;

    public static int AtlasWidth => Size * Count;

    /// The characters from emptiest to fullest, as the atlas holds them.
    public static string Ramp => new(Sorted().Select(g => g.Char).ToArray());

    /// Ink pixels of each glyph, in atlas order.
    public static int[] Coverage() => Sorted().Select(g => Ink(g.Rows)).ToArray();

    /// AtlasWidth x Size bytes, one per pixel: 255 ink, 0 empty.
    public static byte[] Atlas()
    {
        var glyphs = Sorted();
        var bytes = new byte[AtlasWidth * Size];
        for (var g = 0; g < glyphs.Length; g++)
        for (var y = 0; y < Size; y++)
        for (var x = 0; x < Size; x++)
            if (glyphs[g].Rows[y][x] == '#')
                bytes[y * AtlasWidth + g * Size + x] = 255;
        return bytes;
    }

    private static (char Char, string[] Rows)[] Sorted()
    {
        foreach (var (c, rows) in Bitmaps)
            if (rows.Length != Size || Array.Exists(rows, r => r.Length != Size))
                throw new InvalidOperationException($"Glyph '{c}' isn't {Size}x{Size}");

        // Stable: equal coverage keeps the order written above.
        return Bitmaps.Select((g, i) => (g, i)).OrderBy(p => Ink(p.g.Rows)).ThenBy(p => p.i).Select(p => p.g).ToArray();
    }

    private static int Ink(string[] rows) => rows.Sum(r => r.Count(ch => ch == '#'));
}
