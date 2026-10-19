using System;
using System.Collections.Generic;

namespace BoneCensor;

/// What a sticker or caption is meant for. Bit i is Purify's body part i, so
/// imported packs map straight onto it; values are fixed, append only.
[Flags]
public enum BodyParts : uint
{
    None = 0,
    FaceFeminine = 1 << 0,
    FaceMasculine = 1 << 1,
    Eyes = 1 << 2,
    Mouth = 1 << 3,
    Armpits = 1 << 4,
    BreastsFeminine = 1 << 5,
    ChestMasculine = 1 << 6,
    Nipples = 1 << 7,
    Belly = 1 << 8,
    Hands = 1 << 9,
    Buttocks = 1 << 10,
    Anus = 1 << 11,
    GenitalsFeminine = 1 << 12,
    GenitalsMasculine = 1 << 13,
    Feet = 1 << 14,
}

/// The body part a rule covers. Face, chest and genitals become the feminine
/// or masculine BodyParts by the character's body type. Values are fixed so
/// saved configs keep their meaning; append only.
public enum RulePart
{
    Any = 0,
    Face = 1,
    Eyes = 2,
    Mouth = 3,
    Armpits = 4,
    Chest = 5,
    Nipples = 6,
    Belly = 7,
    Hands = 8,
    Buttocks = 9,
    Anus = 10,
    Genitals = 11,
    Feet = 12,
}

internal static class BodyPartMap
{
    /// Every part; content meant for all of them is meant for any.
    public const BodyParts All = (BodyParts)((1u << 15) - 1);

    /// Combo labels, in RulePart order.
    public const string RulePartNames =
        "Any\0Face\0Eyes\0Mouth\0Armpits\0Chest\0Nipples\0Belly\0Hands\0Buttocks\0Anus\0Genitals\0Feet\0";

    /// The parts content must be meant for to suit `part` on a character of
    /// `gender` (0 masculine, 1 feminine, anything else unknown). None for Any.
    public static BodyParts For(RulePart part, int gender)
    {
        var fem = gender != 0;
        var masc = gender != 1;
        BodyParts Pick(BodyParts f, BodyParts m) => (fem ? f : 0) | (masc ? m : 0);

        return part switch
        {
            RulePart.Face     => Pick(BodyParts.FaceFeminine, BodyParts.FaceMasculine),
            RulePart.Eyes     => BodyParts.Eyes,
            RulePart.Mouth    => BodyParts.Mouth,
            RulePart.Armpits  => BodyParts.Armpits,
            RulePart.Chest    => Pick(BodyParts.BreastsFeminine, BodyParts.ChestMasculine),
            RulePart.Nipples  => BodyParts.Nipples,
            RulePart.Belly    => BodyParts.Belly,
            RulePart.Hands    => BodyParts.Hands,
            RulePart.Buttocks => BodyParts.Buttocks,
            RulePart.Anus     => BodyParts.Anus,
            RulePart.Genitals => Pick(BodyParts.GenitalsFeminine, BodyParts.GenitalsMasculine),
            RulePart.Feet     => BodyParts.Feet,
            _                 => BodyParts.None,
        };
    }

    /// Purify's content classes (a sticker's klasses, a caption's onContent)
    /// by index: each body part has an exposed and a covered class, which are
    /// treated alike since a rule covers the part either way.
    private static readonly BodyParts[] ByClass =
    {
        BodyParts.Belly, BodyParts.Belly,                         // 0, 1
        BodyParts.Buttocks, BodyParts.Buttocks,                   // 2, 3
        BodyParts.BreastsFeminine, BodyParts.BreastsFeminine,     // 4, 5
        BodyParts.GenitalsFeminine, BodyParts.GenitalsFeminine,   // 6, 7
        BodyParts.GenitalsMasculine, BodyParts.GenitalsMasculine, // 8, 9
        BodyParts.ChestMasculine, BodyParts.ChestMasculine,       // 10, 11
        BodyParts.FaceFeminine, BodyParts.FaceMasculine,          // 12, 13
        BodyParts.Feet, BodyParts.Feet,                           // 14, 15
        BodyParts.Armpits, BodyParts.Armpits,                     // 16, 17
        BodyParts.Anus, BodyParts.Anus,                           // 18, 19
        BodyParts.Eyes, BodyParts.Mouth,                          // 20, 21
        BodyParts.Nipples, BodyParts.Nipples,                     // 22, 23
        BodyParts.Hands, BodyParts.Hands,                         // 24, 25
    };

    /// The same classes by key, for entries without an index.
    private static readonly Dictionary<string, BodyParts> ByKey = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BELLY"] = BodyParts.Belly,
        ["BUTTOCKS"] = BodyParts.Buttocks,
        ["FEMALEBREAST"] = BodyParts.BreastsFeminine,
        ["FEMALEGENITALIA"] = BodyParts.GenitalsFeminine,
        ["MALEGENITALIA"] = BodyParts.GenitalsMasculine,
        ["MALEBREAST"] = BodyParts.ChestMasculine,
        ["FACEFEMALE"] = BodyParts.FaceFeminine,
        ["FACEMALE"] = BodyParts.FaceMasculine,
        ["FEET"] = BodyParts.Feet,
        ["ARMPITS"] = BodyParts.Armpits,
        ["ANUS"] = BodyParts.Anus,
        ["EYE"] = BodyParts.Eyes,
        ["MOUTH"] = BodyParts.Mouth,
        ["NIPPLE"] = BodyParts.Nipples,
        ["HAND"] = BodyParts.Hands,
    };

    public static BodyParts FromClass(int index)
        => index >= 0 && index < ByClass.Length ? ByClass[index] : BodyParts.None;

    public static BodyParts FromKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return BodyParts.None;
        foreach (var suffix in new[] { "EXPOSED", "COVERED" })
            if (key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                key = key[..^suffix.Length];
                break;
            }

        return ByKey.TryGetValue(key, out var p) ? p : BodyParts.None;
    }

    /// Readable list, for tooltips.
    public static string Describe(BodyParts parts)
    {
        if (parts == BodyParts.None || (parts & All) == All) return "any part";

        var names = new List<string>();
        foreach (BodyParts p in Enum.GetValues<BodyParts>())
            if (p != BodyParts.None && (parts & p) != 0) names.Add(Label(p));
        return string.Join(", ", names);
    }

    public static string Label(BodyParts p) => p switch
    {
        BodyParts.FaceFeminine      => "face (feminine)",
        BodyParts.FaceMasculine     => "face (masculine)",
        BodyParts.BreastsFeminine   => "breasts",
        BodyParts.ChestMasculine    => "chest (masculine)",
        BodyParts.GenitalsFeminine  => "genitals (feminine)",
        BodyParts.GenitalsMasculine => "genitals (masculine)",
        _                           => p.ToString().ToLowerInvariant(),
    };
}
