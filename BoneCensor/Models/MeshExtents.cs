using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// Works out how far the character's surface sits from a bone, then returns a
/// bone-local offset and radius ready to drop into a rule.
///
/// Primary source is the per-bone AABB the game ships inside every .mdl. It is
/// already parsed by the time the file loads, needs no vertex buffers, and
/// survives the Lumina failures that killed the previous two attempts. Vertex
/// sampling is used only when it decoded cleanly and the user asks for it.
internal static unsafe class MeshExtents
{
    // Fits load models on a worker thread while the UI reads these, so every
    // access goes through the lock.
    private static readonly Dictionary<string, MdlGeometry?> cache = new(StringComparer.Ordinal);
    private static readonly object cacheLock = new();
    private const int MaxCached = 256;

    public struct FitResult
    {
        public bool Ok;
        public Vector3 LocalOffset;
        public float Radius;
        public string Source;
        public string Note;
        public string Detail;

        /// Failed only because the character hasn't finished loading; worth
        /// measuring again later. Other failures come out the same every time.
        public bool Loading;
    }

    public static int CacheCount { get { lock (cacheLock) return cache.Count; } }

    public static void ClearCache()
    {
        lock (cacheLock) cache.Clear();
        Svc.Log.Information("[BoneCensor] Model geometry cache cleared.");
    }

    public static List<(string Path, string Status)> CacheEntries()
    {
        lock (cacheLock)
        {
            var list = new List<(string, string)>(cache.Count);
            foreach (var (k, v) in cache) list.Add((k, v?.Diagnostic ?? "FAILED"));
            return list;
        }
    }

    public static SortedSet<string> KnownBones()
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        lock (cacheLock)
        {
            foreach (var g in cache.Values)
            {
                if (g == null) continue;
                foreach (var b in g.BoneBoxes.Keys) seen.Add(b);
                foreach (var b in g.ByBone.Keys) seen.Add(b);
            }
        }

