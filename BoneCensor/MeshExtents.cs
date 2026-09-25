using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// Measures how far the character's mesh surface sits from a bone, then hands
/// back a bone-local offset and radius ready to drop into a rule.
///
/// Primary selection is by skin weight: the vertices actually rigged to the
/// target bone. That is pose-robust and needs no guessing. The spatial cone is
/// only a fallback for bones absent from the model's bone tables.
internal static unsafe class MeshExtents
{
    private static readonly Dictionary<string, MdlGeometry?> cache = new(StringComparer.Ordinal);

    public struct FitResult
    {
        public bool Ok;
        public Vector3 LocalOffset;
        public float Radius;
        public int Samples;
        public int Considered;
        public bool UsedWeights;
        public string Note;
        public string Detail;
    }

    public static int CacheCount => cache.Count;

    public static void ClearCache()
    {
        cache.Clear();
        Svc.Log.Information("[BoneCensor] Model geometry cache cleared.");
    }

    public static IEnumerable<(string Path, string Status)> CacheEntries()
    {
        foreach (var (k, v) in cache)
            yield return (k, v?.Diagnostic ?? "FAILED");
    }

    /// Bones the loaded models actually skin to. Useful when a rule names a
    /// bone the mesh has never heard of.
    public static IEnumerable<string> KnownBones()
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var g in cache.Values)
            if (g != null)
                foreach (var b in g.ByBone.Keys) seen.Add(b);

        return seen;
    }

    // =====================================================================

    public static FitResult Fit(ICharacter chr, CensorRule rule, Configuration cfg)
    {
        var res = new FitResult { Note = string.Empty, Detail = string.Empty };

        var bones = new Dictionary<string, BoneXf>(256, StringComparer.Ordinal);
        if (!SkeletonReader.TryGetBones(chr.Address, bones))
        {
            res.Note = "skeleton not readable";
            return res;
        }

        if (!bones.TryGetValue(rule.BoneA, out var bone))
        {
            res.Note = $"bone '{rule.BoneA}' is not on this character";
            return res;
        }

        var traits = CharacterTraits.Read(chr);

        // ---- world <-> model space -------------------------------------
        // Model forward is +Z, and Vector3.Transform's row-vector convention
        // maps (0,0,1) to (sin r, 0, cos r), which is the game's own forward.
        var rotQ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, chr.Rotation);
        var invRot = Quaternion.Inverse(rotQ);
        var bonePos = Vector3.Transform(bone.Pos - chr.Position, invRot);

        // ---- direction to measure along, mirrored exactly as the renderer
        var yawFwd = new Vector3(MathF.Sin(chr.Rotation), 0f, MathF.Cos(chr.Rotation));
        var frame = BodyFrame.Build(bones, yawFwd);

        var mirrored = rule.MirrorRight && rule.BoneA.EndsWith("_r", StringComparison.Ordinal);

        var off = rule.Offset;
        if (mirrored) off.X = -off.X;

        var dirWorld = rule.Space switch
        {
            OffsetSpace.Body when frame.Valid =>
                frame.Right * off.X + frame.Up * off.Y + frame.Fwd * off.Z,
            OffsetSpace.BoneLocal => Vector3.Transform(off, bone.Rot),
            _ => off,
        };

        if (dirWorld.LengthSquared() < 1e-8f)
            dirWorld = frame.Valid ? frame.Fwd : yawFwd;

        var dirWorldUnit = Vector3.Normalize(dirWorld);
        var dirModel = Vector3.Normalize(Vector3.Transform(dirWorldUnit, invRot));

        // ---- gather ----------------------------------------------------
        var geoms = GeometryFor(chr);
        if (geoms.Count == 0)
        {
            res.Note = "no model geometry could be read (see /xllog)";
            return res;
        }

        var cosLimit = MathF.Cos(Math.Clamp(cfg.FitConeDegrees, 5f, 89f) * MathF.PI / 180f);
        var gather = MathF.Max(cfg.FitGatherRadius, 0.02f);
        var gatherSq = gather * gather;
        var threshold = Math.Clamp(cfg.FitWeightThreshold, 0.01f, 1f);

        var axial = new List<float>(8192);
        var lateral = new List<float>(8192);
        var parts = new List<string>();
        var considered = 0;

        void Accumulate(Vector3 v, bool useRadius)
        {
            var d = v - bonePos;
            var lenSq = d.LengthSquared();

            if (lenSq < 1e-8f) return;
            if (lenSq > 1f) return;                        // > 1 m: not this region
            if (useRadius && lenSq > gatherSq) return;

            var len = MathF.Sqrt(lenSq);
            var a = Vector3.Dot(d, dirModel);
            if (a / len < cosLimit) return;                // outside the cone

            axial.Add(a);
            lateral.Add((d - dirModel * a).Length());
        }

        if (cfg.FitUseWeights)
        {
            foreach (var (path, g) in geoms)
            {
                if (!g.ByBone.TryGetValue(rule.BoneA, out var weighted)) continue;

                var before = axial.Count;
                foreach (var wv in weighted)
                {
                    if (wv.Weight < threshold) continue;
                    considered++;
                    Accumulate(g.Positions[wv.Index], false);
                }

                if (axial.Count > before)
                    parts.Add($"{Path.GetFileName(path)} {axial.Count - before}");
            }

            res.UsedWeights = axial.Count > 0;
        }

        // Fallback: the bone is not in any bone table (custom IVCS bone on a
        // mesh that does not use it, say), so select on position instead.
        if (axial.Count < Math.Max(cfg.FitMinSamples, 4) && cfg.FitSpatialFallback)
        {
            axial.Clear();
            lateral.Clear();
            parts.Clear();
            considered = 0;
            res.UsedWeights = false;

            foreach (var (path, g) in geoms)
            {
                var before = axial.Count;
                foreach (var v in g.Positions)
                {
                    if (Vector3.DistanceSquared(v, bonePos) > gatherSq) continue;
                    considered++;
                    Accumulate(v, true);
                }

                if (axial.Count > before)
                    parts.Add($"{Path.GetFileName(path)} {axial.Count - before}");
            }
        }

        res.Considered = considered;
        res.Samples = axial.Count;

        if (axial.Count < Math.Max(cfg.FitMinSamples, 4))
        {
            var known = string.Join(", ", FirstFew(rule.BoneA));
            res.Note = $"only {axial.Count} usable vertices ({considered} candidates). " +
                       (res.UsedWeights || considered > 0
                           ? "Widen the cone, or lower the weight threshold."
                           : $"'{rule.BoneA}' is not skinned in this model. Similar: {known}");
            return res;
        }

        var pct = Math.Clamp(cfg.FitPercentile, 0.5f, 1f);
        var reach = Percentile(axial, pct);
        var radius = Percentile(lateral, pct);

        if (radius < reach * 0.15f) radius = reach * 0.35f;      // degenerate spread
        radius *= MathF.Max(cfg.FitPadding, 1f);

        // ---- divide out what the renderer will multiply back in ---------
        // Mirrors CensorRenderer exactly so the fit reproduces the measurement
        // at the character's current Customize+ and bust state.
        var bustBoost = rule.BustSensitivity > 0f && traits.Valid
            ? 1f + (traits.BustNorm - 0.5f) * rule.BustSensitivity
            : 1f;

        var scaleA = (rule.ScaleWithBone ? Math.Clamp(bone.Uniform, 0.05f, 8f) : 1f) * bustBoost;
        var radScale = (rule.ScaleWithBone ? Math.Clamp(bone.Largest, 0.05f, 8f) : 1f) * bustBoost;

        var reachRaw = reach;
        if (scaleA > 0.01f) reach /= scaleA;
        if (radScale > 0.01f) radius /= radScale;

        // Bone-local, because the renderer applies bone.Rot to the offset.
        var local = Vector3.Transform(dirWorldUnit * reach, Quaternion.Inverse(bone.Rot));

        // The renderer flips X again for _r bones, so pre-unflip it here.
        if (mirrored) local.X = -local.X;

        res.Ok = true;
        res.LocalOffset = local;
        res.Radius = radius;

        res.Note = $"reach {reachRaw * 100f:F1} cm, radius {radius * 100f:F1} cm " +
                   $"({(res.UsedWeights ? "skin weights" : "spatial cone")}, " +
                   $"{axial.Count}/{considered} verts)";

        res.Detail = parts.Count > 0 ? string.Join("  |  ", parts) : string.Empty;

        Svc.Log.Information($"[BoneCensor] Fit '{rule.Name}' on {rule.BoneA}: {res.Note}");
        if (res.Detail.Length > 0) Svc.Log.Information($"[BoneCensor]   from {res.Detail}");
        Svc.Log.Information($"[BoneCensor]   local offset ({local.X:F3}, {local.Y:F3}, {local.Z:F3}), " +
                            $"scaleA {scaleA:F2}, radScale {radScale:F2}, " +
                            $"nearest {Min(axial) * 100f:F1} cm, furthest {Max(axial) * 100f:F1} cm");

        return res;
    }

    private static IEnumerable<string> FirstFew(string like)
    {
        var n = 0;
        var stem = like.Length >= 4 ? like[..4] : like;

        foreach (var b in KnownBones())
        {
            if (!b.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
            yield return b;
            if (++n >= 6) yield break;
        }
    }

    private static float Percentile(List<float> values, float p)
    {
        values.Sort();
        var i = (int)MathF.Round(p * (values.Count - 1));
        return values[Math.Clamp(i, 0, values.Count - 1)];
    }

    private static float Min(List<float> v) { var m = float.MaxValue; foreach (var x in v) m = MathF.Min(m, x); return m; }
    private static float Max(List<float> v) { var m = float.MinValue; foreach (var x in v) m = MathF.Max(m, x); return m; }

    // =====================================================================

    /// Every model currently drawn on this character. Clothing counts: the
    /// visible silhouette is what we want to cover, and garments are skinned
    /// to the same body bones.
    private static List<(string Path, MdlGeometry Geo)> GeometryFor(ICharacter chr)
    {
        var result = new List<(string, MdlGeometry)>(8);

        var go = (CSGameObject*)chr.Address;
        if (go == null) return result;

        var draw = go->DrawObject;
        if (draw == null)
        {
            Svc.Log.Warning("[BoneCensor] Fit: character has no draw object.");
            return result;
        }

        if (draw->Object.GetObjectType() != ObjectType.CharacterBase)
        {
            Svc.Log.Warning("[BoneCensor] Fit: draw object is not a CharacterBase.");
            return result;
        }

        var cb = (CharacterBase*)draw;
        var failed = 0;

        for (var i = 0; i < cb->SlotCount; i++)
        {
            // Older FFXIVClientStructs: cb->ModelsSpan[i].Value
            var model = cb->Models[i];
            if (model == null) continue;

            var handle = model->ModelResourceHandle;
            if (handle == null) continue;

            var path = handle->ResourceHandle.FileName.ToString();
            if (string.IsNullOrWhiteSpace(path)) continue;

            var geo = Load(path);
            if (geo != null) result.Add((path, geo));
            else failed++;
        }

        if (result.Count == 0)
            Svc.Log.Warning($"[BoneCensor] Fit: none of {cb->SlotCount} model slots " +
                            $"yielded geometry ({failed} parse failures).");
        else if (failed > 0)
            Svc.Log.Information($"[BoneCensor] Fit: {result.Count} models loaded, {failed} failed.");

        return result;
    }

    private static MdlGeometry? Load(string path)
    {
        if (cache.TryGetValue(path, out var hit)) return hit;

        var sw = Stopwatch.StartNew();

        if (!MdlGeometry.TryLoad(path, out var geo))
        {
            cache[path] = null;
            Svc.Log.Warning($"[BoneCensor] Model load failed: {path} - {geo.Diagnostic}");
            return null;
        }

        cache[path] = geo;
        Svc.Log.Information($"[BoneCensor] Loaded {path} in {sw.ElapsedMilliseconds} ms - {geo.Diagnostic}");
        return geo;
    }
}
