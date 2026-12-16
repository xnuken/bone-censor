using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// A bone with the bone it hangs off; see LiveBones.ReadTree.
internal readonly record struct BoneNode(string Name, BoneXf Xf, string? Parent, int Partial);

/// One character's live bones, in world space, read when asked for.
///
/// Reading every bone of every character each frame and filling a
/// dictionary with them was ~5 ms a frame with 80 characters, while a
/// character's rules, body frame and cover use a few dozen. This keeps the
/// pose pointers and each skeleton's name -> index map (made once per
/// skeleton) and transforms only the bones looked up.
///
/// Same values as filling a dictionary the old way: the main skeleton's
/// bones win; each further partial skeleton (face, hair, tail) adds the
/// bones not already known, lined up on the last of its bones that is
/// (see Merge in SkeletonReader's history: the partial repeats the chain
/// it hangs off).
///
/// Holds raw pointers into the game's skeleton: valid for the frame it was
/// read in, on the framework thread only. Read() again before reuse.
internal sealed unsafe class LiveBones : IReadOnlyDictionary<string, BoneXf>
{
    private const int MaxPartials = 16;

    private readonly hkaPose*[] pose = new hkaPose*[MaxPartials];
    private readonly Names?[] names = new Names?[MaxPartials];

    // Per partial past the first, its alignment to the bones before it,
    // worked out the first time one of its bones is asked for.
    private readonly byte[] alignState = new byte[MaxPartials];      // 0 not yet, 1 none, 2 aligned
    private readonly Quaternion[] alignRot = new Quaternion[MaxPartials];
    private readonly float[] alignScale = new float[MaxPartials];
    private readonly Vector3[] alignFrom = new Vector3[MaxPartials];
    private readonly Vector3[] alignTo = new Vector3[MaxPartials];

    // Per partial: its model pose is out of date for some bones (see Model).
    private readonly bool[] stale = new bool[MaxPartials];

    private int partials;
    private Matrix4x4 m;
    private Quaternion drawRot;
    private Vector3 drawScale;

    public DrawXf Draw { get; private set; }

    /// Bones read since Read() whose model pose was out of date and was
    /// worked out from their local pose instead. For the target report.
    public int Recomputed { get; private set; }

    /// Whether any skeleton's model pose was out of date when read.
    public bool AnyStale
    {
        get
        {
            for (var p = 0; p < partials; p++)
                if (stale[p]) return true;
            return false;
        }
    }

    /// Reads which skeletons `address` has; false (and empty) when it has
    /// none readable, as SkeletonReader.TryGetBones.
    public bool Read(IntPtr address)
    {
        partials = 0;
        Recomputed = 0;
        if (address == IntPtr.Zero) return false;

        var go = (CSGameObject*)address;
        var draw = go->DrawObject;
        if (draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return false;

        var skel = ((CharacterBase*)draw)->Skeleton;
        if (skel == null || skel->PartialSkeletonCount == 0) return false;

        var t = skel->Transform;

        // Explicit copy: t.Rotation is FFXIVClientStructs' own Quaternion, which
        // converts implicitly in BOTH directions and would make '*' ambiguous
        // against System.Numerics.Quaternion (CS0034).
        drawRot = new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W);
        drawScale = new Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z);
        m = Matrix4x4.CreateScale(drawScale) * Matrix4x4.CreateFromQuaternion(drawRot)
          * Matrix4x4.CreateTranslation(t.Position.X, t.Position.Y, t.Position.Z);
        Draw = new DrawXf(new Vector3(t.Position.X, t.Position.Y, t.Position.Z), drawRot, drawScale);

        var count = Math.Min((int)skel->PartialSkeletonCount, MaxPartials);
        for (var p = 0; p < count; p++)
        {
            var hp = skel->PartialSkeletons[p].GetHavokPose(0);
            var n = Usable(hp) ? Names.For(hp->Skeleton) : null;
            if (n == null || n.Named == 0)
            {
                if (p == 0) return false;      // no main skeleton, nothing at all
                n = null;
            }

            pose[p] = n != null ? hp : null;
            names[p] = n;
            stale[p] = n != null && hp->ModelInSync == 0 && hp->LocalPose.Length >= hp->Skeleton->Bones.Length &&
                       hp->BoneFlags.Length >= hp->Skeleton->Bones.Length;
            alignState[p] = 0;
        }

