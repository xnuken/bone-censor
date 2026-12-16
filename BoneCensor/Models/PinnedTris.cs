using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace BoneCensor;

/// Triangles from the equipped models, each corner pinned to its dominant
/// bone in the bind pose, for posing with the live skeleton every frame.
/// Corners closer than the builder's merge distance on the same bone are
/// one corner, which drops the triangles between them: the few-pixel grids
/// these are drawn into don't need a dense body's detail. One bone per
/// corner is close enough to see what is in front of what, as in Pick.
///
/// Corners are kept grouped by bone (bone b's are Runs[b] to Runs[b + 1]),
/// with their coordinates also as separate X, Y and Z arrays, so Project can
/// take one bone's matrix and run 16 corners at a time through AVX-512, or 8
/// through AVX2, whichever the CPU has.
internal sealed class PinnedTris
{
    public string[] BoneNames = Array.Empty<string>();
    public short[] Bone = Array.Empty<short>();
    public Vector3[] Local = Array.Empty<Vector3>();
    public int[] Runs = { 0 };
    public float[] X = Array.Empty<float>();
    public float[] Y = Array.Empty<float>();
    public float[] Z = Array.Empty<float>();

    /// Three corners per triangle, into Bone and Local.
    public int[] Index = Array.Empty<int>();

    public int Count => Index.Length / 3;

    // Per bone: its live transform, times the camera when projecting.
    // Framework thread only.
    private Matrix4x4[] boneMx = Array.Empty<Matrix4x4>();
    private bool[] have = Array.Empty<bool>();

    /// Every corner moved by its bone's live transform into `world`, which
    /// must hold Local.Length. NaN where the bone isn't in `live`.
    public void Pose(IReadOnlyDictionary<string, BoneXf> live, Vector3[] world)
    {
        Matrices(live, Matrix4x4.Identity);
        for (var v = 0; v < Local.Length; v++)
            world[v] = have[Bone[v]] ? Vector3.Transform(Local[v], boneMx[Bone[v]]) : new Vector3(float.NaN);
    }

    /// Every corner posed and put on the screen, into `sx`, `sy` and
    /// `depth` (Local.Length each). Depth is 0 where the bone isn't in
    /// `live` or the corner is at or behind the camera plane. Returns how
    /// many posed corners didn't project.
    public int Project(IReadOnlyDictionary<string, BoneXf> live, float[] sx, float[] sy, float[] depth)
    {
        if (!Projection.Valid)
        {
            Array.Clear(depth, 0, Local.Length);
            return Local.Length;
        }

        Matrices(live, Projection.ViewProj);

        // On one thread: with AVX-512 a body's worth takes microseconds,
        // less than handing it to others would.
        var centre = Projection.ScreenCentre;
        var half = Projection.ScreenHalf;
        var behind = 0;
        for (var b = 0; b + 1 < Runs.Length; b++)
        {
            if (Runs[b] == Runs[b + 1]) continue;
            if (!have[b])
            {
                Array.Clear(depth, Runs[b], Runs[b + 1] - Runs[b]);
                continue;
            }

            behind += ProjectRun(boneMx[b], Runs[b], Runs[b + 1], centre, half, sx, sy, depth);
        }

        return behind;
    }

