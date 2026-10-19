using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BoneCensor;

/// A text layer's options: the non-empty lines of its Text, minus those
/// listed in its TextOff, each with the chance and parts TextMeta gives it.
/// All three are plain strings so layers stay cheap to copy and share.
internal static class TextLines
{
    /// What a caption without a TextMeta line gets.
    public static readonly (float Chance, BodyParts Parts) Plain = (1f, BodyParts.None);

    /// The non-empty, trimmed lines of `text`, in order.
    public static List<string> Split(string text)
    {
        var list = new List<string>();
        foreach (var l in text.Split('\n'))
        {
            var t = l.Trim();
            if (t.Length > 0) list.Add(t);
        }

        return list;
    }

    public static string Join(IEnumerable<string> lines) => string.Join("\n", lines);

    /// The lines of `text` that aren't turned off in `off`.
    public static string[] Enabled(string text, string off)
    {
        var all = Split(text);
        if (off.Length == 0) return all.ToArray();

        var skip = new HashSet<string>(Split(off), StringComparer.Ordinal);
        return all.FindAll(l => !skip.Contains(l)).ToArray();
    }

    /// The enabled lines with their chance and parts.
    public static Choice[] Choices(string text, string off, string meta)
    {
        var lines = Enabled(text, off);
        var m = ReadMeta(meta);
        var list = new Choice[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            var (chance, parts) = m.TryGetValue(lines[i], out var v) ? v : Plain;
            list[i] = new Choice(lines[i], chance, parts);
        }

        return list;
    }

    /// TextMeta: one "chance<TAB>parts<TAB>caption" line per caption that
    /// isn't plain, parts being BodyParts as a number.
    public static Dictionary<string, (float Chance, BodyParts Parts)> ReadMeta(string meta)
    {
        var m = new Dictionary<string, (float, BodyParts)>(StringComparer.Ordinal);
        foreach (var l in meta.Split('\n'))
        {
            var f = l.Split('\t', 3);
            if (f.Length < 3) continue;

            var caption = f[2].Trim();
            if (caption.Length == 0) continue;
            var chance = float.TryParse(f[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var c)
                ? StickerPack.SafeChance(c)
                : 1f;
            var parts = uint.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var p)
                ? (BodyParts)p
                : BodyParts.None;
            m[caption] = (chance, parts);
        }

        return m;
    }

    /// TextMeta for `lines`, leaving out the ones that are plain.
    public static string WriteMeta(IEnumerable<string> lines, IReadOnlyDictionary<string, (float Chance, BodyParts Parts)> meta)
    {
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            if (!meta.TryGetValue(l, out var v) || v == Plain) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(v.Chance.ToString("0.###", CultureInfo.InvariantCulture)).Append('\t')
              .Append(((uint)v.Parts).ToString(CultureInfo.InvariantCulture)).Append('\t').Append(l);
        }

        return sb.ToString();
    }
}
