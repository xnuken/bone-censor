using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// What is actually under a region, judged from the equipped models.
public enum Exposure
{
    /// Not enough information. Always treated as exposed.
    Unknown,
    /// Visible skin-shaded geometry inside the region.
    Exposed,
    /// Only visible, opaque cloth inside the region, and every model decoded.
    Clothed,
}

/// The skin under one region of one character, as a handful of points pinned
/// to bones in the bind pose. Posed with the live skeleton every frame, they
/// trace where that skin is on screen from any angle.
internal sealed class RegionCover
{
    public string[] Bones = Array.Empty<string>();
    public Vector3[] Local = Array.Empty<Vector3>();
    public Exposure Exposure;
    public SurfaceProbe.Tally Rays;
    public string Note = string.Empty;
}

/// Per character: which models they wear, decoded once per outfit, and a
/// RegionCover per rule rebuilt in the background whenever the rule's region
/// moves. Everything that touches game memory runs on the framework thread;
/// file parsing and vertex scans run on workers.
internal sealed unsafe class MeshCover
{
    private readonly Configuration cfg;

    // Human equipment slots that can cover the torso and hips: top, arms,
    // legs, feet. If one of these fails to decode, "clothed" can't be trusted.
    private static readonly HashSet<int> BodySlots = new() { 1, 2, 3, 4 };

    private static readonly Vector3[] Axes = { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };

    public MeshCover(Configuration cfg) => this.cfg = cfg;

    private sealed class ModelInfo
    {
        public int Slot;
        public string Path = string.Empty;
        public string?[] Shaders = Array.Empty<string?>();
        public uint EnabledAttributes;
    }

    private sealed class Loaded
    {
        public List<(ModelInfo Info, MdlGeometry Geo)> Models = new();
        public bool BodySlotFailed;
    }

    private sealed class RegionState
    {
        public long Shape;
        public long BuildingShape;
        public Task<RegionCover>? Build;
        public RegionCover? Cover;
    }

    private sealed class ActorState
    {
        public ulong Signature;
        public Dictionary<string, BoneXf> Bind = new(StringComparer.Ordinal);
        public Task<Loaded>? Load;
        public Loaded? Models;
        public readonly Dictionary<Guid, RegionState> Regions = new();
        public int LastFrame;
    }

    private readonly Dictionary<ulong, ActorState> actors = new();
    private int frame;

    // ================= lifecycle =================

    public void BeginFrame()
    {
        if (++frame % 600 != 0) return;

        var stale = new List<ulong>();
        foreach (var (id, a) in actors)
            if (frame - a.LastFrame > 600) stale.Add(id);
        foreach (var id in stale) actors.Remove(id);
    }

    public void ForgetAll() => actors.Clear();

    // ================= per character =================

    /// Once per character per frame. Restarts everything when the outfit,
    /// its visible parts, or its loaded materials change.
    public object? Actor(ICharacter chr)
    {
        var cb = CharacterBaseOf(chr);
        if (cb == null) return null;

        var sig = Signature(cb);
        if (!actors.TryGetValue(chr.GameObjectId, out var a) || a.Signature != sig)
        {
            a = new ActorState { Signature = sig };
            actors[chr.GameObjectId] = a;
        }

        // Also retried here when the skeleton wasn't ready on first sight.
        var due = a.LastFrame == 0 || frame % 30 == 0;
        if (due && a.Bind.Count == 0 && a.Load == null && a.Models == null &&
            SkeletonReader.TryGetBindPose(chr.Address, a.Bind))
        {
            var infos = ModelInfos(cb);
            a.Load = Task.Run(() => LoadModels(infos));
        }

        a.LastFrame = frame;

        if (a.Load is { IsCompleted: true } t)
        {
            a.Models = t.IsCompletedSuccessfully ? t.Result : new Loaded { BodySlotFailed = true };
            if (t.IsFaulted) Svc.Log.Warning(t.Exception!, "[BoneCensor] Mesh cover: model load failed");
            a.Load = null;
        }

        return a;
    }

