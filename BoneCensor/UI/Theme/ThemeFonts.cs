using System;
using System.Collections.Generic;
using System.IO;
using Dalamud.Interface.ManagedFontAtlas;

namespace BoneCensor;

/// Builds one font: `face` at `px` (before UI scaling) for `ranges`, with
/// `blocks`' glyphs merged in when given, and, with `fallback`, Dalamud's own
/// font merged in for every character `face` hasn't got. Null if it can't.
internal interface IFontMaker
{
    IFontHandle? Make(string face, float px, ushort[] ranges, string? blocks, bool fallback);

    /// The size of Dalamud's own text, before UI scaling.
    float TextPx { get; }

    /// Raised when Dalamud's own font changes, so text fonts are made again.
    event Action? TextChanged;
}

/// The window's typefaces: one of Fraunces, Martian Mono, VT323 or Iosevka
/// for titles; Martian Mono or Iosevka for the small spaced capitals; and
/// Dalamud's font, Iosevka or Iosevka Aile for the rest of the text. Each
/// has the block and box-drawing characters the reveal and its rule are made
/// of, and a text font falls back to Dalamud's for characters it hasn't got
/// (names and captions can be in any script). A font that didn't load (a
/// missing file) is null, and the default one is used instead.
internal sealed class ThemeFonts : IDisposable
{
    // Basic Latin, Latin-1 and Latin Extended-A, general punctuation (dashes,
    // quotes, the ellipsis), the euro, arrows.
    private static readonly ushort[] Text = { 0x20, 0x7E, 0xA0, 0x17F, 0x2000, 0x206F, 0x20AC, 0x20AC, 0x2190, 0x21FF, 0 };

    private const float TitlePx = 30f;
    private const float CapsPx = 11.5f;

    private readonly IFontMaker maker;
    private readonly string blocks;
    private readonly IFontHandle?[] titles;
    private readonly IFontHandle?[] labels;
    private readonly Dictionary<TextFont, string> textFiles;
    private readonly Dictionary<TextFont, IFontHandle?> texts = new();
    private bool textStale;

    /// The small-capitals face picked; set by the window each frame.
    public LabelFont LabelChoice { get; set; }

    /// Small spaced capitals, in the face picked.
    public IFontHandle? Caps => labels[(int)LabelChoice];

    public ThemeFonts(string pluginDir, IFontMaker maker)
    {
        this.maker = maker;
        string File(string name) => Path.Combine(pluginDir, "Fonts", name);
        blocks = File("NotoSansMono-Blocks.ttf");

        // Sizes picked so each reads about as large as the others: VT323 is
        // small for its size, Martian Mono wide.
        titles = new[]
        {
            Make(File("Fraunces-SemiBold.ttf"), TitlePx),
            Make(File("MartianMono-Medium.ttf"), TitlePx * 0.8f),
            Make(File("VT323-Regular.ttf"), TitlePx * 1.35f),
            Make(File("Iosevka-SemiBold.ttf"), TitlePx * 1.05f),
        };
        labels = new[]
        {
            Make(File("MartianMono-Medium.ttf"), CapsPx),
            Make(File("Iosevka-Medium.ttf"), CapsPx * 1.15f),
        };
        textFiles = new Dictionary<TextFont, string>
        {
            [TextFont.Iosevka] = File("Iosevka-Medium.ttf"),
            [TextFont.IosevkaAile] = File("IosevkaAile-Medium.ttf"),
        };
        maker.TextChanged += OnTextChanged;
    }

    private IFontHandle? Make(string face, float px, bool fallback = false)
    {
        if (!System.IO.File.Exists(face) || !System.IO.File.Exists(blocks))
        {
            Svc.Log.Warning($"[BoneCensor] Font file missing: {face}; the default font is used.");
            return null;
        }

        return maker.Make(face, px, Text, blocks, fallback);
    }

    private void OnTextChanged() => textStale = true;

    /// Titles in the typeface picked.
    public IFontHandle? Title(TitleFont f) => (int)f < titles.Length ? titles[(int)f] : null;

    /// The window's text in the typeface picked; null for Dalamud's own.
    /// Made the first time it's asked for, and again after Dalamud's font
    /// changes (its size, and the fallback, come from it).
    public IFontHandle? Body(TextFont f)
    {
        if (textStale)
        {
            textStale = false;
            foreach (var h in texts.Values) h?.Dispose();
            texts.Clear();
        }

        if (!textFiles.TryGetValue(f, out var face)) return null;
        if (!texts.TryGetValue(f, out var handle)) texts[f] = handle = Make(face, maker.TextPx, fallback: true);
        return handle;
    }

    /// Pushes `font` if it's there and built, for a `using`; nothing otherwise.
    public static IDisposable? Use(IFontHandle? font) => font is { Available: true } ? font.Push() : null;

    public void Dispose()
    {
        maker.TextChanged -= OnTextChanged;
        foreach (var f in titles) f?.Dispose();
        foreach (var f in labels) f?.Dispose();
        foreach (var f in texts.Values) f?.Dispose();
        (maker as IDisposable)?.Dispose();
    }
}

/// Fonts made in Dalamud's font atlas, as the plugin uses them in the game.
internal sealed class AtlasFontMaker : IFontMaker, IDisposable
{
    private readonly Dalamud.Interface.IUiBuilder ui;

    public AtlasFontMaker(Dalamud.Interface.IUiBuilder ui)
    {
        this.ui = ui;
        ui.DefaultFontChanged += RaiseTextChanged;
    }

    public float TextPx => ui.DefaultFontSpec.SizePx;

    public event Action? TextChanged;

    private void RaiseTextChanged() => TextChanged?.Invoke();

    public void Dispose() => ui.DefaultFontChanged -= RaiseTextChanged;

    public IFontHandle? Make(string face, float px, ushort[] ranges, string? blocks, bool fallback)
    {
        var spec = fallback ? ui.DefaultFontSpec : null;
        return ui.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var font = tk.AddFontFromFile(face, new SafeFontConfig { SizePx = px, GlyphRanges = ranges });
            if (blocks != null)
                tk.AddFontFromFile(blocks, new SafeFontConfig { SizePx = px, GlyphRanges = Blocks, MergeFont = font });
            // Dalamud's font (with the ranges its settings give it) for the rest.
            spec?.AddToBuildToolkit(tk, font);
        }));
    }

    internal static readonly ushort[] Blocks = { 0x2500, 0x259F, 0 };
}