        partials = count;
        return true;
    }

    private static bool Usable(hkaPose* hp)
    {
        if (hp == null || hp->Skeleton == null) return false;
        var count = hp->Skeleton->Bones.Length;
        return count > 0 && hp->ModelPose.Length >= count && hp->ModelPose.Data != null;
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out BoneXf value)
        => TryGet(key, partials, out value);

    public bool ContainsKey(string key)
    {
        for (var p = 0; p < partials; p++)
            if (names[p]?.IndexOf(key) >= 0) return true;
        return false;
    }

    /// Looks `key` up in partials before `limit` only.
    private bool TryGet(string key, int limit, out BoneXf value)
    {
        for (var p = 0; p < limit; p++)
        {
            var i = names[p]?.IndexOf(key) ?? -1;
            if (i < 0) continue;
            value = At(p, i);
            return true;
        }

        value = default;
        return false;
    }

    /// Bone `i` of partial `p`, in world space, lined up if `p` > 0.
    private BoneXf At(int p, int i)
    {
        var raw = Raw(p, i);
        if (p == 0) return raw;

        if (alignState[p] == 0) Align(p);
        if (alignState[p] == 1) return raw;

        var dr = alignRot[p];
        var ds = alignScale[p];
        return new BoneXf(alignTo[p] + Vector3.Transform((raw.Pos - alignFrom[p]) * ds, dr),
                          Quaternion.Normalize(dr * raw.Rot), raw.Scale * ds, raw.PoseScale * ds);
    }

    private BoneXf Raw(int p, int i)
    {
        var (tr, q, s) = Model(p, i, 0);
        var ds = drawScale;
        return new BoneXf(Vector3.Transform(tr, m),
                          Quaternion.Normalize(drawRot * q),
                          s * ds,
                          s);
    }

    // Havok's model-space flag for a bone whose model transform is out of
    // date (hkaPose::F_BONE_MODEL_DIRTY).
    private const uint ModelDirty = 0x2;

    /// Bone `i` of partial `p` in model space. Physics (breasts, hair,
    /// cloth on body mods) moves bones by writing their local transforms
    /// and flagging the model ones out of date until the game syncs them;
    /// read raw, those bones would sit where the animation left them,
    /// before the jiggle. Worked out from the local pose here instead, the
    /// way havok would, without writing anything back.
    private (Vector3 Pos, Quaternion Rot, Vector3 Scale) Model(int p, int i, int depth)
    {
        var hp = pose[p];
        if (stale[p] && depth < 64 && (hp->BoneFlags.Data[i] & ModelDirty) != 0)
        {
            Recomputed++;
            var local = Read(&hp->LocalPose.Data[i]);
            var parent = names[p]!.Parents[i];
            if (parent < 0 || parent >= i) return local;

            var (pp, pr, ps) = Model(p, parent, depth + 1);
            return (pp + Vector3.Transform(ps * local.Pos, pr),
                    Quaternion.Normalize(pr * local.Rot),
                    ps * local.Scale);
        }

        return Read(&hp->ModelPose.Data[i]);
    }

    private static (Vector3 Pos, Quaternion Rot, Vector3 Scale) Read(
        FFXIVClientStructs.Havok.Common.Base.Math.QsTransform.hkQsTransformf* xf)
    {
        var q  = *(Vector4*)&xf->Rotation;
        var s  = *(Vector4*)&xf->Scale;
        var tr = *(Vector4*)&xf->Translation;
        return (new Vector3(tr.X, tr.Y, tr.Z), new Quaternion(q.X, q.Y, q.Z, q.W), new Vector3(s.X, s.Y, s.Z));
    }

    private void Align(int p)
    {
        alignState[p] = 1;
        var n = names[p]!;
        for (var i = n.List.Length - 1; i >= 0; i--)
        {
            var name = n.List[i];
            if (string.IsNullOrEmpty(name) || n.IndexOf(name) != i) continue;
            if (!TryGet(name, p, out var o)) continue;

            var xf = Raw(p, i);
            alignRot[p] = Quaternion.Normalize(o.Rot * Quaternion.Inverse(xf.Rot));
            alignScale[p] = o.Uniform / MathF.Max(xf.Uniform, 1e-4f);
            alignFrom[p] = xf.Pos;
            alignTo[p] = o.Pos;
            alignState[p] = 2;
            return;
        }
    }

    public BoneXf this[string key]
        => TryGetValue(key, out var v) ? v : throw new KeyNotFoundException(key);

    /// Every bone, as the old full read gave them. Reads all of them: for
    /// the config window, not the frame.
    public IEnumerator<KeyValuePair<string, BoneXf>> GetEnumerator()
    {
        for (var p = 0; p < partials; p++)
        {
            var n = names[p];
            if (n == null) continue;
            for (var i = 0; i < n.List.Length; i++)
            {
                var name = n.List[i];
                if (string.IsNullOrEmpty(name) || n.IndexOf(name) != i) continue;

                var earlier = false;
                for (var q = 0; q < p && !earlier; q++)
                    earlier = names[q]?.IndexOf(name) >= 0;
                if (!earlier) yield return new(name, At(p, i));
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// Every bone, as the enumerator gives them, with the nearest named bone
    /// it hangs off (null for a root) and which skeleton it comes from: 0 the
    /// body, then face, hair, tail and the like. For the skeleton view.
    public void ReadTree(List<BoneNode> into)
    {
        into.Clear();
        for (var p = 0; p < partials; p++)
        {
            var n = names[p];
            if (n == null) continue;
            for (var i = 0; i < n.List.Length; i++)
            {
                var name = n.List[i];
                if (string.IsNullOrEmpty(name) || n.IndexOf(name) != i) continue;

                var earlier = false;
                for (var q = 0; q < p && !earlier; q++)
                    earlier = names[q]?.IndexOf(name) >= 0;
                if (earlier) continue;

                // Havok stores parents before children; the guard keeps a
                // bad index from looping.
                var up = n.Parents[i];
                while (up >= 0 && up < i && string.IsNullOrEmpty(n.List[up])) up = n.Parents[up];
                into.Add(new BoneNode(name, At(p, i), up >= 0 && up < i ? n.List[up] : null, p));
            }
        }
    }

    public int Count
    {
        get
        {
            var c = 0;
            using var e = GetEnumerator();
            while (e.MoveNext()) c++;
            return c;
        }
    }

    public IEnumerable<string> Keys
    {
        get { foreach (var kv in this) yield return kv.Key; }
    }

    public IEnumerable<BoneXf> Values
    {
        get { foreach (var kv in this) yield return kv.Value; }
    }

    /// A havok skeleton's bone names and name -> index, made once per
    /// skeleton and remade when it no longer matches memory.
    private sealed class Names
    {
        // Skeletons come and go with characters and zones; start over
        // rather than track which are gone.
        private const int MaxKept = 1024;
        private static readonly Dictionary<nint, Names> Cache = new();

        private nint bones;
        private nint firstName, lastName;
        public string?[] List = Array.Empty<string?>();
        public short[] Parents = Array.Empty<short>();
        public int Named;
        private readonly Dictionary<string, int> index = new(StringComparer.Ordinal);

        public int IndexOf(string name) => index.TryGetValue(name, out var i) ? i : -1;

        public static Names For(hkaSkeleton* hk)
        {
            if (!Cache.TryGetValue((nint)hk, out var n))
            {
                if (Cache.Count > MaxKept) Cache.Clear();
                Cache[(nint)hk] = n = new Names();
            }

            if (!n.Matches(hk)) n.Fill(hk);
            return n;
        }

        private static nint NamePtr(hkaSkeleton* hk, int i)
            => (nint)((ulong)hk->Bones[i].Name.StringAndFlag & ~1UL);

        // The same skeleton: same bone array, count and name pointers at
        // both ends. A new skeleton at a freed one's address gets its own
        // bone array and names from its own file.
        private bool Matches(hkaSkeleton* hk)
        {
            var count = hk->Bones.Length;
            return count == List.Length && (nint)hk->Bones.Data == bones &&
                   NamePtr(hk, 0) == firstName && NamePtr(hk, count - 1) == lastName;
        }

        private void Fill(hkaSkeleton* hk)
        {
            var count = hk->Bones.Length;
            List = new string?[count];
            Parents = new short[count];
            var parents = hk->ParentIndices.Length >= count ? hk->ParentIndices.Data : null;
            for (var i = 0; i < count; i++) Parents[i] = parents != null ? parents[i] : (short)-1;
            index.Clear();
            Named = 0;
            for (var i = 0; i < count; i++)
            {
                if (NamePtr(hk, i) == 0) continue;
                var name = hk->Bones[i].Name.String;
                List[i] = name;
                if (string.IsNullOrEmpty(name)) continue;
                Named++;
                index.TryAdd(name, i);      // a repeated name: the first one, as Merge kept
            }

            bones = (nint)hk->Bones.Data;
            firstName = count > 0 ? NamePtr(hk, 0) : 0;
            lastName = count > 0 ? NamePtr(hk, count - 1) : 0;
        }
    }
}
