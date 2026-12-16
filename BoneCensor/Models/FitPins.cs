using System;
using System.Collections.Generic;
using System.Numerics;

namespace BoneCensor;

/// Where an automatic fit sits, as a few of the skin points it measured,
/// each skinned to its bones the way the game skins them.
///
/// A fit used to be an offset from the rule's Bone A. On bodies whose skin
/// follows other bones (IVCS breasts are weighted to iv_c_mune_* and their
/// physics, not j_mune_*), the skin moves on its own while the offset stays
/// with Bone A, so the region drifts off as they move. Posed from the
/// pinned points, it moves with the skin itself.
///
/// Each point keeps every bone it's weighted to, not only its heaviest:
/// breast skin on body mods is often mostly spine near the base and mostly
/// breast or nipple bones further out, and only the blend of all of them
/// follows the physics and the breast bones' scale.
internal sealed class FitPins
{
    /// One bone's share of a point: where the point sits in that bone's
    /// bind space (bind scale divided out), and how much it follows it.
    public readonly record struct Influence(string Bone, float Weight, Vector3 Local);

    /// A measured vertex: where it is in the bind pose, where it is posed
    /// (Live, world space), and its skin weights.
    public readonly record struct Skin(Vector3 Bind, Vector3 Live, (string Bone, float Weight)[] Weights)
    {
        /// At rest: posed where it is in the bind pose.
        public Skin(Vector3 pos, (string Bone, float Weight)[] weights) : this(pos, pos, weights) { }
    }

    /// Point i's influences are Influences[Start[i] .. Start[i + 1]].
    public readonly Influence[] Influences;
    public readonly int[] Start;

    /// The fit's offset from the points' mean, and its outward direction,
    /// skinned with the points' average weights.
    public readonly Influence[] Residual;
    public readonly Influence[] Dir;

    /// The bone with the most weight across the points; sizes the region.
    public readonly string Carrier;

    public int Count => Start.Length - 1;

    private FitPins(Influence[] influences, int[] start, Influence[] residual, Influence[] dir, string carrier)
    {
        Influences = influences;
        Start = start;
        Residual = residual;
        Dir = dir;
        Carrier = carrier;
    }

    /// Picks `count` of the measured points nearest the fit's centre and
    /// pins each to its bones. `bind` is the skeleton's bind pose; bones it
    /// lacks are left out of a point and the rest renormalised. `centre`
    /// and `dir` are in the space of `pose`, the pose the points' Live
    /// positions are in (the bind pose itself when null). Null when fewer
    /// than three points have a bone both have.
    public static FitPins? Pin(List<Skin> points, Vector3 centre, Vector3 dir,
                               IReadOnlyDictionary<string, BoneXf> bind, int count = 16,
                               IReadOnlyDictionary<string, BoneXf>? pose = null)
    {
        pose ??= bind;
        var usable = points.FindAll(p => Array.Exists(p.Weights, w => w.Weight > 0f && bind.ContainsKey(w.Bone) &&
                                                                     pose.ContainsKey(w.Bone)));
        if (usable.Count < 3) return null;

        usable.Sort((x, y) => Vector3.DistanceSquared(x.Live, centre).CompareTo(Vector3.DistanceSquared(y.Live, centre)));
        if (usable.Count > count) usable.RemoveRange(count, usable.Count - count);

        var influences = new List<Influence>(usable.Count * 4);
        var start = new int[usable.Count + 1];
        var mean = Vector3.Zero;
        var total = new Dictionary<string, float>(StringComparer.Ordinal);
        for (var i = 0; i < usable.Count; i++)
        {
            var (pos, live, weights) = usable[i];
            start[i] = influences.Count;
            mean += live;

            var sum = 0f;
            foreach (var (bone, w) in weights)
                if (w > 0f && bind.ContainsKey(bone) && pose.ContainsKey(bone)) sum += w;

            foreach (var (bone, w) in weights)
            {
                if (w <= 0f || !bind.TryGetValue(bone, out var b) || !pose.ContainsKey(bone)) continue;
                influences.Add(new Influence(bone, w / sum, ToLocal(b, pos)));
                total[bone] = total.GetValueOrDefault(bone) + w / sum;
            }
        }

        start[usable.Count] = influences.Count;
        mean /= usable.Count;

        // The average skin at the spot carries the offset and the direction,
        // as if they were a vertex there too.
        var share = new List<KeyValuePair<string, float>>(total);
        share.Sort((x, y) => y.Value.CompareTo(x.Value));
        if (share.Count > 4) share.RemoveRange(4, share.Count - 4);
        var shareSum = 0f;
        foreach (var kv in share) shareSum += kv.Value;

        var unitDir = dir.LengthSquared() > 1e-8f ? Vector3.Normalize(dir) : Vector3.UnitZ;
        var residual = new Influence[share.Count];
        var dirs = new Influence[share.Count];
        for (var i = 0; i < share.Count; i++)
        {
            var (bone, w) = (share[i].Key, share[i].Value / shareSum);
            var b = pose[bone];
            var inv = Quaternion.Inverse(b.Rot);
            residual[i] = new Influence(bone, w, Vector3.Transform(centre - mean, inv) / Safe(b.Scale));
            dirs[i] = new Influence(bone, w, Vector3.Transform(unitDir, inv));
        }

        return new FitPins(influences.ToArray(), start, residual, dirs, share[0].Key);
    }

