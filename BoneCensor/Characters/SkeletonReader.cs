using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// Scale includes the draw object's scale (height slider, race). PoseScale is
/// the bone's own pose scale without it, for offsets that are already measured
/// in body-relative units.
internal readonly record struct BoneXf(Vector3 Pos, Quaternion Rot, Vector3 Scale, Vector3 PoseScale)
{
    public float Uniform => (Scale.X + Scale.Y + Scale.Z) / 3f;
    public float Largest => MathF.Max(Scale.X, MathF.Max(Scale.Y, Scale.Z));
    public float PoseUniform => (PoseScale.X + PoseScale.Y + PoseScale.Z) / 3f;
}

/// The draw object's transform: model space -> world space.
internal readonly record struct DrawXf(Vector3 Pos, Quaternion Rot, Vector3 Scale)
{
    public Vector3 WorldToModel(Vector3 world)
        => Vector3.Transform(world - Pos, Quaternion.Inverse(Rot)) / Scale;

    /// Direction only; not normalised.
    public Vector3 WorldDirToModel(Vector3 dir)
        => Vector3.Transform(dir, Quaternion.Inverse(Rot)) / Scale;
}

internal static unsafe class SkeletonReader
{
    /// Fills `output` with every bone of every partial skeleton, in world space.
    /// Values are post-Customize+: C+ edits the live pose, so its scaling and
    /// translation are already baked into what we read here.
    public static bool TryGetBones(IntPtr address, Dictionary<string, BoneXf> output)
        => TryGetBones(address, output, out _);

    public static bool TryGetBones(IntPtr address, Dictionary<string, BoneXf> output, out DrawXf drawXf)
    {
        output.Clear();
        drawXf = default;
        if (!Full.Read(address)) return false;

        drawXf = Full.Draw;
        foreach (var (name, xf) in Full) output[name] = xf;
        return output.Count > 0;
    }

    /// Every bone with its parent, in world space, for the skeleton view.
    public static bool TryGetTree(IntPtr address, List<BoneNode> output)
    {
        output.Clear();
        if (!Full.Read(address)) return false;
        Full.ReadTree(output);
        return output.Count > 0;
    }

    // For the dictionary reads above (config window, picking). Framework thread.
    private static readonly LiveBones Full = new();

    /// The skeleton's reference (bind) pose in model space: where each bone
    /// sat when the meshes were skinned. Pos/Rot/Scale are model-space, and
    /// PoseScale mirrors Scale. Chained from the parent-local reference pose.
    public static bool TryGetBindPose(IntPtr address, Dictionary<string, BoneXf> output)
        => TryGetBindPose(address, output, null);

    /// The same, also filling `parents` with each bone's parent's name.
    public static bool TryGetBindPose(IntPtr address, Dictionary<string, BoneXf> output,
                                      Dictionary<string, string>? parents)
    {
        output.Clear();
        parents?.Clear();
        if (address == IntPtr.Zero) return false;

        var go = (CSGameObject*)address;
        var draw = go->DrawObject;
        if (draw == null) return false;
        if (draw->Object.GetObjectType() != ObjectType.CharacterBase) return false;

        var skel = ((CharacterBase*)draw)->Skeleton;
        if (skel == null || skel->PartialSkeletonCount == 0) return false;

        var part = Scratch;
        if (!ReadReferencePose(skel->PartialSkeletons[0].GetHavokPose(0), part, parents)) return false;
        foreach (var (name, xf) in part) output[name] = xf;

        for (var p = 1; p < skel->PartialSkeletonCount; p++)
            if (ReadReferencePose(skel->PartialSkeletons[p].GetHavokPose(0), part, parents))
                Merge(output, part);

        return output.Count > 0;
    }

    // Framework thread only, like every caller.
    private static readonly List<(string Name, BoneXf Xf)> Scratch = new(256);

    // Bone names per havok skeleton. Decoding a name allocates a string, and
    // every bone of every character is read every frame, so names are kept
    // and only re-read when the bytes in memory stop matching them.
    private static readonly Dictionary<nint, string?[]> Names = new();