        return seen;
    }

    // =====================================================================

    /// Reads everything that lives in game memory right now, on the calling
    /// (framework) thread, then parses models and measures on a worker so the
    /// first fit doesn't stall a frame. Model space here is the draw object's
    /// own space: unrotated and unscaled, the space the .mdl data is in.
    /// `log` off keeps the automatic fits of every character out of the log.
    public static Task<FitResult> FitAsync(ICharacter chr, CensorRule rule, Configuration cfg, bool log = true)
    {
        var res = new FitResult { Note = string.Empty, Detail = string.Empty, Source = "none" };

        var bones = new Dictionary<string, BoneXf>(256, StringComparer.Ordinal);
        if (!SkeletonReader.TryGetBones(chr.Address, bones, out var drawXf))
        {
            res.Note = "skeleton not readable";
            res.Loading = true;
            return Task.FromResult(res);
        }

        if (!bones.TryGetValue(rule.BoneA, out var bone))
        {
            res.Note = $"bone '{rule.BoneA}' is not on this character";
            return Task.FromResult(res);
        }

        var traits = CharacterTraits.Read(chr);

        // ---- direction, exactly as the renderer resolves it -------------
        var yawFwd = new Vector3(MathF.Sin(chr.Rotation), 0f, MathF.Cos(chr.Rotation));
        var frame = BodyFrame.Build(bones, yawFwd);
        var mirrored = RulePlacement.Mirrors(rule, rule.BoneA);
        var rr = RulePlacement.Resolve(rule, traits, PlayerKey.For(chr));
        var off = RulePlacement.Mirror(rule, rule.BoneA, rr.Offset);

        var dirWorld = RulePlacement.Direction(rr.Space, bone, off, frame);
        if (dirWorld.LengthSquared() < 1e-8f) dirWorld = frame.Valid ? frame.Fwd : yawFwd;

        var dirWorldUnit = Vector3.Normalize(dirWorld);
        // The .mdl data is in the bind pose, so measure from the bone's bind
        // pose too. The live bone has been moved by the animation and scaled
        // by Customize+ and the bust slider; measured from there, the fit
        // lands off the body. A model unit then grows by the live bone's
        // scale over its bind scale, the same as the skinned mesh.
        Vector3 bonePosModel, dirModel;
        float worldPerModel, lateralWorldPerModel;
        var bind = new Dictionary<string, BoneXf>(256, StringComparer.Ordinal);
        if (SkeletonReader.TryGetBindPose(chr.Address, bind) && bind.TryGetValue(rule.BoneA, out var bindA))
        {
            bonePosModel = bindA.Pos;
            dirModel = Vector3.Transform(Vector3.Transform(dirWorldUnit, Quaternion.Inverse(bone.Rot)), bindA.Rot);
            if (dirModel.LengthSquared() < 1e-8f) dirModel = Vector3.UnitZ;
            dirModel = Vector3.Normalize(dirModel);
            worldPerModel = bone.Uniform / MathF.Max(bindA.Uniform, 1e-4f);
            lateralWorldPerModel = bone.Largest / MathF.Max(bindA.Largest, 1e-4f);
        }
        else
        {
            // No bind pose: the live pose is close enough for a standing body.
            bonePosModel = drawXf.WorldToModel(bone.Pos);
            var dirModelRaw = drawXf.WorldDirToModel(dirWorldUnit);
            dirModel = Vector3.Normalize(dirModelRaw);

            // One model-space unit along dirModel is this many metres in the world.
            worldPerModel = 1f / MathF.Max(dirModelRaw.Length(), 1e-4f);
            lateralWorldPerModel = MathF.Max(drawXf.Scale.X, MathF.Max(drawXf.Scale.Y, drawXf.Scale.Z));
        }

        var paths = ModelPaths(chr, log, withHair: false);
        if (paths.Count == 0)
        {
            res.Note = "character has no loaded models";
            res.Loading = true;
            return Task.FromResult(res);
        }

        // Fit always writes a bone-local offset, so divide out the bone-local scale.
        var bustBoost = RulePlacement.BustBoost(rule, traits);
        var scaleA = RulePlacement.OffsetScale(rule, OffsetSpace.BoneLocal, bone, bustBoost);
        var radScale = RulePlacement.RadiusScale(rule, bone, bustBoost);
        var boneRot = bone.Rot;
        var boneName = rule.BoneA;
        var ruleName = rule.Name;

        return Task.Run(() =>
        {
            var geoms = GeometryFor(paths, log);
            if (geoms.Count == 0)
            {
                res.Note = "no model geometry could be read (see /xllog)";
                res.Loading = true;
                return res;
            }

            // ---- measure (model units) ----------------------------------
            float reach = 0f, radius = 0f;
            var weighted = false;

            var wantVerts = cfg.FitSource is FitSource.Vertices or FitSource.Auto;
            var wantBox = cfg.FitSource is FitSource.BoneBox or FitSource.Auto;

            if (wantVerts &&
                TryFitVertices(geoms, boneName, cfg, bonePosModel, dirModel, out reach, out radius, out var vDetail,
                               out weighted))
            {
                res.Source = "vertices";
                res.Detail = vDetail;
            }
            else if (wantBox &&
                     TryFitBox(geoms, boneName, cfg, bonePosModel, dirModel, out reach, out radius, out var bDetail))
            {
                res.Source = "bone box";
                res.Detail = bDetail;
            }
            else
            {
                res.Note = cfg.FitSource == FitSource.Vertices
                    ? "no usable vertices for this bone - switch the fit source to Auto or Bone box"
                    : $"'{boneName}' has no usable box or vertices in any equipped model. " +
                      $"Known bones nearby: {string.Join(", ", FirstFew(boneName))}";
                return res;
            }

            // ---- model units -> metres ----------------------------------
            reach *= worldPerModel;
            radius *= lateralWorldPerModel;

            // Skin weighted to the bone is the body part itself, and a modded
            // chest can reach half a metre. Anything gathered by distance or
            // from a box can be a loose outfit piece that far out, and drawn
            // there the region floats well clear of the body.
            if (reach < 0.003f || reach > (weighted ? 0.6f : 0.35f))
            {
                res.Note = $"measured reach {reach * 100f:F1} cm is out of range - rejected";
                return res;
            }

            // A box around a big bone can measure as half the body; drawn
            // with every character, that's a blur over most of the screen.
            if (radius is < 0.005f or > 0.4f)
            {
                res.Note = $"measured radius {radius * 100f:F1} cm is out of range - rejected";
                return res;
            }

            radius *= MathF.Max(cfg.FitPadding, 1f);
            var reachRaw = reach;

            // ---- divide out what the renderer multiplies back in --------
            if (scaleA > 0.01f) reach /= scaleA;
            if (radScale > 0.01f) radius /= radScale;

            var local = Vector3.Transform(dirWorldUnit * reach, Quaternion.Inverse(boneRot));
            if (mirrored) local.X = -local.X;   // the renderer flips X again

            res.Ok = true;
            res.LocalOffset = local;
            res.Radius = radius;
            res.Note = $"reach {reachRaw * 100f:F1} cm, radius {radius * radScale * 100f:F1} cm " +
                       $"(from {res.Source})";

            if (!log) return res;
            Svc.Log.Information($"[BoneCensor] Fit '{ruleName}' on {boneName}: {res.Note}");
            Svc.Log.Information($"[BoneCensor]   {res.Detail}");
            Svc.Log.Information($"[BoneCensor]   local offset ({local.X:F3}, {local.Y:F3}, {local.Z:F3}), " +
                                $"scaleA {scaleA:F2}, radScale {radScale:F2}");

            return res;
        });
    }

    // ---- bone box ---------------------------------------------------------

    /// The box is an AABB, so the distance from the bone to its far face along
    /// a unit direction is the box support function:
    ///   dot(centre - bone, dir) + |h.x*dir.x| + |h.y*dir.y| + |h.z*dir.z|
    private static bool TryFitBox(List<(string Path, MdlGeometry Geo)> geoms, string boneName,
                                  Configuration cfg, Vector3 bonePos, Vector3 dir,
                                  out float reach, out float radius, out string detail)
    {
        reach = 0f;
        radius = 0f;
        detail = string.Empty;

        var best = float.MinValue;
        var bestFrom = string.Empty;
        var bestSpace = string.Empty;

        foreach (var (path, g) in geoms)
        {
            if (!g.BoneBoxes.TryGetValue(boneName, out var box)) continue;
            if (box.Degenerate) continue;

            var half = box.Half;
            var centre = box.Centre;

            // The boxes could be stored in model space or bone-local space and
            // the format docs do not say which, so decide per model and say so
            // in the log. The two cases are far apart: a chest bone sits over a
            // metre from the model origin.
            var dModel = Vector3.Distance(centre, bonePos);
            var dLocal = centre.Length();

            string space;
            Vector3 centreModel;

            if (dModel <= 0.6f) { space = "model"; centreModel = centre; }
            else if (dLocal <= 0.6f) { space = "bone-local"; centreModel = bonePos + centre; }
            else continue;                            // neither reading is sane

            var support = Vector3.Dot(centreModel - bonePos, dir)
                        + MathF.Abs(half.X * dir.X)
                        + MathF.Abs(half.Y * dir.Y)
                        + MathF.Abs(half.Z * dir.Z);

            support *= Math.Clamp(cfg.FitBoxShrink, 0.2f, 1f);
            if (support <= best) continue;

            best = support;

            // Extent perpendicular to the measurement direction.
            radius = MathF.Sqrt(half.X * half.X * (1f - dir.X * dir.X) +
                                half.Y * half.Y * (1f - dir.Y * dir.Y) +
                                half.Z * half.Z * (1f - dir.Z * dir.Z))
                     * Math.Clamp(cfg.FitBoxShrink, 0.2f, 1f);

            bestFrom = Path.GetFileName(path);
            bestSpace = space;

            detail = $"box from {bestFrom} ({bestSpace} space), " +
                     $"half extents ({half.X:F3}, {half.Y:F3}, {half.Z:F3})";
        }

        if (best <= float.MinValue) return false;

        reach = best;
        if (radius < reach * 0.15f) radius = reach * 0.35f;
        return reach > 0f;
    }

    // ---- vertices ---------------------------------------------------------

    private static bool TryFitVertices(List<(string Path, MdlGeometry Geo)> geoms, string boneName,
                                       Configuration cfg, Vector3 bonePos, Vector3 dir,
                                       out float reach, out float radius, out string detail,
                                       out bool weighted)
    {
        reach = 0f;
        radius = 0f;
        detail = string.Empty;
        weighted = false;

        var cosLimit = MathF.Cos(Math.Clamp(cfg.FitConeDegrees, 5f, 89f) * MathF.PI / 180f);
        var gatherSq = MathF.Max(cfg.FitGatherRadius, 0.02f) * MathF.Max(cfg.FitGatherRadius, 0.02f);
        var threshold = Math.Clamp(cfg.FitWeightThreshold, 0.01f, 1f);

        var axial = new List<float>(8192);
        var lateral = new List<float>(8192);
        var parts = new List<string>();

        void Accumulate(Vector3 v, bool limitRadius)
        {
            var d = v - bonePos;
            var lenSq = d.LengthSquared();
            if (lenSq < 1e-8f || lenSq > 1f) return;
            if (limitRadius && lenSq > gatherSq) return;

            var a = Vector3.Dot(d, dir);
            if (a / MathF.Sqrt(lenSq) < cosLimit) return;

            axial.Add(a);
            lateral.Add((d - dir * a).Length());
        }

        if (cfg.FitUseWeights)
        {
            foreach (var (path, g) in geoms)
            {
                if (!g.HasVertices) continue;

                var before = axial.Count;
                foreach (var name in SkinnedAs(boneName))
                {
                    if (!g.ByBone.TryGetValue(name, out var byBone)) continue;
                    foreach (var wv in byBone)
                    {
                        if (wv.Weight < threshold) continue;
                        Accumulate(g.Positions[wv.Index], false);
                    }
                }

                if (axial.Count > before) parts.Add($"{Path.GetFileName(path)} {axial.Count - before}w");
            }
        }

        if (axial.Count < Math.Max(cfg.FitMinSamples, 4) && cfg.FitSpatialFallback)
        {
            axial.Clear();
            lateral.Clear();
            parts.Clear();

            foreach (var (path, g) in geoms)
            {
                if (!g.HasVertices) continue;

                var before = axial.Count;
                foreach (var v in g.Positions) Accumulate(v, true);
                if (axial.Count > before) parts.Add($"{Path.GetFileName(path)} {axial.Count - before}s");
            }
        }

        if (axial.Count < Math.Max(cfg.FitMinSamples, 4)) return false;
        weighted = parts.TrueForAll(x => x.EndsWith('w'));

        var pct = Math.Clamp(cfg.FitPercentile, 0.5f, 1f);
        reach = Percentile(axial, pct);
        radius = Percentile(lateral, pct);
        if (radius < reach * 0.15f) radius = reach * 0.35f;

        detail = $"{axial.Count} vertices from {string.Join(", ", parts)}";
        return reach > 0f;
    }

    /// The bone and the ones body mods skin the same part to instead. IVCS
    /// bodies (Bibo+, Rue+ and the like) weight the breasts to iv_c_mune_*
    /// and leave j_mune_* with no skin at all. Their vertices are in model
    /// space like any other, so they measure from the vanilla bone as is.
    private static IEnumerable<string> SkinnedAs(string bone)
    {
        yield return bone;
        if (bone.StartsWith("j_mune_", StringComparison.Ordinal))
            yield return "iv_c_mune_" + bone["j_mune_".Length..];
    }

    private static float Percentile(List<float> values, float p)
    {
        values.Sort();
        var i = (int)MathF.Round(p * (values.Count - 1));
        return values[Math.Clamp(i, 0, values.Count - 1)];
    }

    private static IEnumerable<string> FirstFew(string like)
    {
        var stem = like.Length >= 4 ? like[..4] : like;
        var n = 0;

        foreach (var b in KnownBones())
        {
            if (!b.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
            yield return b;
            if (++n >= 6) yield break;
        }
    }

    // =====================================================================

    /// Framework thread only: walks the live draw object.
    /// Human model slot holding the hair (Penumbra's HumanSlot order).
    private const int HairSlot = 10;

    /// The models a character has loaded right now. Their paths change when
    /// the outfit does, so they also tell AutoFit when to measure again.
    /// `withHair` off leaves the hair out: hanging in front of a chest it
    /// would be measured as the body's surface and push the region out.
    /// Synced players' files have hashed names, so it goes by slot too.
    internal static List<string> ModelPaths(ICharacter chr, bool log = true, bool withHair = true)
    {
        var result = new List<string>(8);

        var go = (CSGameObject*)chr.Address;
        if (go == null) return result;

        var draw = go->DrawObject;
        if (draw == null)
        {
            if (log) Svc.Log.Warning("[BoneCensor] Fit: character has no draw object.");
            return result;
        }

        if (draw->Object.GetObjectType() != ObjectType.CharacterBase)
        {
            if (log) Svc.Log.Warning("[BoneCensor] Fit: draw object is not a CharacterBase.");
            return result;
        }

        var cb = (CharacterBase*)draw;
        var human = cb->GetModelType() == CharacterBase.ModelType.Human;

        for (var i = 0; i < cb->SlotCount; i++)
        {
            if (!withHair && human && i == HairSlot) continue;

            // Older FFXIVClientStructs: cb->ModelsSpan[i].Value
            var model = cb->Models[i];
            if (model == null) continue;

            var handle = model->ModelResourceHandle;
            if (handle == null) continue;

            var path = handle->ResourceHandle.FileName.ToString();
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (!withHair && path.EndsWith("_hir.mdl", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(path);
        }

        return result;
    }

    private static List<(string Path, MdlGeometry Geo)> GeometryFor(List<string> paths, bool log)
    {
        var result = new List<(string, MdlGeometry)>(paths.Count);
        var failed = 0;

        foreach (var path in paths)
        {
            var geo = Load(path);
            if (geo != null) result.Add((path, geo));
            else failed++;
        }

        if (log) Svc.Log.Information($"[BoneCensor] Fit: {result.Count} models usable, {failed} failed.");
        return result;
    }

    /// Thread-safe; shared with MeshCover.
    public static MdlGeometry? LoadCached(string path) => Load(path);

    private static MdlGeometry? Load(string path)
    {
        lock (cacheLock)
            if (cache.TryGetValue(path, out var hit)) return hit;

        var sw = Stopwatch.StartNew();
        var ok = MdlGeometry.TryLoad(path, out var geo);

        lock (cacheLock)
        {
            // Every outfit change brings new paths; don't grow forever.
            if (cache.Count >= MaxCached) cache.Clear();
            cache[path] = ok ? geo : null;
        }

        if (!ok)
        {
            Svc.Log.Warning($"[BoneCensor] Model load failed: {path} - {geo.Diagnostic}");
            return null;
        }

        Svc.Log.Information($"[BoneCensor] Loaded {path} in {sw.ElapsedMilliseconds} ms - {geo.Diagnostic}");
        return geo;
    }
}
