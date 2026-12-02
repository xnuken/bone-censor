using System;
using System.IO;
using Dalamud.Interface.ManagedFontAtlas;

namespace BoneCensor;

/// The window's decorative typefaces: Martian Mono for the small spaced
/// capitals, and one of Fraunces, Martian Mono or VT323 for titles. Text
/// itself stays in Dalamud's font, which has the scripts players' names and
/// captions come in. Each also has the block and box-drawing characters the
/// reveal and its rule are made of. A font that didn't load (a missing file)
/// is null, and the default one is used instead.
internal sealed class ThemeFonts : IDisposable
{
    // Basic Latin and Latin-1, general punctuation (dashes, quotes, the ellipsis), arrows.
    private static readonly ushort[] Text = { 0x20, 0x7E, 0xA0, 0xFF, 0x2000, 0x206F, 0x2190, 0x2193, 0 };
    private static readonly ushort[] Blocks = { 0x2500, 0x259F, 0 };

    private const float TitlePx = 30f;
    private const float MarkPx = 17f;
    private const float CapsPx = 11.5f;

    private readonly IFontHandle?[] titles = new IFontHandle?[3];
    private readonly IFontHandle?[] marks = new IFontHandle?[3];

    /// Small spaced capitals.
    public IFontHandle? Caps { get; }

    public ThemeFonts(string pluginDir)
    {
        var atlas = Svc.Pi.UiBuilder.FontAtlas;
        string File(string name) => Path.Combine(pluginDir, "Fonts", name);
        var blocks = File("NotoSansMono-Blocks.ttf");
        var faces = new[] { File("Fraunces-SemiBold.ttf"), File("MartianMono-Medium.ttf"), File("VT323-Regular.ttf") };
        // VT323 is a small face: bigger, to read as large as the others.
        var scale = new[] { 1f, 0.8f, 1.35f };

        Caps = Make(atlas, File("MartianMono-Medium.ttf"), blocks, CapsPx);
        for (var i = 0; i < faces.Length; i++)
        {
            titles[i] = Make(atlas, faces[i], blocks, TitlePx * scale[i]);
            marks[i] = Make(atlas, faces[i], blocks, MarkPx * scale[i]);
        }
    }

    private static IFontHandle? Make(IFontAtlas atlas, string face, string blocks, float px)
    {
        if (!System.IO.File.Exists(face) || !System.IO.File.Exists(blocks))
        {
            Svc.Log.Warning($"[BoneCensor] Font file missing: {face}; the default font is used.");
            return null;
        }

        return atlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var main = new SafeFontConfig { SizePx = px, GlyphRanges = Text };
            var font = tk.AddFontFromFile(face, main);
            var merge = new SafeFontConfig { SizePx = px, GlyphRanges = Blocks, MergeFont = font };
            tk.AddFontFromFile(blocks, merge);
        }));
    }

    /// Titles in the typeface picked.
    public IFontHandle? Title(TitleFont f) => titles[(int)f];

    /// The window's name, in the same typeface at a smaller size.
    public IFontHandle? Mark(TitleFont f) => marks[(int)f];

    /// Pushes `font` if it's there and built, for a `using`; nothing otherwise.
    public static IDisposable? Use(IFontHandle? font) => font is { Available: true } ? font.Push() : null;

    public void Dispose()
    {
        Caps?.Dispose();
        foreach (var f in titles) f?.Dispose();
        foreach (var f in marks) f?.Dispose();
    }
}
