using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace BoneCensor;

/// Matching moodles by their titles, which is all that two players' moodles
/// have in common: each player's own copy of a moodle has its own Id.
internal static partial class MoodleMatch
{
    /// Titles a list of moodle titles keeps, and how long each one can be.
    public const int MaxTitles = 32;
    public const int MaxTitleLength = 64;

    /// Moodles' formatting tags in titles: [color=...], [glow=...], [i] and
    /// their closing tags.
    [GeneratedRegex(@"\[/?(?:color|glow|i)(?:=[^\]]*)?\]", RegexOptions.IgnoreCase)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// A title as players read it: without formatting tags, runs of spaces
    /// as one, trimmed.
    public static string Plain(string? title)
        => title == null ? string.Empty : Spaces().Replace(Tags().Replace(title, string.Empty), " ").Trim();

    /// Whether two titles read the same, case ignored.
    public static bool Same(string? a, string? b)
    {
        var pa = Plain(a);
        return pa.Length > 0 && string.Equals(pa, Plain(b), StringComparison.OrdinalIgnoreCase);
    }

    /// Whether any of the titles showing is one of those wanted.
    public static bool Any(IReadOnlyList<string> showing, List<string>? wanted)
    {
        if (wanted == null || wanted.Count == 0) return false;
        foreach (var s in showing)
            foreach (var w in wanted)
                if (Same(s, w)) return true;
        return false;
    }

    /// Whether a character is censored: by the Who filter, unless they show
    /// a moodle that leaves them out; and whatever the filter says when they
    /// show one that censors them. When both kinds show, they're censored.
    public static bool Decide(bool byFilter, bool censorShowing, bool skipShowing)
        => censorShowing || (byFilter && !skipShowing);

    /// A list of titles as settings keep it: plain, no blanks or repeats,
    /// clipped, at most MaxTitles.
    public static List<string> Clean(List<string>? titles)
    {
        var clean = new List<string>();
        foreach (var t in titles ?? new List<string>())
        {
            var p = Plain(t);
            if (p.Length > MaxTitleLength) p = p[..MaxTitleLength].TrimEnd();
            if (p.Length == 0 || clean.Count >= MaxTitles || clean.Exists(c => Same(c, p))) continue;
            clean.Add(p);
        }

        return clean;
    }
}
