using System;
using System.Collections.Generic;
using System.Numerics;

namespace BoneCensor;

/// Answers "what would you see looking at this spot?" for a region: shoots
/// rays at its centre and a ring around it, straight on and tilted ~35 degrees
/// four ways, and records what each ray hits first. Pure maths on bind-pose
/// triangles, so it runs on a worker and can be tested offline.
internal static class SurfaceProbe
{
    public enum Kind : byte { Skin, Cloth, Unknown }

    public readonly record struct Tri(Vector3 A, Vector3 B, Vector3 C, Kind Kind);

    public struct Tally
    {
        public int Skin, Cloth, Unknown, Miss;
        public int Total => Skin + Cloth + Unknown + Miss;

        /// Rays that met the body. A miss went past its edge or between the
        /// legs, and says nothing about what covers it.
        public int Hits => Total - Miss;
    }

    /// Of the rays that met the body, the percentage that didn't meet cloth,
    /// rounded up; anything unclassified counts as skin. -1 when fewer than
    /// half met it, too few to judge.
    public static int SkinPercent(in Tally t)
        => t.Hits == 0 || t.Hits * 2 < t.Total ? -1 : ((t.Skin + t.Unknown) * 100 + t.Hits - 1) / t.Hits;

    /// Only cloth: at least half the rays met the body, at least 80% of those
    /// met opaque cloth, nothing unclassified, and skin no more than the
    /// tolerance. Bare skin right at a hem catches a grazing ray or two,
    /// which is what the tolerance absorbs.
    public static bool Clothed(in Tally t, int skinTolerance)
        => t.Hits > 0 && t.Hits * 2 >= t.Total && t.Unknown == 0 &&
           t.Cloth * 5 >= t.Hits * 4 && t.Skin <= skinTolerance;

    /// Rays start this far outside the surface, past any cloth thickness.
    private const float Standoff = 0.25f;

    public static Tally Cast(List<Tri> tris, Vector3 centre, Vector3 normal, float radius, float ringFraction = 0.4f)
    {
        var n = normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : Vector3.UnitZ;
        var up = MathF.Abs(n.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
        var t1 = Vector3.Normalize(Vector3.Cross(n, up));
        var t2 = Vector3.Cross(n, t1);

        Span<Vector3> samples = stackalloc Vector3[5];
        var ring = radius * ringFraction;
        samples[0] = centre;
        samples[1] = centre + t1 * ring;
        samples[2] = centre - t1 * ring;
        samples[3] = centre + t2 * ring;
        samples[4] = centre - t2 * ring;

        Span<Vector3> dirs = stackalloc Vector3[5];
        dirs[0] = n;
        dirs[1] = Vector3.Normalize(n + t1 * 0.7f);
        dirs[2] = Vector3.Normalize(n - t1 * 0.7f);
        dirs[3] = Vector3.Normalize(n + t2 * 0.7f);
        dirs[4] = Vector3.Normalize(n - t2 * 0.7f);

        var tally = new Tally();
        foreach (var s in samples)
        foreach (var d in dirs)
        {
            switch (FirstHit(tris, s + d * Standoff, -d))
            {
                case null:         tally.Miss++;    break;
                case Kind.Skin:    tally.Skin++;    break;
                case Kind.Cloth:   tally.Cloth++;   break;
                default:           tally.Unknown++; break;
            }
        }

        return tally;
    }

    private static Kind? FirstHit(List<Tri> tris, Vector3 origin, Vector3 dir)
    {
        var best = float.MaxValue;
        Kind? kind = null;

        foreach (var t in tris)
        {
            if (!Intersect(origin, dir, t.A, t.B, t.C, out var dist) || dist >= best) continue;
            best = dist;
            kind = t.Kind;
        }

        return kind;
    }

    /// Möller-Trumbore, two-sided: cloth and skin are hit from either side.
    private static bool Intersect(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        t = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(d, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-9f) return false;

        var inv = 1f / det;
        var s = o - a;
        var u = Vector3.Dot(s, p) * inv;
        if (u is < 0f or > 1f) return false;

        var q = Vector3.Cross(s, e1);
        var v = Vector3.Dot(d, q) * inv;
        if (v < 0f || u + v > 1f) return false;

        t = Vector3.Dot(e2, q) * inv;
        return t > 1e-5f;
    }
}
