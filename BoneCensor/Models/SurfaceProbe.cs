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

    /// The rays for one region, fed triangles one at a time: only each
    /// ray's nearest hit so far is kept, so a build needs no triangle list
    /// (a list of everything in reach was ~3.5 MB a build).
    public sealed class Caster
    {
        private const int Rays = 25;
        private const byte None = byte.MaxValue;

        private readonly Vector3[] origin = new Vector3[Rays];
        private readonly Vector3[] dir = new Vector3[Rays];
        private readonly float[] best = new float[Rays];
        private readonly byte[] kind = new byte[Rays];

        // Per direction, two axes across it and where each of the 5 rays
        // along it crosses them: a ray can only hit a triangle whose shadow
        // on that plane covers its point, which rules out most triangles
        // before the full test.
        private readonly Vector3[] acrossU = new Vector3[5];
        private readonly Vector3[] acrossV = new Vector3[5];
        private readonly Vector2[] at = new Vector2[Rays];

        /// Triangles tested, for profiling.
        public int Triangles { get; private set; }

        public Caster(Vector3 centre, Vector3 normal, float radius, float ringFraction = 0.4f)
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

            var i = 0;
            foreach (var s in samples)
            foreach (var d in dirs)
            {
                origin[i] = s + d * Standoff;
                dir[i] = -d;
                best[i] = float.MaxValue;
                kind[i] = None;
                i++;
            }

            for (var j = 0; j < 5; j++)
            {
                var d = dirs[j];
                var u = Vector3.Normalize(Vector3.Cross(d, MathF.Abs(d.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY));
                acrossU[j] = u;
                acrossV[j] = Vector3.Cross(d, u);
            }

            for (var r = 0; r < Rays; r++)
                at[r] = new Vector2(Vector3.Dot(origin[r], acrossU[r % 5]), Vector3.Dot(origin[r], acrossV[r % 5]));
        }

        public void Add(Vector3 a, Vector3 b, Vector3 c, Kind k)
        {
            Triangles++;
            var e1 = b - a;
            var e2 = c - a;
            for (var j = 0; j < 5; j++)
            {
                var u = acrossU[j];
                var v = acrossV[j];
                float au = Vector3.Dot(a, u), bu = Vector3.Dot(b, u), cu = Vector3.Dot(c, u);
                float av = Vector3.Dot(a, v), bv = Vector3.Dot(b, v), cv = Vector3.Dot(c, v);
                var minU = MathF.Min(au, MathF.Min(bu, cu)) - Slack;
                var maxU = MathF.Max(au, MathF.Max(bu, cu)) + Slack;
                var minV = MathF.Min(av, MathF.Min(bv, cv)) - Slack;
                var maxV = MathF.Max(av, MathF.Max(bv, cv)) + Slack;

                // Rays j, j+5, ... share direction j (origin index = sample * 5 + direction).
                for (var i = j; i < Rays; i += 5)
                {
                    var p = at[i];
                    if (p.X < minU || p.X > maxU || p.Y < minV || p.Y > maxV) continue;
                    if (!Intersect(origin[i], dir[i], a, e1, e2, out var dist) || dist >= best[i]) continue;
                    best[i] = dist;
                    kind[i] = (byte)k;
                }
            }
        }

        /// Margin on the shadow test, so rounding never skips an edge hit.
        private const float Slack = 1e-5f;

        public Tally Tally()
        {
            var tally = new Tally();
            foreach (var k in kind)
            {
                switch (k)
                {
                    case None:             tally.Miss++;    break;
                    case (byte)Kind.Skin:  tally.Skin++;    break;
                    case (byte)Kind.Cloth: tally.Cloth++;   break;
                    default:               tally.Unknown++; break;
                }
            }

            return tally;
        }
    }

    /// Shoots the rays at `tris`, each (A, B, C, kind).
    public static Tally Cast(IEnumerable<(Vector3 A, Vector3 B, Vector3 C, Kind Kind)> tris,
                             Vector3 centre, Vector3 normal, float radius, float ringFraction = 0.4f)
    {
        var caster = new Caster(centre, normal, radius, ringFraction);
        foreach (var t in tris) caster.Add(t.A, t.B, t.C, t.Kind);
        return caster.Tally();
    }

    /// Möller-Trumbore, two-sided: cloth and skin are hit from either side.
    private static bool Intersect(Vector3 o, Vector3 d, Vector3 a, Vector3 e1, Vector3 e2, out float t)
    {
        t = 0f;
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
