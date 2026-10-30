using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

namespace BoneCensor;

/// Triangles from the equipped models, each corner pinned to its dominant
/// bone in the bind pose, for posing with the live skeleton every frame.
/// Corners closer than the builder's merge distance on the same bone are
/// one corner, which drops the triangles between them: the few-pixel grids
/// these are drawn into don't need a dense body's detail. One bone per
/// corner is close enough to see what is in front of what, as in Pick.
internal sealed class PinnedTris
{
    public string[] BoneNames = Array.Empty<string>();
    public short[] Bone = Array.Empty<short>();
    public Vector3[] Local = Array.Empty<Vector3>();

    /// Three corners per triangle, into Bone and Local.
    public int[] Index = Array.Empty<int>();

    public int Count => Index.Length / 3;

    /// Corners per worker when projecting; fewer than two batches' worth
    /// stay on the calling thread.
    private const int Batch = 4096;

    // Per bone: its live transform, times the camera when projecting.
    // Framework thread only.
    private Matrix4x4[] boneMx = Array.Empty<Matrix4x4>();
    private bool[] have = Array.Empty<bool>();

    /// Every corner moved by its bone's live transform into `world`, which
    /// must hold Local.Length. NaN where the bone isn't in `live`.
    public void Pose(Dictionary<string, BoneXf> live, Vector3[] world)
    {
        Matrices(live, Matrix4x4.Identity);
        for (var v = 0; v < Local.Length; v++)
            world[v] = have[Bone[v]] ? Vector3.Transform(Local[v], boneMx[Bone[v]]) : new Vector3(float.NaN);
    }

    /// Every corner posed and put on the screen, into `at` and `depth`
    /// (Local.Length each). Depth is 0 where the bone isn't in `live` or
    /// the corner is at or behind the camera plane. Returns how many posed
    /// corners didn't project.
    public int Project(Dictionary<string, BoneXf> live, Vector2[] at, float[] depth)
    {
        if (!Projection.Valid)
        {
            Array.Clear(depth, 0, Local.Length);
            return Local.Length;
        }

        Matrices(live, Projection.ViewProj);

        var n = Local.Length;
        if (n < 2 * Batch) return ProjectRange(0, n, at, depth);

        var behind = 0;
        Parallel.For(0, (n + Batch - 1) / Batch, b =>
        {
            var miss = ProjectRange(b * Batch, Math.Min((b + 1) * Batch, n), at, depth);
            if (miss > 0) System.Threading.Interlocked.Add(ref behind, miss);
        });
        return behind;
    }

    private int ProjectRange(int from, int to, Vector2[] at, float[] depth)
    {
        var behind = 0;
        for (var v = from; v < to; v++)
        {
            depth[v] = 0f;
            var b = Bone[v];
            if (!have[b]) continue;

            if (Projection.ClipToScreen(Vector4.Transform(new Vector4(Local[v], 1f), boneMx[b]), out at[v], out var z))
                depth[v] = z;
            else
                behind++;
        }

        return behind;
    }

    /// Each bone's live transform as a matrix (scale, rotate, move), then `then`.
    private void Matrices(Dictionary<string, BoneXf> live, in Matrix4x4 then)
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

        public PinnedTris Build()
        {
            var local = new Vector3[bone.Count];
            for (var i = 0; i < local.Length; i++)
            {
                var b = bind[boneNames[bone[i]]];
                var p = sum[i] / Math.Max(count[i], 1);
                local[i] = Vector3.Transform(p - b.Pos, Quaternion.Inverse(b.Rot)) / b.Scale;
            }

            return new PinnedTris
            {
                BoneNames = boneNames.ToArray(),
                Bone = bone.ToArray(),
                Local = local,
                Index = index.ToArray(),
            };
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
