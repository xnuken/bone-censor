using System;
using System.Numerics;

namespace BoneCensor;

/// Where a rule lands on one bone of one character. The renderer and auto-fit
/// both go through here, so a fitted offset always round-trips exactly.
internal static class RulePlacement
{
    public static float BustBoost(CensorRule rule, in CharacterTraits t)
        => rule.BustSensitivity > 0f && t.Valid
            ? 1f + (t.BustNorm - 0.5f) * rule.BustSensitivity
            : 1f;

    /// Multiplier on Offset. Body-space offsets are fractions of torso length,
    /// which already carries the draw object's scale, so only the bone's own
    /// pose scale applies there. The other spaces are in metres.
    public static float OffsetScale(CensorRule rule, OffsetSpace space, in BoneXf bone, float bust)
    {
        if (!rule.ScaleWithBone) return bust;
        var s = space == OffsetSpace.Body ? bone.PoseUniform : bone.Uniform;
        return Math.Clamp(s, 0.05f, 8f) * bust;
    }

    /// Multiplier on Radius, which is always in metres.
    public static float RadiusScale(CensorRule rule, in BoneXf bone, float bust)
        => (rule.ScaleWithBone ? Math.Clamp(bone.Largest, 0.05f, 8f) : 1f) * bust;

    /// Whether Offset.X flips on this bone: MirrorRight on a right bone, or
    /// a blanket rule's copy on the side opposite its offset's.
    public static bool Mirrors(CensorRule rule, string bone)
        => (rule.MirrorRight && bone.EndsWith("_r", StringComparison.Ordinal)) != rule.FlipX;

    public readonly record struct Resolved(bool Enabled, OffsetSpace Space, Vector3 Offset, float Radius,
                                           bool FromPlayer);

    /// Player override, then race override, then the rule itself. `player` is
    /// a PlayerKey, or null to skip the player lookup.
    public static Resolved Resolve(CensorRule rule, in CharacterTraits t, string? player)
        => player != null && rule.Players.TryGetValue(player, out var p)
            ? new Resolved(p.Enabled, p.Space, p.Offset, p.Radius, true)
            : new Resolved(true, rule.Space, rule.OffsetFor(t), rule.Radius, false);

    public static Vector3 Mirror(CensorRule rule, string bone, Vector3 off)
    {
        if (Mirrors(rule, bone)) off.X = -off.X;
        return off;
    }

    /// World-space direction the offset pushes in. Not normalised; zero when
    /// the frame it needs is missing.
    public static Vector3 Direction(OffsetSpace space, in BoneXf bone, Vector3 off, in BodyFrame frame)
        => space switch
        {
            OffsetSpace.Body      => frame.Valid ? frame.Right * off.X + frame.Up * off.Y + frame.Fwd * off.Z
                                                 : Vector3.Zero,
            OffsetSpace.BoneLocal => Vector3.Transform(off, bone.Rot),
            _                     => off,
        };

    public static Vector3 Apply(OffsetSpace space, in BoneXf bone, Vector3 off, float scale, in BodyFrame frame)
        => space switch
        {
            OffsetSpace.Body      => frame.Valid ? frame.Apply(bone.Pos, off, scale) : bone.Pos,
            OffsetSpace.BoneLocal => bone.Pos + Vector3.Transform(off * scale, bone.Rot),
            _                     => bone.Pos + off * scale,
        };
}
