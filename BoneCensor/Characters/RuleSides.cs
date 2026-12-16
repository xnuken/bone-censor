using System;
using System.Collections.Generic;

namespace BoneCensor;

/// Blanket rules: one rule that covers its body part on both sides of the
/// body, on whichever bones a character's skeleton has for it.
///
/// Each frame a blanket rule becomes one copy per side and per bone that can
/// stand for it there. A copy is the rule with that bone as Bone A, the
/// offset mirrored for the other side, and an Id of its own, so everything
/// that keeps state per rule (occlusion, mesh cover, fits) keeps it per side
/// without knowing about blankets. A copy whose bone a skeleton lacks is
/// simply skipped, as any rule is; a copy whose better alternative the
/// skeleton has is skipped too (see Skip), so one side is never drawn twice.
internal static class RuleSides
{
    /// Bones that stand for the same part on different skeletons, best
    /// first, by name without the side. Only parts that sit in the same place
    /// on both belong here: the offset is reused as it is. IVCS bodies
    /// (Bibo+, Rue+ and the like) skin the breasts to iv_c_mune_*; their
    /// skeletons usually keep j_mune_* too, which then wins.
    private static readonly string[][] Aliases =
    {
        new[] { "j_mune", "iv_c_mune" },
    };

    // Copies' Id -> their rule's Id, for state pruned by rule.
    private static readonly Dictionary<Guid, Guid> Sources = new();

    /// The rule a copy came from; the Id itself for a rule's own.
    public static Guid SourceOf(Guid id) => Sources.TryGetValue(id, out var s) ? s : id;

    /// -1 for a bone on the character's left (_l), 1 right (_r), 0 neither.
    public static int Side(string bone)
        => bone.EndsWith("_l", StringComparison.Ordinal) ? -1
         : bone.EndsWith("_r", StringComparison.Ordinal) ? 1
         : 0;

    /// The name without its side, and the side.
    public static (string Stem, int Side) Split(string bone)
    {
        var side = Side(bone);
        return (side == 0 ? bone : bone[..^2], side);
    }

    public static string WithSide(string stem, int side)
        => side switch { < 0 => stem + "_l", > 0 => stem + "_r", _ => stem };

    /// The same bone on the other side; unchanged without one.
    public static string Opposite(string bone)
    {
        var (stem, side) = Split(bone);
        return WithSide(stem, -side);
    }

    /// Whether blanket does anything for this bone: it has a side, or other
    /// skeletons' bones stand in for it.
    public static bool HasCounterparts(string bone)
    {
        var (stem, side) = Split(bone);
        return side != 0 || AliasesOf(stem).Length > 1;
    }

    /// Every bone, both sides, a blanket rule on `bone` may use, best first
    /// per side.
    public static List<string> BonesFor(string bone)
    {
        var list = new List<string>();
        foreach (var (side, candidates) in Slots(bone))
            foreach (var c in candidates)
                list.Add(c);
        return list;
    }

    private static string[] AliasesOf(string stem)
    {
        foreach (var group in Aliases)
            if (Array.IndexOf(group, stem) >= 0)
                return group;
        return new[] { stem };
    }

    /// The sides a blanket rule on `bone` covers, each with its bones best
    /// first, in the alias group's order.
    private static IEnumerable<(int Side, string[] Bones)> Slots(string bone)
    {
        var (stem, side) = Split(bone);
        var group = AliasesOf(stem);
        var sides = side == 0 ? new[] { 0 } : new[] { -1, 1 };
        foreach (var s in sides)
        {
            var bones = new string[group.Length];
            for (var i = 0; i < group.Length; i++) bones[i] = WithSide(group[i], s);
            yield return (s, bones);
        }
    }

    /// Fills `output` with the rules to draw: each rule as it is, and each
    /// blanket rule as its copies. Allocates a copy per side and alias each
    /// call, so once a frame, not per character.
    public static void Expand(List<CensorRule> rules, List<CensorRule> output)
    {
        output.Clear();
        foreach (var rule in rules)
        {
            if (!rule.Blanket || !HasCounterparts(rule.BoneA))
            {
                output.Add(rule);
                continue;
            }

            AddCopies(rule, output);
        }
    }

    /// One blanket rule's copies.
    public static void AddCopies(CensorRule rule, List<CensorRule> output)
    {
        var aSide = Side(rule.BoneA);

        // The side the offset is written for: MirrorRight means it was
        // written for the left whatever Bone A is.
        var writtenLeft = rule.MirrorRight || aSide <= 0;

        var slot = 0;
        foreach (var (side, bones) in Slots(rule.BoneA))
        {
            for (var i = 0; i < bones.Length; i++)
            {
                var copy = rule.Copy();
                copy.Blanket = false;
                copy.BoneA = bones[i];
                copy.MirrorRight = false;
                copy.FlipX = side != 0 && (side > 0) == writtenLeft;
                copy.Before = i == 0 ? null : bones[..i];

                // A capsule's end goes to the same side as its start.
                if (side != 0 && side != aSide && Side(rule.BoneB) != 0) copy.BoneB = Opposite(rule.BoneB);

                // The picked spot is on the bone it was picked on; elsewhere
                // the bone placement stands in for it.
                if (bones[i] == rule.BoneA)
                {
                    copy.Id = rule.Id;
                }
                else
                {
                    copy.Anchor = null;
                    copy.Id = Derive(rule.Id, slot);
                    Sources[copy.Id] = rule.Id;
                }

                output.Add(copy);
                slot++;
            }
        }
    }

    /// Whether `rule` (a copy) gives way on this skeleton to a better bone
    /// for the same side.
    public static bool Skip(CensorRule rule, IReadOnlyDictionary<string, BoneXf> bones)
    {
        if (rule.Before is not { } before) return false;
        foreach (var b in before)
            if (bones.ContainsKey(b)) return true;
        return false;
    }

    /// A stable Id per rule and slot, unlike any real rule's in practice.
    private static Guid Derive(Guid id, int slot)
    {
        Span<byte> b = stackalloc byte[16];
        id.TryWriteBytes(b);
        b[15] ^= (byte)(0x5A + slot);
        b[14] ^= 0xB1;
        return new Guid(b);
    }
}