    /// One bone's corners [lo, hi) through `m`, 16 or 8 at a time where the
    /// CPU can, the rest one by one. Each lane does what ClipToScreen does.
    private int ProjectRun(in Matrix4x4 m, int lo, int hi, Vector2 centre, Vector2 half,
                           float[] sx, float[] sy, float[] depth)
    {
        var behind = 0;
        var v = lo;

        if (Vector512.IsHardwareAccelerated && hi - v >= Vector512<float>.Count)
        {
            var m11 = Vector512.Create(m.M11); var m21 = Vector512.Create(m.M21);
            var m31 = Vector512.Create(m.M31); var m41 = Vector512.Create(m.M41);
            var m12 = Vector512.Create(m.M12); var m22 = Vector512.Create(m.M22);
            var m32 = Vector512.Create(m.M32); var m42 = Vector512.Create(m.M42);
            var m14 = Vector512.Create(m.M14); var m24 = Vector512.Create(m.M24);
            var m34 = Vector512.Create(m.M34); var m44 = Vector512.Create(m.M44);
            var cx = Vector512.Create(centre.X); var cy = Vector512.Create(centre.Y);
            var hx = Vector512.Create(half.X); var hy = Vector512.Create(half.Y);
            var minDepth = Vector512.Create(Projection.MinDepth);

            for (; v + Vector512<float>.Count <= hi; v += Vector512<float>.Count)
            {
                var x = Vector512.Create(X.AsSpan(v));
                var y = Vector512.Create(Y.AsSpan(v));
                var z = Vector512.Create(Z.AsSpan(v));

                var px = Vector512.FusedMultiplyAdd(x, m11, Vector512.FusedMultiplyAdd(y, m21, Vector512.FusedMultiplyAdd(z, m31, m41)));
                var py = Vector512.FusedMultiplyAdd(x, m12, Vector512.FusedMultiplyAdd(y, m22, Vector512.FusedMultiplyAdd(z, m32, m42)));
                var pw = Vector512.FusedMultiplyAdd(x, m14, Vector512.FusedMultiplyAdd(y, m24, Vector512.FusedMultiplyAdd(z, m34, m44)));

                var ok = Vector512.GreaterThanOrEqual(pw, minDepth);       // NaN fails too
                var inv = Vector512<float>.One / pw;
                Vector512.FusedMultiplyAdd(hx, px * inv, cx).CopyTo(sx.AsSpan(v));
                Vector512.FusedMultiplyAdd(-hy, py * inv, cy).CopyTo(sy.AsSpan(v));
                Vector512.ConditionalSelect(ok, pw, Vector512<float>.Zero).CopyTo(depth.AsSpan(v));
                behind += Vector512<float>.Count - BitOperations.PopCount(Vector512.ExtractMostSignificantBits(ok));
            }
        }

        if (Vector256.IsHardwareAccelerated && hi - v >= Vector256<float>.Count)
        {
            var m11 = Vector256.Create(m.M11); var m21 = Vector256.Create(m.M21);
            var m31 = Vector256.Create(m.M31); var m41 = Vector256.Create(m.M41);
            var m12 = Vector256.Create(m.M12); var m22 = Vector256.Create(m.M22);
            var m32 = Vector256.Create(m.M32); var m42 = Vector256.Create(m.M42);
            var m14 = Vector256.Create(m.M14); var m24 = Vector256.Create(m.M24);
            var m34 = Vector256.Create(m.M34); var m44 = Vector256.Create(m.M44);
            var cx = Vector256.Create(centre.X); var cy = Vector256.Create(centre.Y);
            var hx = Vector256.Create(half.X); var hy = Vector256.Create(half.Y);
            var minDepth = Vector256.Create(Projection.MinDepth);

            for (; v + Vector256<float>.Count <= hi; v += Vector256<float>.Count)
            {
                var x = Vector256.Create(X.AsSpan(v));
                var y = Vector256.Create(Y.AsSpan(v));
                var z = Vector256.Create(Z.AsSpan(v));

                var px = Vector256.FusedMultiplyAdd(x, m11, Vector256.FusedMultiplyAdd(y, m21, Vector256.FusedMultiplyAdd(z, m31, m41)));
                var py = Vector256.FusedMultiplyAdd(x, m12, Vector256.FusedMultiplyAdd(y, m22, Vector256.FusedMultiplyAdd(z, m32, m42)));
                var pw = Vector256.FusedMultiplyAdd(x, m14, Vector256.FusedMultiplyAdd(y, m24, Vector256.FusedMultiplyAdd(z, m34, m44)));

                var ok = Vector256.GreaterThanOrEqual(pw, minDepth);
                var inv = Vector256<float>.One / pw;
                Vector256.FusedMultiplyAdd(hx, px * inv, cx).CopyTo(sx.AsSpan(v));
                Vector256.FusedMultiplyAdd(-hy, py * inv, cy).CopyTo(sy.AsSpan(v));
                Vector256.ConditionalSelect(ok, pw, Vector256<float>.Zero).CopyTo(depth.AsSpan(v));
                behind += Vector256<float>.Count - BitOperations.PopCount(Vector256.ExtractMostSignificantBits(ok));
            }
        }

        for (; v < hi; v++)
        {
            if (Projection.ClipToScreen(Vector4.Transform(new Vector4(X[v], Y[v], Z[v], 1f), m), out var s, out var z))
            {
                sx[v] = s.X;
                sy[v] = s.Y;
                depth[v] = z;
            }
            else
            {
                depth[v] = 0f;
                behind++;
            }
        }

        return behind;
    }

    /// Each bone's live transform as a matrix (scale, rotate, move), then `then`.
    private void Matrices(IReadOnlyDictionary<string, BoneXf> live, in Matrix4x4 then)
    {
        if (boneMx.Length < BoneNames.Length)
        {
            boneMx = new Matrix4x4[BoneNames.Length];
            have = new bool[BoneNames.Length];
        }

        for (var i = 0; i < BoneNames.Length; i++)
        {
            have[i] = live.TryGetValue(BoneNames[i], out var l);
            if (!have[i]) continue;

            boneMx[i] = Matrix4x4.CreateScale(l.Scale) * Matrix4x4.CreateFromQuaternion(l.Rot) *
                        Matrix4x4.CreateTranslation(l.Pos) * then;
        }
    }