    /// The fit's centre and outward direction on the live skeleton, and the
    /// carrier with the points' bones' scale blended in (Sized). False when
    /// the carrier or most points' bones are missing; the offset from Bone A
    /// is used then.
    public bool TryPose(IReadOnlyDictionary<string, BoneXf> live, out Vector3 centre, out Vector3 normal,
                        out BoneXf carrier)
    {
        centre = normal = default;
        if (!TrySized(live, out carrier)) return false;

        var sum = Vector3.Zero;
        var n = 0;
        for (var i = 0; i < Count; i++)
        {
            if (!TryPosePoint(live, i, out var p)) continue;
            sum += p;
            n++;
        }

        if (n * 2 < Count) return false;

        var offset = Vector3.Zero;
        var nrm = Vector3.Zero;
        for (var i = 0; i < Residual.Length; i++)
        {
            if (!live.TryGetValue(Residual[i].Bone, out var xf)) continue;
            offset += Residual[i].Weight * Vector3.Transform(Residual[i].Local * xf.Scale, xf.Rot);
            nrm += Dir[i].Weight * Vector3.Transform(Dir[i].Local, xf.Rot);
        }

        centre = sum / n + offset;
        normal = nrm.LengthSquared() > 1e-8f ? Vector3.Normalize(nrm) : Vector3.Transform(Dir[0].Local, carrier.Rot);
        return true;
    }

    /// The carrier as it is in `pose`, its scale the points' blend of their
    /// bones' scales: a breast mostly on the spine near its base still grows
    /// with the breast bones' share.
    public bool TrySized(IReadOnlyDictionary<string, BoneXf> pose, out BoneXf sized)
    {
        if (!pose.TryGetValue(Carrier, out sized)) return false;

        Vector3 scale = Vector3.Zero, poseScale = Vector3.Zero;
        var w = 0f;
        foreach (var r in Residual)
        {
            if (!pose.TryGetValue(r.Bone, out var xf)) continue;
            scale += r.Weight * xf.Scale;
            poseScale += r.Weight * xf.PoseScale;
            w += r.Weight;
        }

        if (w > 1e-4f) sized = sized with { Scale = scale / w, PoseScale = poseScale / w };
        return true;
    }

    /// Each point on the live skeleton, for drawing them.
    public IEnumerable<Vector3> Points(IReadOnlyDictionary<string, BoneXf> live)
    {
        for (var i = 0; i < Count; i++)
            if (TryPosePoint(live, i, out var p))
                yield return p;
    }

    /// The bones the points follow, heaviest first, with their share, for
    /// the log.
    public string Describe()
    {
        var parts = new List<string>(Residual.Length);
        foreach (var r in Residual) parts.Add($"{r.Bone} {r.Weight:P0}");
        return string.Join(", ", parts);
    }

    /// Every vertex of `g` posed, in the space of `pose`; NaN where the
    /// skeletons lack most of a vertex's bones.
    public static Vector3[] SkinAll(MdlGeometry g, IReadOnlyDictionary<string, BoneXf> bind,
                                    IReadOnlyDictionary<string, BoneXf> pose)
    {
        var n = g.Positions.Length;
        var sum = new Vector3[n];
        var weight = new float[n];
        foreach (var (bone, list) in g.ByBone)
        {
            if (!bind.TryGetValue(bone, out var b) || !pose.TryGetValue(bone, out var l)) continue;

            // As TryPosePoint: into the bone's bind space, out by its pose.
            var invB = Quaternion.Inverse(b.Rot);
            var scale = l.Scale / Safe(b.Scale);
            foreach (var wv in list)
            {
                var local = Vector3.Transform(g.Positions[wv.Index] - b.Pos, invB) * scale;
                sum[wv.Index] += wv.Weight * (l.Pos + Vector3.Transform(local, l.Rot));
                weight[wv.Index] += wv.Weight;
            }
        }

        for (var i = 0; i < n; i++)
            sum[i] = weight[i] >= 0.5f ? sum[i] / weight[i] : new Vector3(float.NaN);
        return sum;
    }

    /// Linear blend skinning, renormalised over the bones the live skeleton
    /// has. False when it has under half the point's weight.
    private bool TryPosePoint(IReadOnlyDictionary<string, BoneXf> live, int i, out Vector3 pos)
    {
        pos = Vector3.Zero;
        var w = 0f;
        for (var k = Start[i]; k < Start[i + 1]; k++)
        {
            var inf = Influences[k];
            if (!live.TryGetValue(inf.Bone, out var xf)) continue;
            pos += inf.Weight * Pose(xf, inf.Local);
            w += inf.Weight;
        }

        if (w < 0.5f) return false;
        pos /= w;
        return true;
    }

    private static Vector3 Pose(in BoneXf b, Vector3 local) => b.Pos + Vector3.Transform(local * b.Scale, b.Rot);

    private static Vector3 ToLocal(in BoneXf b, Vector3 pos)
        => Vector3.Transform(pos - b.Pos, Quaternion.Inverse(b.Rot)) / Safe(b.Scale);

    private static Vector3 Safe(Vector3 s) => Vector3.Max(s, new Vector3(1e-4f));
}