    /// The name of bone `i`, from the cache when it still matches memory.
    private static string? BoneName(hkaSkeleton* hk, int i, int count)
    {
        if (!Names.TryGetValue((nint)hk, out var names) || names.Length != count)
        {
            // Skeletons come and go with characters and zones; start over
            // rather than track which are gone.
            if (Names.Count > 1024) Names.Clear();
            Names[(nint)hk] = names = new string?[count];
        }

        var raw = (byte*)((ulong)hk->Bones[i].Name.StringAndFlag & ~1UL);
        if (raw == null) return null;

        var cached = names[i];
        if (cached != null && Matches(raw, cached)) return cached;
        return names[i] = hk->Bones[i].Name.String;
    }

    /// Whether the NUL-terminated bytes at `raw` spell `s`. Bone names are
    /// ASCII; anything else simply never matches and is decoded each time.
    private static bool Matches(byte* raw, string s)
    {
        for (var i = 0; i < s.Length; i++)
            if (raw[i] != s[i] || s[i] > 0x7F) return false;
        return raw[s.Length] == 0;
    }

    private static bool ReadReferencePose(hkaPose* pose, List<(string Name, BoneXf Xf)> into,
                                          Dictionary<string, string>? parents)
    {
        into.Clear();
        if (pose == null || pose->Skeleton == null) return false;

        var hk = pose->Skeleton;
        var count = hk->Bones.Length;
        if (count == 0 || hk->ReferencePose.Length < count || hk->ParentIndices.Length < count) return false;

        var pos = new Vector3[count];
        var rot = new Quaternion[count];
        var scl = new Vector3[count];

        for (var i = 0; i < count; i++)
        {
            var xf = &hk->ReferencePose.Data[i];
            var q  = *(Vector4*)&xf->Rotation;
            var s  = *(Vector4*)&xf->Scale;
            var tr = *(Vector4*)&xf->Translation;

            var lp = new Vector3(tr.X, tr.Y, tr.Z);
            var lr = Quaternion.Normalize(new Quaternion(q.X, q.Y, q.Z, q.W));
            var ls = new Vector3(s.X, s.Y, s.Z);

            // Havok stores parents before children.
            var parent = hk->ParentIndices.Data[i];
            if (parent >= 0 && parent < i)
            {
                pos[i] = pos[parent] + Vector3.Transform(lp * scl[parent], rot[parent]);
                rot[i] = Quaternion.Normalize(rot[parent] * lr);
                scl[i] = scl[parent] * ls;
            }
            else
            {
                pos[i] = lp; rot[i] = lr; scl[i] = ls;
            }

            var name = BoneName(hk, i, count);
            if (string.IsNullOrEmpty(name)) continue;
            into.Add((name, new BoneXf(pos[i], rot[i], scl[i], scl[i])));

            // The main skeleton's parent wins, as its bones do in Merge.
            if (parents != null && parent >= 0 && parent < i && BoneName(hk, parent, count) is { Length: > 0 } up)
                parents.TryAdd(name, up);
        }

        return into.Count > 0;
    }

    /// Adds a partial skeleton's bones. Partials repeat the chain they hang off
    /// (the face skeleton reaches down to j_kao), so the last bone already known,
    /// the one nearest the partial's own bones, lines it up with the main skeleton; nothing is assumed
    /// about which space the partial's own pose is in. Bones already present
    /// keep the main skeleton's values.
    private static void Merge(Dictionary<string, BoneXf> output, List<(string Name, BoneXf Xf)> part)
    {
        var align = false;
        var dr = Quaternion.Identity;
        var ds = 1f;
        Vector3 from = default, to = default;

        foreach (var (name, xf) in part)
        {
            if (!output.TryGetValue(name, out var o)) continue;
            dr = Quaternion.Normalize(o.Rot * Quaternion.Inverse(xf.Rot));
            ds = o.Uniform / MathF.Max(xf.Uniform, 1e-4f);
            from = xf.Pos;
            to = o.Pos;
            align = true;
        }

        foreach (var (name, xf) in part)
        {
            if (output.ContainsKey(name)) continue;
            output[name] = !align ? xf : new BoneXf(
                to + Vector3.Transform((xf.Pos - from) * ds, dr),
                Quaternion.Normalize(dr * xf.Rot),
                xf.Scale * ds,
                xf.PoseScale * ds);
        }
    }
}