    /// Collects triangles from several models. Worker thread.
    internal sealed class Builder
    {
        private readonly Dictionary<string, BoneXf> bind;
        private readonly float merge;
        private readonly Dictionary<(short Bone, int X, int Y, int Z), int> corners = new();
        private readonly HashSet<(int, int, int)> seen = new();
        private readonly Dictionary<string, short> bones = new(StringComparer.Ordinal);
        private readonly List<string> boneNames = new();
        private readonly List<short> bone = new();
        private readonly List<Vector3> sum = new();
        private readonly List<int> count = new();
        private readonly List<int> index = new();

        /// Corners of the same bone within `merge` metres of each other in
        /// the bind pose become one, at their average.
        public Builder(Dictionary<string, BoneXf> bind, float merge = 0f)
        {
            this.bind = bind;
            this.merge = merge;
        }

        public int Count => index.Count / 3;

        /// Adds triangle `tri` of `geo`. False, and nothing added, when a
        /// corner has no bone in the bind pose, or merging collapsed it.
        public bool Add(int model, MdlGeometry geo, int tri)
        {
            Span<int> at = stackalloc int[3];
            Span<short> bi = stackalloc short[3];
            for (var k = 0; k < 3; k++)
            {
                var db = geo.DominantBone[geo.Triangles[tri * 3 + k]];
                if (db < 0 || !bind.ContainsKey(geo.BoneNames[db])) return false;

                var name = geo.BoneNames[db];
                if (!bones.TryGetValue(name, out bi[k])) bi[k] = -1;
            }

            for (var k = 0; k < 3; k++)
            {
                var v = geo.Triangles[tri * 3 + k];
                var name = geo.BoneNames[geo.DominantBone[v]];
                if (bi[k] < 0 && !bones.TryGetValue(name, out bi[k]))
                {
                    bones[name] = bi[k] = (short)boneNames.Count;
                    boneNames.Add(name);
                }

                // Without merging, every vertex of every model is its own
                // corner: the cell is the vertex itself.
                var p = geo.Positions[v];
                var key = merge > 0f
                    ? (bi[k], (int)MathF.Floor(p.X / merge), (int)MathF.Floor(p.Y / merge), (int)MathF.Floor(p.Z / merge))
                    : (bi[k], model, v, int.MinValue);

                if (!corners.TryGetValue(key, out at[k]))
                {
                    at[k] = bone.Count;
                    corners[key] = at[k];
                    bone.Add(bi[k]);
                    sum.Add(Vector3.Zero);
                    count.Add(0);
                }

                // Each vertex counts once towards its corner's average.
                if (merge <= 0f || seen.Add((model, v, -1)))
                {
                    sum[at[k]] += p;
                    count[at[k]]++;
                }
            }

            if (at[0] == at[1] || at[1] == at[2] || at[0] == at[2]) return false;

            // The same triangle again, from merging or a duplicate mesh.
            if (!seen.Add(Sorted(at[0], at[1], at[2]))) return false;

            index.Add(at[0]);
            index.Add(at[1]);
            index.Add(at[2]);
            return true;
        }

        /// The triangles, corners grouped by bone.
        public PinnedTris Build()
        {
            var n = bone.Count;
            var runs = new int[boneNames.Count + 1];
            foreach (var b in bone) runs[b + 1]++;
            for (var b = 0; b < boneNames.Count; b++) runs[b + 1] += runs[b];

            // Where each corner goes: after the earlier bones' corners.
            var next = (int[])runs.Clone();
            var to = new int[n];
            for (var i = 0; i < n; i++) to[i] = next[bone[i]]++;

            var t = new PinnedTris
            {
                BoneNames = boneNames.ToArray(),
                Bone = new short[n],
                Local = new Vector3[n],
                Runs = runs,
                X = new float[n],
                Y = new float[n],
                Z = new float[n],
                Index = new int[index.Count],
            };

            for (var i = 0; i < n; i++)
            {
                var b = bind[boneNames[bone[i]]];
                var p = sum[i] / Math.Max(count[i], 1);
                var l = Vector3.Transform(p - b.Pos, Quaternion.Inverse(b.Rot)) / b.Scale;

                var at = to[i];
                t.Bone[at] = bone[i];
                t.Local[at] = l;
                t.X[at] = l.X;
                t.Y[at] = l.Y;
                t.Z[at] = l.Z;
            }

            for (var k = 0; k < index.Count; k++) t.Index[k] = to[index[k]];
            return t;
        }

        /// A triangle's key in `seen`, its corners in order. Its last number
        /// is never negative, unlike a vertex's (model, vertex, -1).
        private static (int, int, int) Sorted(int a, int b, int c)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);
            return (a, b, c);
        }
    }
}