    /// The cover for one rule. Null until the first build finishes; while a
    /// rebuild runs, the previous cover keeps being returned.
    public RegionCover? Region(object? actor, CensorRule rule, Vector3 centreWorld, float radiusWorld,
                               Vector3 normalWorld, in BoneXf boneA)
    {
        if (actor is not ActorState a || a.Models == null) return null;
        if (!a.Bind.TryGetValue(rule.BoneA, out var bindA)) return null;

        if (!a.Regions.TryGetValue(rule.Id, out var r))
            a.Regions[rule.Id] = r = new RegionState { Shape = long.MinValue };

        if (r.Build is { IsCompleted: true } done)
        {
            if (done.IsCompletedSuccessfully)
            {
                r.Cover = done.Result;
                r.Shape = r.BuildingShape;
            }
            else
            {
                Svc.Log.Warning(done.Exception!, "[BoneCensor] Mesh cover: region build failed");
            }

            r.Build = null;
        }

        // Region centre and radius moved into the bind pose via bone A, so the
        // selection doesn't depend on how the character is standing.
        var local = Vector3.Transform(centreWorld - boneA.Pos, Quaternion.Inverse(boneA.Rot)) / boneA.Scale;
        var centreBind = bindA.Pos + Vector3.Transform(local * bindA.Scale, bindA.Rot);
        var radiusBind = radiusWorld / MathF.Max(boneA.Uniform, 0.05f) * bindA.Uniform;
        var normalBind = Vector3.Transform(Vector3.Transform(normalWorld, Quaternion.Inverse(boneA.Rot)), bindA.Rot);
        if (normalBind.LengthSquared() > 1e-8f) normalBind = Vector3.Normalize(normalBind);

        var tolerance = Math.Max(cfg.ClothedSkinTolerance, 0);
        var shape = HashCode.Combine(Quantise(centreBind), Quantise(normalBind * 0.1f), (int)(radiusBind * 1000f),
                                     (int)(cfg.MeshSelectScale * 100f), tolerance);

        if (shape != r.Shape && r.Build == null)
        {
            var models = a.Models;
            var bind = a.Bind;
            var sel = radiusBind * MathF.Max(cfg.MeshSelectScale, 0.5f);
            r.BuildingShape = shape;
            r.Build = Task.Run(() => Build(models, bind, centreBind, normalBind, radiusBind, sel, tolerance));
        }

        return r.Cover;
    }

    /// Latest covers for the config window, keyed by rule.
    public IEnumerable<(Guid Rule, RegionCover Cover)> Describe(ulong actorId)
    {
        if (!actors.TryGetValue(actorId, out var a)) yield break;
        foreach (var (id, r) in a.Regions)
            if (r.Cover != null) yield return (id, r.Cover);
    }

    public string StatusFor(ulong actorId)
        => !actors.TryGetValue(actorId, out var a) ? "not seen yet"
         : a.Bind.Count == 0 ? "bind pose unreadable"
         : a.Load != null ? "loading models..."
         : a.Models == null ? "no models"
         : $"{a.Models.Models.Count} models" + (a.Models.BodySlotFailed ? ", a body slot failed to decode" : "");

    // ================= projection =================

