using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Newtonsoft.Json.Linq;

namespace BoneCensor;

/// The typeface of the window's titles: Fraunces, Martian Mono, VT323, Iosevka.
public enum TitleFont { Serif = 0, Mono = 1, Terminal = 2, Iosevka = 3 }

/// The typeface of the window's small spaced capitals.
public enum LabelFont { MartianMono = 0, Iosevka = 1 }

/// The typeface of the window's other text; Dalamud's own by default.
public enum TextFont { Dalamud = 0, Iosevka = 1, IosevkaAile = 2 }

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

    /// tokens.json: the built-in themes and the numbers the rest of the look is worked
    /// out from. It is a copy of screen-censor's file, so changing it there changes both.
    internal static readonly JObject Tokens = LoadTokens();

    private static JObject LoadTokens()
    {
        using var stream = typeof(Palette).Assembly.GetManifestResourceStream("BoneCensor.tokens.json")
                           ?? throw new InvalidOperationException("tokens.json isn't embedded");
        using var reader = new StreamReader(stream);
        return JObject.Parse(reader.ReadToEnd());
    }

    /// The themes that come with the plugin: the name saved, and the name shown.
    public static readonly (string Id, string Label, Palette Palette)[] BuiltIn = ReadBuiltIn();

    private static (string, string, Palette)[] ReadBuiltIn()
    {
        var list = new List<(string, string, Palette)>();
        foreach (var t in (JArray)Tokens["themes"]!)
        {
            var o = (JObject)t;
            // Every token is given, so the placeholder basis never shows.
            list.Add(((string)o["id"]!, (string)o["label"]!, FromObject(o, default)));
        }

        return list.ToArray();
    }

    private static Palette Named(string id)
    {
        foreach (var (name, _, palette) in BuiltIn)
            if (name == id) return palette;
        throw new InvalidOperationException($"tokens.json has no theme {id}");
    }

    public static readonly Palette Redaction = Named("redaction");

    private static Palette LightBase => Named((string)Tokens["derive"]!["base"]!["light"]!);

    /// The name Configuration.Theme has for the one made from two colours.
    public const string Custom = "custom";
    private const string FilePrefix = "file:";

    private static Vector4 Mix(Vector4 a, Vector4 b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, 1f);

    /// A control under the pointer: a step toward the text colour.
    public Vector4 Hover => Mix(Ink3, Paper, (float)Tokens["control"]!["hover"]!);

    /// A control held down.
    public Vector4 Pressed => Mix(Ink3, Paper, (float)Tokens["control"]!["pressed"]!);

    /// Text on something filled with the accent: near-black or white, whichever reads better.
    public Vector4 OnSignal
    {
        get
        {
            var dark = ParseHex((string?)Tokens["control"]!["onSignalDark"]) ?? new Vector4(0f, 0f, 0f, 1f);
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
        var d = Tokens["derive"]!;
        float Pick(string key, bool dark) => (float)d[key]![dark ? "dark" : "light"]!;
        var bg = new Vector4(background, 1f);
        var dark = Luminance(bg) < (float)d["darkBelow"]!;
        var hi = dark ? Vector4.One : new Vector4(0f, 0f, 0f, 1f);
        var black = new Vector4(0f, 0f, 0f, 1f);
        var basis = Named((string)d["base"]![dark ? "dark" : "light"]!);
        var paper = Mix(bg, hi, Pick("paperMix", dark));
        return basis with
        {
            Ink = Mix(bg, black, Pick("inkMix", dark)),
            Ink1 = bg,
            Ink2 = Mix(bg, hi, (float)d["stepInk2"]!),
            Ink3 = Mix(bg, hi, (float)d["stepInk3"]!),
            Line = Mix(bg, hi, (float)d["stepLine"]!),
            Paper = paper,
            Paper2 = Mix(bg, paper, (float)d["paper2Mix"]!),
            Paper3 = Mix(bg, paper, (float)d["paper3Mix"]!),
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
        var basis = light ? LightBase : Redaction;
        return (o["name"]?.Type == JTokenType.String ? (string)o["name"]! : "Unnamed", FromObject(o, basis));
    }

    private static Palette FromObject(JObject o, Palette basis)
    {
        var light = o["light"]?.Type == JTokenType.Boolean && (bool)o["light"]!;
        Vector4 Token(string key, Vector4 fallback) => ParseHex(o[key]?.Type == JTokenType.String ? (string?)o[key] : null) ?? fallback;
        return new Palette(
            Token("ink", basis.Ink), Token("ink1", basis.Ink1), Token("ink2", basis.Ink2), Token("ink3", basis.Ink3), Token("line", basis.Line),
            Token("paper", basis.Paper), Token("paper2", basis.Paper2), Token("paper3", basis.Paper3),
            Token("signal", basis.Signal), Token("live", basis.Live), Token("warn", basis.Warn), Token("bad", basis.Bad), light);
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
