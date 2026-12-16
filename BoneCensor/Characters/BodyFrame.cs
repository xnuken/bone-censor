using System;
using System.Collections.Generic;
using System.Numerics;

namespace BoneCensor;

internal readonly struct BodyFrame
{
    public readonly Vector3 Right, Up, Fwd;
    public readonly float Unit;
    public readonly bool Valid;

    private BodyFrame(Vector3 r, Vector3 u, Vector3 f, float unit)
        { Right = r; Up = u; Fwd = f; Unit = unit; Valid = true; }

    private static bool Get(IReadOnlyDictionary<string, BoneXf> b, out Vector3 p, params ReadOnlySpan<string> names)
    {
        foreach (var n in names)
            if (b.TryGetValue(n, out var x)) { p = x.Pos; return true; }
        p = default; return false;
    }

    /// yawForward: the actor's facing from GameObject.Rotation, used only to
    /// disambiguate the sign of Fwd so presets can never end up on the back.
    public static BodyFrame Build(IReadOnlyDictionary<string, BoneXf> b, Vector3 yawForward)
    {
        if (!Get(b, out var hip,  "j_kosi", "n_hara", "j_sebo_a")) return default;
        if (!Get(b, out var neck, "j_kubi", "j_sebo_c", "j_sebo_b")) return default;

        var up = neck - hip;
        var unit = up.Length();
        if (unit < 0.05f) return default;
        up /= unit;

        // Lateral axis from the widest reliable pair available.
        Vector3 right;
        if (Get(b, out var sl, "j_sako_l") && Get(b, out var sr, "j_sako_r"))
            right = sl - sr;
        else if (Get(b, out var al, "j_ude_a_l") && Get(b, out var ar, "j_ude_a_r"))
            right = al - ar;
        else if (Get(b, out var ml, "j_mune_l") && Get(b, out var mr, "j_mune_r"))
            right = ml - mr;
        else
            right = Vector3.Cross(up, yawForward);

        right -= up * Vector3.Dot(right, up);          // Gram-Schmidt
        if (right.LengthSquared() < 1e-6f) return default;
        right = Vector3.Normalize(right);

        var fwd = Vector3.Cross(up, right);
        if (Vector3.Dot(fwd, yawForward) < 0f)         // handedness guard
            { fwd = -fwd; right = -right; }

        return new BodyFrame(right, up, Vector3.Normalize(fwd), unit);
    }

    /// offset components are fractions of torso length.
    public Vector3 Apply(Vector3 origin, Vector3 offset, float scale = 1f)
        => origin + (Right * offset.X + Up * offset.Y + Fwd * offset.Z) * Unit * scale;
}