    /// Poses the cover with the live skeleton and returns the screen circle
    /// enclosing it, padded by `padMetres`. False when nothing projects or the
    /// posed points land far from where the rule says the region is, which
    /// means the bind pose doesn't match this body; the caller then falls back
    /// to the sphere.
    public static bool TryProject(RegionCover c, Dictionary<string, BoneXf> live, Vector3 expect,
                                  float maxDeviation, float padMetres, List<Vector2> scratch,
                                  out Vector2 centre, out float radius)
    {
        centre = default;
        radius = 0f;
        scratch.Clear();

        if (c.Local.Length == 0) return false;

        var sum = Vector3.Zero;
        var n = 0;
        Span<Vector3> world = c.Local.Length <= 64 ? stackalloc Vector3[c.Local.Length] : new Vector3[c.Local.Length];

        for (var i = 0; i < c.Local.Length; i++)
        {
            if (!live.TryGetValue(c.Bones[i], out var b)) continue;
            var w = b.Pos + Vector3.Transform(c.Local[i] * b.Scale, b.Rot);
            world[n++] = w;
            sum += w;
        }

        if (n == 0) return false;

        var mid = sum / n;
        if (Vector3.Distance(mid, expect) > maxDeviation) return false;

        // Any vertex at or behind the camera plane makes the outline unbounded;
        // let the caller fall back to the sphere instead of covering the screen.
        for (var i = 0; i < n; i++)
        {
            if (!Projection.WorldToScreen(world[i], out var s, out _)) { scratch.Clear(); return false; }
            scratch.Add(s);
        }

        EnclosingCircle(scratch, out centre, out radius);

        // Pixel size of the padding at the region's depth.
        if (Projection.WorldToScreen(mid, out var m0, out _))
        {
            var px = 0f;
            foreach (var ax in Axes)
                if (Projection.WorldToScreen(mid + ax * padMetres, out var m1, out _))
                    px = MathF.Max(px, Vector2.Distance(m0, m1));
            radius += px;
        }

        return radius >= 1.5f;
    }

    /// Ritter's bounding circle: within a few percent of minimal, one pass.
    private static void EnclosingCircle(List<Vector2> pts, out Vector2 c, out float r)
    {
        var a = pts[0];
        var b = Farthest(pts, a);
        var d = Farthest(pts, b);

        c = (b + d) * 0.5f;
        r = Vector2.Distance(b, d) * 0.5f;

        foreach (var p in pts)
        {
            var dist = Vector2.Distance(c, p);
            if (dist <= r) continue;

            var nr = (r + dist) * 0.5f;
            c += (p - c) * ((nr - r) / dist);
            r = nr;
        }
    }

    private static Vector2 Farthest(List<Vector2> pts, Vector2 from)
    {
        var best = from;
        var bestD = -1f;
        foreach (var p in pts)
        {
            var dd = Vector2.DistanceSquared(p, from);
            if (dd > bestD) { bestD = dd; best = p; }
        }

        return best;
    }

    // ================= building (worker thread) =================

    private enum Kind { Skin, Cloth, Ignore, Unknown }

    /// skin.shpk is the game's skin shader and what body mods use. Hair,
    /// eyes, glass and stockings don't count as covering: glass and stockings
    /// are see-through.
    private static Kind Classify(ModelInfo info, ushort material)
    {
        if (material >= info.Shaders.Length) return Kind.Unknown;

        var shpk = info.Shaders[material];
        if (string.IsNullOrEmpty(shpk)) return Kind.Unknown;

        return shpk switch
        {
            "skin.shpk"                                          => Kind.Skin,
            "hair.shpk" or "iris.shpk"                           => Kind.Ignore,
            "characterglass.shpk" or "characterstockings.shpk"
                or "charactertransparency.shpk"
                or "charactertattoo.shpk" or "characterocclusion.shpk" => Kind.Ignore,
            _ when shpk.StartsWith("character", StringComparison.Ordinal) => Kind.Cloth,
            _                                                    => Kind.Unknown,
        };
    }

    private static bool Visible(long mask, uint enabled)
        => mask >= 0 && ((uint)mask & ~enabled) == 0;

    private static SurfaceProbe.Kind ProbeKind(Kind k)
        => k switch { Kind.Skin => SurfaceProbe.Kind.Skin, Kind.Cloth => SurfaceProbe.Kind.Cloth, _ => SurfaceProbe.Kind.Unknown };

