using System;
using System.Numerics;

namespace BoneCensor;

/// Triangle maths for surface anchors. Pure, so it can be tested.
internal static class SurfaceMath
{
    /// Barycentrics of `p` in the UV triangle a-b-c, when it lies inside
    /// (with a hair of tolerance for shared edges).
    public static bool UvBary(Vector2 p, Vector2 a, Vector2 b, Vector2 c, out Vector3 bary)
    {
        bary = default;
        var v0 = b - a;
        var v1 = c - a;
        var v2 = p - a;
        var den = v0.X * v1.Y - v1.X * v0.Y;
        if (!float.IsFinite(den) || MathF.Abs(den) < 1e-12f) return false;

        var u = (v2.X * v1.Y - v1.X * v2.Y) / den;
        var v = (v0.X * v2.Y - v2.X * v0.Y) / den;
        const float Eps = -1e-4f;
        if (u < Eps || v < Eps || u + v > 1f - Eps) return false;

        bary = new Vector3(1f - u - v, u, v);
        return true;
    }

    /// Barycentrics of the point of triangle a-b-c nearest `p` (Ericson,
    /// Real-Time Collision Detection 5.1.5). Degenerate triangles give the
    /// nearest corner or edge point.
    public static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;
        var d1 = Vector3.Dot(ab, ap);
        var d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return new Vector3(1f, 0f, 0f);

        var bp = p - b;
        var d3 = Vector3.Dot(ab, bp);
        var d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return new Vector3(0f, 1f, 0f);

        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            var v = d1 / (d1 - d3);
            return new Vector3(1f - v, v, 0f);
        }

        var cp = p - c;
        var d5 = Vector3.Dot(ab, cp);
        var d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return new Vector3(0f, 0f, 1f);

        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            var w = d2 / (d2 - d6);
            return new Vector3(1f - w, 0f, w);
        }

        var va = d3 * d6 - d5 * d4;
        if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
        {
            var w = (d4 - d3) / (d4 - d3 + (d5 - d6));
            return new Vector3(0f, 1f - w, w);
        }

        var den = va + vb + vc;
        if (MathF.Abs(den) < 1e-20f) return new Vector3(1f, 0f, 0f);
        var vv = vb / den;
        var ww = vc / den;
        return new Vector3(1f - vv - ww, vv, ww);
    }
}
