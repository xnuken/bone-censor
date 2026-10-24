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

/// Which parts an option is meant for when the part is bare, and which when
/// it's clothed. Purify tags most parts one way or the other (an exposed or a
/// covered class); face, eyes and mouth count as both.
internal readonly record struct PartFit(BodyParts Bare, BodyParts Clothed)
{
    public static readonly PartFit None = default;

    public static PartFit Both(BodyParts parts) => new(parts, parts);

    /// Every part it's meant for, bare or clothed.
    public BodyParts Any => Bare | Clothed;

    /// The parts it suits on a region whose skin is `skin`; either kind
    /// while that isn't known.
    public BodyParts For(Exposure skin) => skin switch
    {
        Exposure.Exposed => Bare,
        Exposure.Clothed => Clothed,
        _                => Any,
    };

    public static PartFit operator |(PartFit a, PartFit b) => new(a.Bare | b.Bare, a.Clothed | b.Clothed);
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

    /// The genital parts content must be meant for on a character who has `g`.
    public static BodyParts ForGenitals(Genitalia g)
        => ((g & Genitalia.Penis) != 0 ? BodyParts.GenitalsMasculine : BodyParts.None) |
           ((g & Genitalia.Vagina) != 0 ? BodyParts.GenitalsFeminine : BodyParts.None);

    /// Purify's content classes (a sticker's klasses, a caption's onContent)
    /// by index. Most body parts have an exposed and a covered class; see
    /// ClassSkin for which is which.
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

    /// Per class in ByClass: 'b' exposed (bare), 'c' covered, 'n' neither.
    private const string ClassSkin = "bcbcbcbccbbcnncbcbcbnncbcb";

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

    public static PartFit FromClass(int index)
    {
        if (index < 0 || index >= ByClass.Length) return PartFit.None;
        var p = ByClass[index];
        return ClassSkin[index] switch
        {
            'b' => new PartFit(p, BodyParts.None),
            'c' => new PartFit(BodyParts.None, p),
            _   => PartFit.Both(p),
        };
    }

    public static PartFit FromKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return PartFit.None;

        var skin = 'n';
        if (key.EndsWith("EXPOSED", StringComparison.OrdinalIgnoreCase)) { skin = 'b'; key = key[..^7]; }
        else if (key.EndsWith("COVERED", StringComparison.OrdinalIgnoreCase)) { skin = 'c'; key = key[..^7]; }

        if (!ByKey.TryGetValue(key, out var p)) return PartFit.None;
        return skin switch
        {
            'b' => new PartFit(p, BodyParts.None),
            'c' => new PartFit(BodyParts.None, p),
            _   => PartFit.Both(p),
        };
    }

    /// Readable list, for tooltips: the parts, each marked when it's only
    /// meant bare or only clothed.
    public static string Describe(PartFit fit)
    {
        var any = fit.Any;
        if (any == BodyParts.None || ((fit.Bare & All) == All && (fit.Clothed & All) == All)) return "any part";

        var names = new List<string>();
        foreach (BodyParts p in Enum.GetValues<BodyParts>())
        {
            if (p == BodyParts.None || (any & p) == 0) continue;
            var bare = (fit.Bare & p) != 0;
            var clothed = (fit.Clothed & p) != 0;
            names.Add(Label(p) + (bare && clothed ? "" : bare ? " (bare)" : " (clothed)"));
        }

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
