using System;
using System.Collections.Generic;

namespace BoneCensor;

/// A text layer's options: the non-empty lines of its Text, minus those
/// listed in its TextOff. Both are plain newline-separated strings so layers
/// stay cheap to copy and share.
internal static class TextLines
{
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
}
