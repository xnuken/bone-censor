using System;
using System.Collections.Generic;

namespace BoneCensor;

/// One option of a layer with several: a caption, or an image of a sticker
/// folder, with how likely it is and what it's meant for.
internal readonly record struct Choice(string Value, float Chance, BodyParts Parts);

/// The options a region gets to choose from, and how to weigh them.
internal readonly record struct Choices(string[] Values, float[]? Weights)
{
    public static readonly Choices Empty = new(Array.Empty<string>(), null);

    public int Count => Values.Length;

    /// The options meant for `wanted` (or for no part in particular), without
    /// those at chance 0. When none are meant for it, every option is used
    /// instead, so the region still gets something. Weights is null when
    /// every chance is the same.
    public static Choices For(IReadOnlyList<Choice> all, BodyParts wanted)
    {
        var picked = new List<Choice>(all.Count);
        if (wanted != BodyParts.None)
            foreach (var c in all)
                if (c.Chance > 0f && (c.Parts == BodyParts.None || (c.Parts & wanted) != 0))
                    picked.Add(c);

        if (picked.Count == 0)
            foreach (var c in all)
                if (c.Chance > 0f) picked.Add(c);

        var values = new string[picked.Count];
        var weights = new float[picked.Count];
        var even = true;
        for (var i = 0; i < picked.Count; i++)
        {
            values[i] = picked[i].Value;
            weights[i] = picked[i].Chance;
            even &= weights[i] == weights[0];
        }

        return new Choices(values, even ? null : weights);
    }
}
