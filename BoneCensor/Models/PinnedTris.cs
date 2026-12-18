using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace BoneCensor;

/// Triangles from the equipped models, each corner pinned to its dominant
/// bone in the bind pose, for posing with the live skeleton every frame.
/// Corners closer than the builder's merge distance on the same bone are
/// one corner, which drops the triangles between them: the few-pixel grids
/// these are drawn into don't need a dense body's detail. One bone per
/// corner is close enough to see what is in front of what, as in Pick.
///
/// It isn't close enough for an outline people see: where the game blends
/// several bones (a chest between j_mune and the spine, a shoulder), the
/// corners on each bone move as one piece, and triangles across pieces
/// stretch into slabs. Built with `blend`, each corner also keeps its
/// Influences heaviest bones and is posed as the game skins it: their
/// transforms mixed by weight (linear blend skinning).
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

    /// Bones a blended corner is posed with, at most.
    public const int Influences = 4;

    /// Blended corners only (null otherwise): Influences entries per corner,
    /// heaviest first. InfBone indexes BoneNames, -1 past the corner's last;
    /// InfWeight sums to 1 over a corner; InfLocal is the corner in that
    /// bone's bind-pose space.
    public short[]? InfBone;
    public float[]? InfWeight;
    public Vector3[]? InfLocal;

    public bool Blended => InfBone != null;

    /// Blended only: each corner in the bind pose (model space), and each
    /// bone's bind transform undone (model space -> that bone's), for
    /// posing on the GPU (UnderUi): corner x InvBind x live x camera per
    /// bone, mixed by weight there.
    public Vector3[]? BindPos;
    public Matrix4x4[]? InvBind;

    /// Per bone, for the GPU: the rows of InvBind x its live transform x
    /// `viewProj`, then (1 if the skeleton has it, else 0, 0, 0, 0): five
    /// float4 a bone, appended to `into`. Blended only.
    public void GpuBones(IReadOnlyDictionary<string, BoneXf> live, in Matrix4x4 viewProj, List<Vector4> into)
    {
        for (var i = 0; i < BoneNames.Length; i++)
        {
            if (!live.TryGetValue(BoneNames[i], out var l))
            {
                for (var k = 0; k < 5; k++) into.Add(Vector4.Zero);
                continue;
            }

            var m = InvBind![i] * Matrix4x4.CreateScale(l.Scale) * Matrix4x4.CreateFromQuaternion(l.Rot) *
                    Matrix4x4.CreateTranslation(l.Pos) * viewProj;
            into.Add(new Vector4(m.M11, m.M12, m.M13, m.M14));
            into.Add(new Vector4(m.M21, m.M22, m.M23, m.M24));
            into.Add(new Vector4(m.M31, m.M32, m.M33, m.M34));
            into.Add(new Vector4(m.M41, m.M42, m.M43, m.M44));
            into.Add(Vector4.UnitX);
        }
    }

    /// Blended corners as Project takes them: one entry per (corner, bone),
    /// grouped by bone (bone b's are EntryRuns[b] to EntryRuns[b + 1]), the
    /// corner's bind-space point times the weight in EX, EY, EZ and the
    /// weight in EW, so one bone's matrix turns a run of them into weighted
    /// clip positions 16 or 8 at a time, which add up into their corners.
    public int[] EntryRuns = { 0 };
    public float[] EX = Array.Empty<float>(), EY = Array.Empty<float>(), EZ = Array.Empty<float>(),
                   EW = Array.Empty<float>();
    public int[] ECorner = Array.Empty<int>();

    // Per corner, while projecting blended: the weighted sums. Framework thread only.
    private float[] accX = Array.Empty<float>(), accY = Array.Empty<float>(), accW = Array.Empty<float>(),
                    accWeight = Array.Empty<float>();
    private float[] runX = Array.Empty<float>(), runY = Array.Empty<float>(), runW = Array.Empty<float>();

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
        {
            if (Blended)
            {
                var p = BlendCorner(v);
                world[v] = float.IsNaN(p.W) ? new Vector3(float.NaN) : new Vector3(p.X, p.Y, p.Z) / p.W;
                continue;
            }

            world[v] = have[Bone[v]] ? Vector3.Transform(Local[v], boneMx[Bone[v]]) : new Vector3(float.NaN);
        }
    }

    /// Corner `v` through its bones' matrices (boneMx), mixed by weight. NaN
    /// when bones holding at least half its weight aren't in the skeleton:
    /// then it can't be placed. Missing lighter ones are left out and the
    /// rest weighted up.
    private Vector4 BlendCorner(int v)
    {
        var acc = Vector4.Zero;
        var sum = 0f;
        var at = v * Influences;
        for (var k = 0; k < Influences; k++)
        {
            var b = InfBone![at + k];
            if (b < 0) break;
            if (!have[b]) continue;

            var w = InfWeight![at + k];
            acc += w * Vector4.Transform(new Vector4(InfLocal![at + k], 1f), boneMx[b]);
            sum += w;
        }

        return sum >= 0.5f ? acc / sum : new Vector4(float.NaN);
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
        if (Blended) return ProjectBlended(centre, half, sx, sy, depth);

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

    /// Every corner blended from its bones: each bone's entries through its
    /// matrix (TransformRun), added into their corners, then each corner as
    /// ClipToScreen does. The weighted sums are a clip position times the
    /// weight found, so x / w needs no dividing by it; the depth does. Depth
    /// 0 where bones with half the weight are missing (not counted) or the
    /// corner is behind.
    private int ProjectBlended(Vector2 centre, Vector2 half, float[] sx, float[] sy, float[] depth)
    {
        var n = Local.Length;
        if (accX.Length < n)
        {
            accX = new float[n];
            accY = new float[n];
            accW = new float[n];
            accWeight = new float[n];
        }

        Array.Clear(accX, 0, n);
        Array.Clear(accY, 0, n);
        Array.Clear(accW, 0, n);
        Array.Clear(accWeight, 0, n);

        for (var b = 0; b + 1 < EntryRuns.Length; b++)
        {
            int lo = EntryRuns[b], hi = EntryRuns[b + 1];
            if (lo == hi || !have[b]) continue;

            var count = hi - lo;
            if (runX.Length < count)
            {
                runX = new float[count];
                runY = new float[count];
                runW = new float[count];
            }

            TransformRun(boneMx[b], lo, hi);
            for (var i = 0; i < count; i++)
            {
                var c = ECorner[lo + i];
                accX[c] += runX[i];
                accY[c] += runY[i];
                accW[c] += runW[i];
                accWeight[c] += EW[lo + i];
            }
        }

        var behind = 0;
        for (var v = 0; v < n; v++)
        {
            if (!(accWeight[v] >= 0.5f))
            {
                depth[v] = 0f;
                continue;
            }

            var w = accW[v];
            var z = w / accWeight[v];
            var x = centre.X + half.X * (accX[v] / w);
            var y = centre.Y - half.Y * (accY[v] / w);
            if (!(z >= Projection.MinDepth) || !float.IsFinite(x) || !float.IsFinite(y))
            {
                depth[v] = 0f;
                behind++;
                continue;
            }

            sx[v] = x;
            sy[v] = y;
            depth[v] = z;
        }

        return behind;
    }

    /// Entries [lo, hi) through `m`, as (EX, EY, EZ, EW), into runX, runY
    /// and runW from 0: 16 or 8 at a time where the CPU can.
    private void TransformRun(in Matrix4x4 m, int lo, int hi)
    {
        var v = lo;
        if (Vector512.IsHardwareAccelerated && hi - v >= Vector512<float>.Count)
        {
            var m11 = Vector512.Create(m.M11); var m21 = Vector512.Create(m.M21);
            var m31 = Vector512.Create(m.M31); var m41 = Vector512.Create(m.M41);
            var m12 = Vector512.Create(m.M12); var m22 = Vector512.Create(m.M22);
            var m32 = Vector512.Create(m.M32); var m42 = Vector512.Create(m.M42);
            var m14 = Vector512.Create(m.M14); var m24 = Vector512.Create(m.M24);
            var m34 = Vector512.Create(m.M34); var m44 = Vector512.Create(m.M44);
            for (; v + Vector512<float>.Count <= hi; v += Vector512<float>.Count)
            {
                var x = Vector512.Create(EX.AsSpan(v));
                var y = Vector512.Create(EY.AsSpan(v));
                var z = Vector512.Create(EZ.AsSpan(v));
                var w = Vector512.Create(EW.AsSpan(v));
                Vector512.FusedMultiplyAdd(x, m11, Vector512.FusedMultiplyAdd(y, m21, Vector512.FusedMultiplyAdd(z, m31, w * m41))).CopyTo(runX.AsSpan(v - lo));
                Vector512.FusedMultiplyAdd(x, m12, Vector512.FusedMultiplyAdd(y, m22, Vector512.FusedMultiplyAdd(z, m32, w * m42))).CopyTo(runY.AsSpan(v - lo));
                Vector512.FusedMultiplyAdd(x, m14, Vector512.FusedMultiplyAdd(y, m24, Vector512.FusedMultiplyAdd(z, m34, w * m44))).CopyTo(runW.AsSpan(v - lo));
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
            for (; v + Vector256<float>.Count <= hi; v += Vector256<float>.Count)
            {
                var x = Vector256.Create(EX.AsSpan(v));
                var y = Vector256.Create(EY.AsSpan(v));
                var z = Vector256.Create(EZ.AsSpan(v));
                var w = Vector256.Create(EW.AsSpan(v));
                Vector256.FusedMultiplyAdd(x, m11, Vector256.FusedMultiplyAdd(y, m21, Vector256.FusedMultiplyAdd(z, m31, w * m41))).CopyTo(runX.AsSpan(v - lo));
                Vector256.FusedMultiplyAdd(x, m12, Vector256.FusedMultiplyAdd(y, m22, Vector256.FusedMultiplyAdd(z, m32, w * m42))).CopyTo(runY.AsSpan(v - lo));
                Vector256.FusedMultiplyAdd(x, m14, Vector256.FusedMultiplyAdd(y, m24, Vector256.FusedMultiplyAdd(z, m34, w * m44))).CopyTo(runW.AsSpan(v - lo));
            }
        }

        for (; v < hi; v++)
        {
            float x = EX[v], y = EY[v], z = EZ[v], w = EW[v];
            runX[v - lo] = x * m.M11 + y * m.M21 + z * m.M31 + w * m.M41;
            runY[v - lo] = x * m.M12 + y * m.M22 + z * m.M32 + w * m.M42;
            runW[v - lo] = x * m.M14 + y * m.M24 + z * m.M34 + w * m.M44;
        }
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
        private readonly bool blend;

        // Blended: per corner, Influences (bone, weight) pairs; and per
        // model's geometry, each vertex's heaviest bones (from ByBone).
        private readonly List<short> infBone = new();
        private readonly List<float> infWeight = new();
        private readonly Dictionary<(short Bone, int X, int Y, int Z), int> corners = new();
        private readonly HashSet<(int, int, int)> seen = new();
        private readonly Dictionary<string, short> bones = new(StringComparer.Ordinal);
        private readonly List<string> boneNames = new();
        private readonly List<short> bone = new();
        private readonly List<Vector3> sum = new();
        private readonly List<int> count = new();
        private readonly List<int> index = new();

        /// Corners of the same bone within `merge` metres of each other in
        /// the bind pose become one, at their average. With `blend`, each
        /// corner is posed by its heaviest bones mixed, as the game skins it
        /// (taken from the first vertex that lands in it).
        public Builder(Dictionary<string, BoneXf> bind, float merge = 0f, bool blend = false)
        {
            this.bind = bind;
            this.merge = merge;
            this.blend = blend;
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
                    if (blend) AddInfluences(geo, v, bi[k]);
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

        /// Corner's bones and weights, from vertex `v`: its heaviest ones that
        /// the bind pose has, weighted to sum to 1. Just `dominant` when the
        /// vertex has none.
        private void AddInfluences(MdlGeometry geo, int v, short dominant)
        {
            var (vb, vw) = WeightsOf(geo);
            var at = infBone.Count;
            var sumW = 0f;
            for (var k = 0; k < Influences; k++)
            {
                var name = vb[v * Influences + k];
                if (name == null) break;
                if (!bind.ContainsKey(name)) continue;
                if (!bones.TryGetValue(name, out var mine))
                {
                    bones[name] = mine = (short)boneNames.Count;
                    boneNames.Add(name);
                }

                infBone.Add(mine);
                infWeight.Add(vw[v * Influences + k]);
                sumW += vw[v * Influences + k];
            }

            if (sumW <= 1e-6f)
            {
                infBone.RemoveRange(at, infBone.Count - at);
                infWeight.RemoveRange(at, infWeight.Count - at);
                infBone.Add(dominant);
                infWeight.Add(1f);
                sumW = 1f;
            }

            for (var i = at; i < infWeight.Count; i++) infWeight[i] /= sumW;
            while (infBone.Count < at + Influences)
            {
                infBone.Add(-1);
                infWeight.Add(0f);
            }
        }

        /// Each vertex's Influences heaviest bones (null past the last) and
        /// weights, heaviest first. By name: BoneNames only holds the bones
        /// that are some vertex's heaviest. Worked out once per geometry and
        /// kept with it: covers are rebuilt as regions move, and these are
        /// megabytes for a body, on the large-object heap.
        private static (string?[] Bone, float[] Weight) WeightsOf(MdlGeometry geo)
            => Weights.GetValue(geo, static g => new TopWeights(TopOf(g))).Value;

        private sealed record TopWeights((string?[] Bone, float[] Weight) Value);

        private static readonly ConditionalWeakTable<MdlGeometry, TopWeights> Weights = new();

        private static (string?[] Bone, float[] Weight) TopOf(MdlGeometry geo)
        {

            var n = geo.Positions.Length;
            var vb = new string?[n * Influences];
            var vw = new float[n * Influences];

            foreach (var (name, list) in geo.ByBone)
                foreach (var w in list)
                {
                    if ((uint)w.Index >= (uint)n) continue;

                    // Into the vertex's list, heaviest first.
                    var at = w.Index * Influences;
                    var k = Influences - 1;
                    if (vb[at + k] != null && vw[at + k] >= w.Weight) continue;
                    while (k > 0 && (vb[at + k - 1] == null || vw[at + k - 1] < w.Weight))
                    {
                        vb[at + k] = vb[at + k - 1];
                        vw[at + k] = vw[at + k - 1];
                        k--;
                    }

                    vb[at + k] = name;
                    vw[at + k] = w.Weight;
                }

            return (vb, vw);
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

            if (blend)
            {
                t.BindPos = new Vector3[n];
                for (var i = 0; i < n; i++) t.BindPos[to[i]] = sum[i] / Math.Max(count[i], 1);
                t.InvBind = new Matrix4x4[boneNames.Count];
                for (var bi = 0; bi < boneNames.Count; bi++)
                {
                    var bx = bind[boneNames[bi]];
                    t.InvBind[bi] = Matrix4x4.CreateTranslation(-bx.Pos) *
                                    Matrix4x4.CreateFromQuaternion(Quaternion.Inverse(bx.Rot)) *
                                    Matrix4x4.CreateScale(Vector3.One / bx.Scale);
                }

                t.InfBone = new short[n * Influences];
                t.InfWeight = new float[n * Influences];
                t.InfLocal = new Vector3[n * Influences];
                for (var i = 0; i < n; i++)
                {
                    var p = sum[i] / Math.Max(count[i], 1);
                    var to4 = to[i] * Influences;
                    for (var k = 0; k < Influences; k++)
                    {
                        var ib = infBone[i * Influences + k];
                        t.InfBone[to4 + k] = ib;
                        if (ib < 0) continue;

                        var b = bind[boneNames[ib]];
                        t.InfWeight[to4 + k] = infWeight[i * Influences + k];
                        t.InfLocal[to4 + k] = Vector3.Transform(p - b.Pos, Quaternion.Inverse(b.Rot)) / b.Scale;
                    }
                }

                // The same, as entries grouped by bone, for Project.
                var eRuns = new int[boneNames.Count + 1];
                for (var i = 0; i < t.InfBone.Length; i++)
                    if (t.InfBone[i] >= 0) eRuns[t.InfBone[i] + 1]++;
                for (var bi = 0; bi < boneNames.Count; bi++) eRuns[bi + 1] += eRuns[bi];

                var total = eRuns[boneNames.Count];
                t.EntryRuns = eRuns;
                t.EX = new float[total];
                t.EY = new float[total];
                t.EZ = new float[total];
                t.EW = new float[total];
                t.ECorner = new int[total];
                var put = (int[])eRuns.Clone();
                for (var i = 0; i < t.InfBone.Length; i++)
                {
                    var ib = t.InfBone[i];
                    if (ib < 0) continue;

                    var e = put[ib]++;
                    var w = t.InfWeight[i];
                    var l = t.InfLocal[i];
                    t.EX[e] = l.X * w;
                    t.EY[e] = l.Y * w;
                    t.EZ[e] = l.Z * w;
                    t.EW[e] = w;
                    t.ECorner[e] = i / Influences;
                }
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