    private static RegionCover Build(Loaded loaded, Dictionary<string, BoneXf> bind, Vector3 centre, Vector3 normal,
                                     float radius, float sel, int skinTolerance)
    {
        var cover = new RegionCover();
        var sel2 = sel * sel;
        var visibilityKnown = true;
        var decoded = 0;

        var skinPos = new List<Vector3>(512);
        var skinBone = new List<string>(512);

        // ---- what is on the surface: rays against visible triangles -------
        var tris = new List<SurfaceProbe.Tri>(2048);
        var reach = sel + 0.15f;
        var reach2 = reach * reach;

        foreach (var (info, geo) in loaded.Models)
        {
            if (!geo.HasVertices) continue;
            if (geo.Triangles.Length == 0) { visibilityKnown = false; continue; }

            for (var t = 0; t < geo.TriangleMaterial.Length; t++)
            {
                if ((geo.TriangleAttributes[t] & ~info.EnabledAttributes) != 0) continue;   // part hidden

                var kind = Classify(info, geo.TriangleMaterial[t]);
                if (kind == Kind.Ignore) continue;                                         // see-through

                var pa = geo.Positions[geo.Triangles[t * 3]];
                var pb = geo.Positions[geo.Triangles[t * 3 + 1]];
                var pc = geo.Positions[geo.Triangles[t * 3 + 2]];
                if (Vector3.DistanceSquared(pa, centre) > reach2 &&
                    Vector3.DistanceSquared(pb, centre) > reach2 &&
                    Vector3.DistanceSquared(pc, centre) > reach2) continue;

                tris.Add(new SurfaceProbe.Tri(pa, pb, pc, ProbeKind(kind)));
            }
        }

        cover.Rays = SurfaceProbe.Cast(tris, centre, normal, radius);

        foreach (var (info, geo) in loaded.Models)
        {
            if (!geo.HasVertices) continue;
            decoded++;

            var attrs = geo.VertexAttributes;
            if (attrs == null) visibilityKnown = false;

            foreach (var range in geo.Meshes)
            {
                var kind = Classify(info, range.Material);
                if (kind == Kind.Ignore) continue;

                var end = range.Start + range.Count;
                for (var v = range.Start; v < end; v++)
                {
                    var p = geo.Positions[v];
                    if (Vector3.DistanceSquared(p, centre) > sel2) continue;
                    if (attrs != null && !Visible(attrs[v], info.EnabledAttributes)) continue;

                    if (kind != Kind.Skin) continue;

                    var db = geo.DominantBone[v];
                    if (db < 0) continue;
                    skinPos.Add(p);
                    skinBone.Add(geo.BoneNames[db]);
                }
            }
        }

        // Clothed only when there is no doubt at all; anything else censors.
        // Clothed only when there is no doubt: every body piece decoded with
        // known visibility, nothing unclassified was hit, at least 80% of the
        // rays met opaque cloth, and skin was hit no more than the tolerance.
        // Bare skin right at a hem catches a grazing ray or two, which is what
        // the tolerance absorbs. Everything else censors.
        var r = cover.Rays;
        var clothed = !loaded.BodySlotFailed && visibilityKnown && decoded > 0 && r.Unknown == 0 &&
                      r.Cloth * 5 >= r.Total * 4 && r.Skin <= skinTolerance;

        cover.Exposure = clothed ? Exposure.Clothed
                       : r.Skin > 0 || skinPos.Count > 0 ? Exposure.Exposed
                       : Exposure.Unknown;

        PickSupportPoints(skinPos, skinBone, bind, cover);

        cover.Note = $"{cover.Exposure.ToString().ToLowerInvariant()}: rays skin {r.Skin}, cloth {r.Cloth}, " +
                     $"other {r.Unknown}, miss {r.Miss} of {r.Total}" +
                     (visibilityKnown ? string.Empty : ", visibility unknown") +
                     (loaded.BodySlotFailed ? ", body slot undecoded" : string.Empty) +
                     $" - {cover.Local.Length} cover points";
        return cover;
    }

