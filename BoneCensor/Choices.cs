using System;
using System.Collections.Generic;

namespace BoneCensor;

/// One option of a layer with several: a caption, or an image of a sticker
/// folder, with how likely it is and what it's meant for.
internal readonly record struct Choice(string Value, float Chance, PartFit Fit);

/// The options a region gets to choose from, and how to weigh them.
internal readonly record struct Choices(string[] Values, float[]? Weights)
{
    public static readonly Choices Empty = new(Array.Empty<string>(), null);

    public int Count => Values.Length;

    /// The options meant for `wanted` with its skin `skin` (or for no part in
    /// particular), without those at chance 0. When none suit that skin, those
    /// meant for the part either way are used; when none are meant for the
    /// part, every option is, so the region still gets something. Weights is
    /// null when every chance is the same.
    public static Choices For(IReadOnlyList<Choice> all, BodyParts wanted, Exposure skin = Exposure.Unknown)
    {
        var picked = new List<Choice>(all.Count);
        if (wanted != BodyParts.None)
        {
            Gather(all, wanted, skin, picked);
            if (picked.Count == 0 && skin != Exposure.Unknown) Gather(all, wanted, Exposure.Unknown, picked);
        }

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

    private static void Gather(IReadOnlyList<Choice> all, BodyParts wanted, Exposure skin, List<Choice> into)
    {
        foreach (var c in all)
            if (c.Chance > 0f && (c.Fit.Any == BodyParts.None || (c.Fit.For(skin) & wanted) != 0))
                into.Add(c);
    }
}
