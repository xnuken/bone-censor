using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Newtonsoft.Json.Linq;

namespace BoneCensor;

/// The typeface of the window's titles.
public enum TitleFont { Serif = 0, Mono = 1, Terminal = 2 }

/// How a page's title appears when its tab opens.
public enum RevealMode { Ascii = 0, Bar = 1, Off = 2 }

/// The settings window's colours, as a dozen named tokens, the same ones the
/// screen-censor app uses, so a theme file made in either works in both.
///
/// Ink is the darkest surface (the top bar, text fields), then Ink1 the page,
/// Ink2 popups and cards, Ink3 buttons and other controls. Paper is text,
/// Paper2 and Paper3 its quieter steps. Signal is the one accent; Live, Warn
/// and Bad only ever mean state.
internal readonly record struct Palette(
    Vector4 Ink, Vector4 Ink1, Vector4 Ink2, Vector4 Ink3, Vector4 Line,
    Vector4 Paper, Vector4 Paper2, Vector4 Paper3,
    Vector4 Signal, Vector4 Live, Vector4 Warn, Vector4 Bad,
    bool Light)
{
    private static Vector4 Hex(uint v) => new(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, 1f);

    public static readonly Palette Redaction = new(
        Hex(0x0c0c0e), Hex(0x121215), Hex(0x19191d), Hex(0x222227), Hex(0x2c2c33),
        Hex(0xece6d8), Hex(0xa8a295), Hex(0x6f6b61),
        Hex(0xff4a2b), Hex(0x6fd08c), Hex(0xf2b544), Hex(0xff6b7a), false);

    private static readonly Palette Phosphor = new(
        Hex(0x040905), Hex(0x08110a), Hex(0x0d1a10), Hex(0x142619), Hex(0x1f3a26),
        Hex(0xc9f7d2), Hex(0x7fbf8d), Hex(0x4b7a58),
        Hex(0x39ff7a), Hex(0x39ff7a), Hex(0xe6d34a), Hex(0xff6b7a), false);

    private static readonly Palette Amber = new(
        Hex(0x0a0703), Hex(0x110c05), Hex(0x1a130a), Hex(0x261b0e), Hex(0x3a2a14),
        Hex(0xffe2a8), Hex(0xc79a4d), Hex(0x7d6130),
        Hex(0xffb000), Hex(0x9be36a), Hex(0xff8a3d), Hex(0xff6b7a), false);

    private static readonly Palette Cold = new(
        Hex(0x070a0f), Hex(0x0c1118), Hex(0x121923), Hex(0x1a2431), Hex(0x263243),
        Hex(0xe4ecf5), Hex(0x97a8bd), Hex(0x5f7088),
        Hex(0x5cc8ff), Hex(0x6fe0b0), Hex(0xf2c66b), Hex(0xff6b7a), false);

    private static readonly Palette PaperTheme = new(
        Hex(0xd6cfbe), Hex(0xebe5d6), Hex(0xf6f1e5), Hex(0xe0d9c8), Hex(0xc2baa6),
        Hex(0x1b1a17), Hex(0x55514a), Hex(0x8a857a),
        Hex(0xd93a1c), Hex(0x1f8a45), Hex(0xa86a00), Hex(0xc4243a), true);

    /// The themes that come with the plugin: the name saved, and the name shown.
    public static readonly (string Id, string Label, Palette Palette)[] BuiltIn =
    {
        ("redaction", "Redaction", Redaction),
        ("phosphor", "Phosphor", Phosphor),
        ("amber", "Amber", Amber),
        ("cold", "Cold", Cold),
        ("paper", "Paper", PaperTheme),
    };

    /// The name Configuration.Theme has for the one made from two colours.
    public const string Custom = "custom";
    private const string FilePrefix = "file:";

    private static Vector4 Mix(Vector4 a, Vector4 b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, 1f);

    /// A control under the pointer: a step toward the text colour.
    public Vector4 Hover => Mix(Ink3, Paper, 0.08f);

    /// A control held down.
    public Vector4 Pressed => Mix(Ink3, Paper, 0.15f);

    /// Text on something filled with the accent: near-black or white, whichever reads better.
    public Vector4 OnSignal
    {
        get
        {
            var dark = Hex(0x16110d);
            return Contrast(dark, Signal) >= Contrast(Vector4.One, Signal) ? dark : Vector4.One;
        }
    }

    private static float Linear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    /// WCAG relative luminance.
    private static float Luminance(Vector4 c) => 0.2126f * Linear(c.X) + 0.7152f * Linear(c.Y) + 0.0722f * Linear(c.Z);

    /// WCAG contrast ratio, 1 to 21.
    public static float Contrast(Vector4 a, Vector4 b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);
    }

    /// A palette from a background and an accent: the surfaces step away from
    /// the background, the text is nearly its opposite, and the state colours
    /// are the built-in ones for its lightness.
    public static Palette Derive(Vector3 background, Vector3 accent)
    {
        var bg = new Vector4(background, 1f);
        var dark = Luminance(bg) < 0.18f;
        var hi = dark ? Vector4.One : new Vector4(0f, 0f, 0f, 1f);
        var black = new Vector4(0f, 0f, 0f, 1f);
        var basis = dark ? Redaction : PaperTheme;
        var paper = dark ? Mix(bg, Vector4.One, 0.92f) : Mix(bg, black, 0.90f);
        return basis with
        {
            Ink = Mix(bg, black, dark ? 0.45f : 0.12f),
            Ink1 = bg,
            Ink2 = Mix(bg, hi, 0.05f),
            Ink3 = Mix(bg, hi, 0.10f),
            Line = Mix(bg, hi, 0.16f),
            Paper = paper,
            Paper2 = Mix(bg, paper, 0.76f),
            Paper3 = Mix(bg, paper, 0.50f),
            Signal = new Vector4(accent, 1f),
            Light = !dark,
        };
    }

    /// The palette for a name saved in the settings; the default one for a
    /// name that's gone (a theme file that was deleted). `dir` is the themes
    /// folder, for `file:NAME`.
    public static Palette Resolve(string name, Vector3 background, Vector3 accent, string? dir)
    {
        if (name == Custom) return Derive(background, accent);
        if (name.StartsWith(FilePrefix, StringComparison.Ordinal) && dir != null)
        {
            try
            {
                var stem = Path.GetFileName(name[FilePrefix.Length..]);
                return FromJson(File.ReadAllText(Path.Combine(dir, stem + ".json"))).Palette;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
            {
                return Redaction;
            }
        }

        foreach (var (id, _, palette) in BuiltIn)
            if (id == name) return palette;
        return Redaction;
    }

    /// Every theme that can be picked: the name saved, and the name shown.
    /// The built-in ones, a theme file each, then the custom one.
    public static List<(string Id, string Label)> Available(string? dir)
    {
        var all = new List<(string, string)>();
        foreach (var (id, label, _) in BuiltIn) all.Add((id, label));
        if (dir != null && Directory.Exists(dir))
        {
            var files = new List<(string, string)>();
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                var label = stem;
                try { label = FromJson(File.ReadAllText(path)).Name; }
                catch (Exception) { /* listed by its file name; picking it gives the default */ }
                files.Add((FilePrefix + stem, label));
            }

            files.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
            all.AddRange(files);
        }

        all.Add((Custom, "Your own"));
        return all;
    }

    private static Vector4? ParseHex(string? text)
    {
        var digits = (text ?? "").Trim().TrimStart('#');
        if (digits.Length != 6 || !uint.TryParse(digits, System.Globalization.NumberStyles.HexNumber, null, out var v)) return null;
        return Hex(v);
    }

    /// A palette from a theme file's text, with the name in it. Every token is
    /// optional: one that's missing, or isn't a #rrggbb colour, is the default
    /// theme's (the Paper one's for "light": true). Throws on text that isn't
    /// JSON.
    public static (string Name, Palette Palette) FromJson(string text)
    {
        var o = JObject.Parse(text);
        var light = o["light"]?.Type == JTokenType.Boolean && (bool)o["light"]!;
        var basis = light ? PaperTheme : Redaction;
        Vector4 Token(string key, Vector4 fallback) => ParseHex(o[key]?.Type == JTokenType.String ? (string?)o[key] : null) ?? fallback;
        var palette = new Palette(
            Token("ink", basis.Ink), Token("ink1", basis.Ink1), Token("ink2", basis.Ink2), Token("ink3", basis.Ink3), Token("line", basis.Line),
            Token("paper", basis.Paper), Token("paper2", basis.Paper2), Token("paper3", basis.Paper3),
            Token("signal", basis.Signal), Token("live", basis.Live), Token("warn", basis.Warn), Token("bad", basis.Bad), light);
        return (o["name"]?.Type == JTokenType.String ? (string)o["name"]! : "Unnamed", palette);
    }

    /// The palette as the text of a theme file.
    public string ToJson(string name)
    {
        static string H(Vector4 c) => $"#{(int)MathF.Round(c.X * 255):x2}{(int)MathF.Round(c.Y * 255):x2}{(int)MathF.Round(c.Z * 255):x2}";
        var o = new JObject
        {
            ["name"] = name, ["light"] = Light,
            ["ink"] = H(Ink), ["ink1"] = H(Ink1), ["ink2"] = H(Ink2), ["ink3"] = H(Ink3), ["line"] = H(Line),
            ["paper"] = H(Paper), ["paper2"] = H(Paper2), ["paper3"] = H(Paper3),
            ["signal"] = H(Signal), ["live"] = H(Live), ["warn"] = H(Warn), ["bad"] = H(Bad),
        };
        return Newtonsoft.Json.JsonConvert.SerializeObject(o, Newtonsoft.Json.Formatting.Indented);
    }
}