    /// The projection of a point set is bounded by its extreme points, so keep
    /// the furthest vertex along each of 26 directions instead of hundreds.
    private static void PickSupportPoints(List<Vector3> pos, List<string> bone,
                                          Dictionary<string, BoneXf> bind, RegionCover cover)
    {
        if (pos.Count == 0) return;

        var mid = Vector3.Zero;
        foreach (var p in pos) mid += p;
        mid /= pos.Count;

        var chosen = new HashSet<int>();
        for (var x = -1; x <= 1; x++)
        for (var y = -1; y <= 1; y++)
        for (var z = -1; z <= 1; z++)
        {
            if (x == 0 && y == 0 && z == 0) continue;
            var dir = Vector3.Normalize(new Vector3(x, y, z));

            var best = -1;
            var bestD = float.MinValue;
            for (var i = 0; i < pos.Count; i++)
            {
                var d = Vector3.Dot(pos[i] - mid, dir);
                if (d > bestD) { bestD = d; best = i; }
            }

            chosen.Add(best);
        }

        var bones = new List<string>(chosen.Count);
        var locals = new List<Vector3>(chosen.Count);

        foreach (var i in chosen)
        {
            if (!bind.TryGetValue(bone[i], out var b)) continue;
            bones.Add(bone[i]);
            locals.Add(Vector3.Transform(pos[i] - b.Pos, Quaternion.Inverse(b.Rot)) / b.Scale);
        }

        cover.Bones = bones.ToArray();
        cover.Local = locals.ToArray();
    }

    private static Loaded LoadModels(List<ModelInfo> infos)
    {
        var result = new Loaded();
        foreach (var info in infos)
        {
            var geo = MeshExtents.LoadCached(info.Path);
            if (geo != null && geo.HasVertices) result.Models.Add((info, geo));
            else if (BodySlots.Contains(info.Slot)) result.BodySlotFailed = true;
        }

        return result;
    }

    // ================= game memory (framework thread) =================

    private static CharacterBase* CharacterBaseOf(ICharacter chr)
    {
        var go = (CSGameObject*)chr.Address;
        if (go == null || go->DrawObject == null) return null;
        if (go->DrawObject->Object.GetObjectType() != ObjectType.CharacterBase) return null;
        return (CharacterBase*)go->DrawObject;
    }

    /// Cheap per-frame fingerprint: model pointers, their visible-part masks,
    /// and how many materials have finished loading.
    private static ulong Signature(CharacterBase* cb)
    {
        var h = 1469598103934665603UL;
        for (var i = 0; i < cb->SlotCount; i++)
        {
            var m = cb->Models[i];
            h = (h ^ (ulong)(nint)m) * 1099511628211UL;
            if (m == null) continue;

            h = (h ^ m->EnabledAttributeIndexMask) * 1099511628211UL;

            var loaded = 0UL;
            for (var k = 0; k < m->MaterialCount; k++)
                if (ShaderReady(m->Materials[k])) loaded++;
            h = (h ^ loaded) * 1099511628211UL;
        }

        return h;
    }

    /// ShpkName reads through Strings, which is only set once the material
    /// file has loaded.
    private static bool ShaderReady(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Material* mat)
        => mat != null && mat->MaterialResourceHandle != null && mat->MaterialResourceHandle->Strings != null;

    private static List<ModelInfo> ModelInfos(CharacterBase* cb)
    {
        var list = new List<ModelInfo>(cb->SlotCount);
        for (var i = 0; i < cb->SlotCount; i++)
        {
            // Head and accessories can't sit over the torso or hips; skipping
            // them keeps the shared model cache small in crowds.
            if (!BodySlots.Contains(i)) continue;

            var m = cb->Models[i];
            if (m == null || m->ModelResourceHandle == null) continue;

            var path = m->ModelResourceHandle->ResourceHandle.FileName.ToString();
            if (string.IsNullOrWhiteSpace(path)) continue;

            var shaders = new string?[Math.Max(m->MaterialCount, 0)];
            for (var k = 0; k < shaders.Length; k++)
            {
                var mat = m->Materials[k];
                if (!ShaderReady(mat)) continue;
                shaders[k] = mat->MaterialResourceHandle->ShpkName.ToString();
            }

            list.Add(new ModelInfo
            {
                Slot = i,
                Path = path,
                Shaders = shaders,
                EnabledAttributes = m->EnabledAttributeIndexMask,
            });
        }

        return list;
    }

    private static int Quantise(Vector3 v)
        => HashCode.Combine((int)MathF.Round(v.X * 1000f), (int)MathF.Round(v.Y * 1000f),
                            (int)MathF.Round(v.Z * 1000f));
}
