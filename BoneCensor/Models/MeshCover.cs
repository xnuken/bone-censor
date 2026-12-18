using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// What is actually under a region, judged from the equipped models.
/// How a surface anchor was found on a body.
internal enum AnchorMatch
{
    /// Exactly the picked texture coordinate.
    Uv,
    /// The nearest texture coordinate, a hair away.
    NearUv,
    /// The UV layout differs; the skin nearest where it was picked.
    Position,
}

/// Parts of a body that are painted back over a region they pass in front
/// of. Others (anyone else's whole body) isn't a part of one model: see
/// CensorRenderer.ShowOthersGpu.
[Flags]
internal enum FrontParts
{
    None = 0,
    /// Upper arms, forearms, hands and fingers.
    Arms = 1,
    /// Thighs, knees, shins, feet and toes.
    Legs = 2,
    /// Head, face, ears and hair.
    Head = 4,
}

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

    /// How much of what's under the region is skin, 0-100; -1 when it can't
    /// be trusted. See SurfaceProbe.SkinPercent.
    public int SkinPercent = -1;

    /// What is drawn near the region other than the parts shown in front
    /// (MeshCover.WantNear), which can be in front of one passing over it.
    /// Null when there's none.
    public PinnedTris? Near;

    // Near on screen this frame, from MeshCover.NearOnScreen; null when it
    // couldn't be known. Framework thread only.
    internal int NearFrame = -1;
    internal ScreenTris? NearScreen;

    /// The skin triangles under the region, for Silhouette layers. Null
    /// when none is there, or none was asked for.
    public PinnedTris? Skin;

    // Skin on screen this frame, from MeshCover.SkinOnScreen. Framework thread only.
    internal int SkinFrame = -1;
    internal readonly ScreenTris SkinScreen = new();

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

        /// How the models were reshaped for the wearer's race, if they were.
        public string Reshaped = string.Empty;

        /// The visible arms, legs and head (by MeshCover.PartIndex), which
        /// can be painted back over a region they pass in front of.
        public readonly PinnedTris?[] Parts = new PinnedTris?[PartCount];

        /// Everything drawn, for whole-body Silhouette layers: built the
        /// first time one asks, since most setups never do.
        public PinnedTris? Body;
        public Task<PinnedTris?>? BodyBuild;
    }

    private sealed class RegionState
    {
        /// What the cover was last built, or is being built, for.
        public bool Asked;
        public Vector3 Centre, Normal;
        public float Radius;
        public int Settings;

        public Task<RegionCover>? Build;
        public RegionCover? Cover;
    }

    // Rebuilding a cover reads every vertex near the region and allocates
    // ~16 MB; it takes ~0.4 s. Keyed on the exact bind-space shape, idle
    // sway rebuilt every region continuously: 1,800 builds and 30 GB in
    // 30 s, on 56 pool threads (2026-12-16). So a cover is rebuilt only once
    // the region has really moved, and only a few at a time.
    //
    // A cover holds the mesh out to MeshSelectScale x the radius, so the
    // region can drift by the margin past 1x before part of it is outside
    // what was selected; it's rebuilt at 90% of that. Regions placed off the
    // body frame drift against their bone as it animates: at 10% of the
    // radius, 0.18 was typical, and 484 of 761 rebuilds were moves.
    private const float RebuildMoveMinShare = 0.10f; // of the radius, at the least
    private const float RebuildMoveMin = 0.005f;     // metres
    private const float RebuildGrow = 0.10f;         // radius change, as a share
    private static readonly float RebuildTurnCos = MathF.Cos(30f * MathF.PI / 180f);
    private static float moveShare = 0.27f;           // set from MeshSelectScale each frame
    private static readonly int MaxBuildsRunning = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
    private static int buildsRunning;

    /// Why covers were rebuilt, as running totals for Tracy: first build,
    /// settings, moved, resized, turned.
    public static readonly long[] RebuildReasons = new long[5];
    public static readonly string[] RebuildReasonPlots =
        ["rebuild: first", "rebuild: settings", "rebuild: moved", "rebuild: resized", "rebuild: turned"];

    /// How far the last rebuild for "moved" went, as a share of the radius.
    public static float LastMoveShare;

    private static bool NeedsRebuild(RegionState r, Vector3 centre, Vector3 normal, float radius, int settings)
    {
        if (!r.Asked) return Count(0);
        if (r.Settings != settings) return Count(1);
        var moved = Vector3.Distance(centre, r.Centre);
        if (moved > MathF.Max(r.Radius * moveShare, RebuildMoveMin))
        {
            LastMoveShare = moved / MathF.Max(r.Radius, 1e-4f);
            return Count(2);
        }

        if (MathF.Abs(radius - r.Radius) > r.Radius * RebuildGrow) return Count(3);
        var turned = normal.LengthSquared() > 1e-8f && r.Normal.LengthSquared() > 1e-8f &&
                     Vector3.Dot(normal, r.Normal) < RebuildTurnCos;
        return turned && Count(4);
    }

    private static bool Count(int reason)
    {
        RebuildReasons[reason]++;
        return true;
    }

    /// A surface anchor resolved on one character: the triangle holding the
    /// anchor's UV, as three bind-pose points pinned to their bones.
    private sealed class AnchorFit
    {
        public string[] Bones = new string[3];
        public Vector3[] Local = new Vector3[3];
        public Vector3 Bary;
        public AnchorMatch Match;
        /// Flips the triangle's winding normal so it points out of the body.
        public float Outward = 1f;
    }

    private sealed class AnchorState
    {
        public int Key;
        public int BuildingKey;
        public Task<AnchorFit?>? Build;
        public AnchorFit? Fit;
        public bool Resolved;
    }

    private sealed class ActorState
    {
        public ulong Signature;
        public Dictionary<string, BoneXf> Bind = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Parents = new(StringComparer.Ordinal);
        public Task<Loaded>? Load;
        public Loaded? Models;
        public readonly Dictionary<Guid, RegionState> Regions = new();
        public readonly Dictionary<Guid, AnchorState> Anchors = new();
        public int LastFrame;

        // Each part on screen, projected once a frame when a region needs
        // it; and where its bones say it can reach, once a frame.
        public readonly PartScreen[] Parts = { new(), new(), new() };

        // The whole body on screen, projected once a frame when a layer needs it.
        public int BodyFrame = -1;
        public readonly ScreenTris BodyScreen = new();
    }

    private sealed class PartScreen
    {
        public int Frame = -1;
        public readonly ScreenTris Screen = new();
        public int ReachFrame = -1;
        public bool ReachKnown;
        public Vector2 ReachMin, ReachMax;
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
            SkeletonReader.TryGetBindPose(chr.Address, a.Bind, a.Parents))
        {
            var infos = ModelInfos(cb);
            var bind = a.Bind;
            var parents = a.Parents;
            var wearer = RaceDeformer.WearerOf(chr);
            a.Load = Jobs.Run(Jobs.Kind.ModelLoad, () => LoadModels(infos, bind, parents, wearer));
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
            a.Regions[rule.Id] = r = new RegionState();

        if (r.Build is { IsCompleted: true } done)
        {
            // A failed build isn't retried until the region moves or a
            // setting changes: retrying every frame was the storm above.
            if (done.IsCompletedSuccessfully)
            {
                r.Cover = done.Result;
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
        var nearParts = WantNear;
        var withSkin = WantSkin;
        var settings = HashCode.Combine((int)(cfg.MeshSelectScale * 100f), tolerance, nearParts, withSkin);
        moveShare = MathF.Max((MathF.Max(cfg.MeshSelectScale, 0.5f) - 1f) * 0.9f, RebuildMoveMinShare);

        if (r.Build == null && Volatile.Read(ref buildsRunning) < MaxBuildsRunning &&
            NeedsRebuild(r, centreBind, normalBind, radiusBind, settings))
        {
            var models = a.Models;
            var bind = a.Bind;
            var sel = radiusBind * MathF.Max(cfg.MeshSelectScale, 0.5f);
            r.Asked = true;
            r.Centre = centreBind;
            r.Normal = normalBind;
            r.Radius = radiusBind;
            r.Settings = settings;
            Interlocked.Increment(ref buildsRunning);
            r.Build = Jobs.Run(Jobs.Kind.CoverBuild, () =>
            {
                try
                {
                    return Build(models, bind, centreBind, normalBind, radiusBind, sel, tolerance, nearParts, withSkin);
                }
                finally
                {
                    Interlocked.Decrement(ref buildsRunning);
                }
            });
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
         : $"{a.Models.Models.Count} models" + (a.Models.BodySlotFailed ? ", a body slot failed to decode" : "") +
           (a.Models.Reshaped.Length > 0 ? $", {a.Models.Reshaped}" : "");

    // ================= surface anchors =================

    /// Where the rule's surface anchor is on this character right now. False
    /// while it resolves, or when this body has no matching spot; the caller
    /// then places the rule from its bone.
    public bool TryAnchor(object? actor, CensorRule rule, IReadOnlyDictionary<string, BoneXf> live,
                          out Vector3 pos, out Vector3 normal)
    {
        pos = normal = default;
        if (rule.Anchor is not { } anchor || actor is not ActorState a || a.Models == null) return false;

        if (!a.Anchors.TryGetValue(rule.Id, out var st))
            a.Anchors[rule.Id] = st = new AnchorState { Key = int.MinValue };

        if (st.Build is { IsCompleted: true } done)
        {
            if (done.IsCompletedSuccessfully)
            {
                st.Fit = done.Result;
                st.Key = st.BuildingKey;
                st.Resolved = true;
            }
            else
            {
                Svc.Log.Warning(done.Exception!, "[BoneCensor] Surface anchor: resolve failed");
            }

            st.Build = null;
        }

        var key = HashCode.Combine(anchor.Uv, anchor.Shader, anchor.Slot, Quantise(anchor.BindHint));
        if (key != st.Key && st.Build == null)
        {
            var models = a.Models;
            var bind = a.Bind;
            var copy = new SurfaceAnchor
            {
                Uv = anchor.Uv, Shader = anchor.Shader, Slot = anchor.Slot, BindHint = anchor.BindHint,
            };
            st.BuildingKey = key;
            st.Build = Jobs.Run(Jobs.Kind.AnchorResolve, () => ResolveAnchor(models, bind, copy));
        }

        // Only a fit for the current anchor counts; a stale one would sit on
        // the old spot.
        if (st.Key != key || st.Fit is not { } fit) return false;

        Span<Vector3> p = stackalloc Vector3[3];
        for (var i = 0; i < 3; i++)
        {
            if (!live.TryGetValue(fit.Bones[i], out var b)) return false;
            p[i] = b.Pos + Vector3.Transform(fit.Local[i] * b.Scale, b.Rot);
        }

        pos = p[0] * fit.Bary.X + p[1] * fit.Bary.Y + p[2] * fit.Bary.Z;
        var n = Vector3.Cross(p[1] - p[0], p[2] - p[0]);
        normal = n.LengthSquared() > 1e-14f ? Vector3.Normalize(n) * fit.Outward : Vector3.Zero;
        return true;
    }

    public string AnchorStatus(ulong actorId, CensorRule rule)
        => rule.Anchor == null ? "no anchor"
         : !actors.TryGetValue(actorId, out var a) ? "character not seen yet"
         : a.Models == null ? "models loading..."
         : !a.Anchors.TryGetValue(rule.Id, out var st) || !st.Resolved ? "resolving..."
         : st.Fit == null ? "not found on this body - using the bone fallback"
         : $"on {string.Join(", ", new HashSet<string>(st.Fit.Bones))}" + st.Fit.Match switch
         {
             AnchorMatch.NearUv   => " (this body's texture layout is slightly different; matched the nearest point)",
             AnchorMatch.Position => " (this body's texture layout is different; matched by position, may be a little off)",
             _                    => string.Empty,
         };

    public readonly record struct PickResult(bool Ok, string Note, SurfaceAnchor? Anchor, string Bone,
                                             Vector3 World, Vector3 Normal);

    /// What's under a screen position on this character, as an anchor. Poses
    /// every visible triangle with the live skeleton (one bone per vertex,
    /// close enough to aim with) and takes the first hit along the ray.
    public PickResult Pick(ICharacter chr, Vector2 screen)
    {
        if (Actor(chr) is not ActorState a) return Fail("character has no draw object");
        if (a.Models == null) return Fail("models still loading - try again in a moment");
        if (!Projection.TryScreenRay(screen, out var origin, out var dir)) return Fail("camera not readable");

        var live = new Dictionary<string, BoneXf>(256, StringComparer.Ordinal);
        if (!SkeletonReader.TryGetBones(chr.Address, live)) return Fail("skeleton not readable");

        var bestT = float.MaxValue;
        (ModelInfo Info, MdlGeometry Geo, Vector3[] Posed, int Tri, float U, float V)? best = null;

        foreach (var (info, geo) in a.Models.Models)
        {
            if (geo.Triangles.Length == 0) continue;
            var posed = PoseVertices(geo, a.Bind, live);

            for (var t = 0; t < geo.TriangleMaterial.Length; t++)
            {
                if ((geo.TriangleAttributes[t] & ~info.EnabledAttributes) != 0) continue;   // part hidden

                var p0 = posed[geo.Triangles[t * 3]];
                var p1 = posed[geo.Triangles[t * 3 + 1]];
                var p2 = posed[geo.Triangles[t * 3 + 2]];
                if (float.IsNaN(p0.X) || float.IsNaN(p1.X) || float.IsNaN(p2.X)) continue;

                if (Intersect(origin, dir, p0, p1, p2, out var hitT, out var u, out var v) && hitT < bestT)
                {
                    bestT = hitT;
                    best = (info, geo, posed, t, u, v);
                }
            }
        }

        if (best is not { } hit) return Fail("nothing on this character under the cursor");

        var g = hit.Geo;
        var i0 = g.Triangles[hit.Tri * 3];
        var i1 = g.Triangles[hit.Tri * 3 + 1];
        var i2 = g.Triangles[hit.Tri * 3 + 2];
        var bary = new Vector3(1f - hit.U - hit.V, hit.U, hit.V);

        if (i2 >= g.Uvs.Length || float.IsNaN(g.Uvs[i0].X) || float.IsNaN(g.Uvs[i1].X) || float.IsNaN(g.Uvs[i2].X))
            return Fail("that part of the model has no texture coordinates");

        var mat = g.TriangleMaterial[hit.Tri];
        var shader = mat < hit.Info.Shaders.Length ? hit.Info.Shaders[mat] : null;
        if (string.IsNullOrEmpty(shader)) return Fail("material not loaded yet - try again in a moment");

        var world = origin + dir * bestT;
        var n = Vector3.Cross(hit.Posed[i1] - hit.Posed[i0], hit.Posed[i2] - hit.Posed[i0]);
        // The side facing the camera is the side that was clicked.
        n = n.LengthSquared() > 1e-14f ? Vector3.Normalize(n) : -dir;
        if (Vector3.Dot(n, dir) > 0f) n = -n;

        var corner = bary.X >= bary.Y && bary.X >= bary.Z ? i0 : bary.Y >= bary.Z ? i1 : i2;
        var bone = g.DominantBone[corner] >= 0 ? g.BoneNames[g.DominantBone[corner]] : string.Empty;
        if (bone.Length == 0 || !live.ContainsKey(bone)) return Fail("that part of the model isn't skinned to a bone");

        var anchor = new SurfaceAnchor
        {
            Uv = g.Uvs[i0] * bary.X + g.Uvs[i1] * bary.Y + g.Uvs[i2] * bary.Z,
            Shader = shader,
            Slot = hit.Info.Slot,
            BindHint = g.Positions[i0] * bary.X + g.Positions[i1] * bary.Y + g.Positions[i2] * bary.Z,
        };

        return new PickResult(true, $"picked {shader} on slot {hit.Info.Slot}, near {bone}", anchor, bone, world, n);

        static PickResult Fail(string why) => new(false, why, null, string.Empty, default, default);
    }

    /// Bind-pose vertices moved by their dominant bone's live transform. NaN
    /// for vertices with no usable bone.
    private static Vector3[] PoseVertices(MdlGeometry geo, Dictionary<string, BoneXf> bind,
                                          IReadOnlyDictionary<string, BoneXf> live)
    {
        var have = new bool[geo.BoneNames.Length];
        var bx = new BoneXf[geo.BoneNames.Length];
        var lx = new BoneXf[geo.BoneNames.Length];
        for (var i = 0; i < geo.BoneNames.Length; i++)
            have[i] = bind.TryGetValue(geo.BoneNames[i], out bx[i]) && live.TryGetValue(geo.BoneNames[i], out lx[i]);

        var posed = new Vector3[geo.Positions.Length];
        for (var v = 0; v < posed.Length; v++)
        {
            var db = geo.DominantBone[v];
            if (db < 0 || !have[db]) { posed[v] = new Vector3(float.NaN); continue; }

            var b = bx[db];
            var l = lx[db];
            var local = Vector3.Transform(geo.Positions[v] - b.Pos, Quaternion.Inverse(b.Rot)) / b.Scale;
            posed[v] = l.Pos + Vector3.Transform(local * l.Scale, l.Rot);
        }

        return posed;
    }

    /// Möller-Trumbore, both faces.
    private static bool Intersect(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c,
                                  out float t, out float u, out float v)
    {
        t = u = v = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var pv = Vector3.Cross(d, e2);
        var det = Vector3.Dot(e1, pv);
        if (MathF.Abs(det) < 1e-12f) return false;

        var inv = 1f / det;
        var tv = o - a;
        u = Vector3.Dot(tv, pv) * inv;
        if (u is < 0f or > 1f) return false;

        var qv = Vector3.Cross(tv, e1);
        v = Vector3.Dot(d, qv) * inv;
        if (v < 0f || u + v > 1f) return false;

        t = Vector3.Dot(e2, qv) * inv;
        return t > 0f;
    }

    // ================= projection =================

    /// Poses the cover with the live skeleton and returns the screen circle
    /// enclosing it, padded by `padMetres`. False when nothing projects or the
    /// posed points land far from where the rule says the region is, which
    /// means the bind pose doesn't match this body; the caller then falls back
    /// to the sphere.
    public static bool TryProject(RegionCover c, IReadOnlyDictionary<string, BoneXf> live, Vector3 expect,
                                  float maxDeviation, float padMetres, List<Vector2> scratch,
                                  out Vector2 centre, out float radius)
    {
        centre = default;
        radius = 0f;
        scratch.Clear();

        if (c.Local.Length == 0) return false;

        var sum = Vector3.Zero;
        var n = 0;
        var posed = 0;
        Span<Vector3> world = c.Local.Length <= 64 ? stackalloc Vector3[c.Local.Length] : new Vector3[c.Local.Length];

        // Each point on its own: one posed far off (a bone posed oddly, or
        // scaled by Customize+) barely moves the average, but the screen
        // circle has to reach it, and it can stretch over the whole screen,
        // flickering as the point passes behind the camera.
        var maxSq = maxDeviation * maxDeviation;
        for (var i = 0; i < c.Local.Length; i++)
        {
            if (!live.TryGetValue(c.Bones[i], out var b)) continue;
            posed++;
            var w = b.Pos + Vector3.Transform(c.Local[i] * b.Scale, b.Rot);
            if (!(Vector3.DistanceSquared(w, expect) <= maxSq)) continue;    // also drops NaN
            world[n++] = w;
            sum += w;
        }

        // Most of it far from the region: the bind pose doesn't match.
        if (n == 0 || n * 2 < posed) return false;

        var mid = sum / n;

        // Wholly outside the view, beside the lens, the enclosing circle of
        // the projected points can still reach over the whole screen.
        var reach = 0f;
        for (var i = 0; i < n; i++) reach = MathF.Max(reach, Vector3.DistanceSquared(world[i], mid));
        if (!Projection.InView(mid, MathF.Sqrt(reach) + padMetres)) return false;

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

    private static readonly ScreenTris NoTris = new();

    /// How many FrontParts there are, and each one's index in arrays of them.
    public const int PartCount = 3;
    public static readonly FrontParts[] PartFlags = { FrontParts.Arms, FrontParts.Legs, FrontParts.Head };

    /// Whether this character's `part` (an index into PartFlags) can reach
    /// [lo, hi] on screen, from where its bones are; true when that can't
    /// be told. False while their models load, or when they have none.
    public bool PartCanReach(object? actor, IReadOnlyDictionary<string, BoneXf> live, int part, Vector2 lo, Vector2 hi)
    {
        if (actor is not ActorState a || a.Models?.Parts[part] == null) return false;

        var s = a.Parts[part];
        PartReach(s, part, live);
        return !s.ReachKnown ||
               !(s.ReachMax.X < lo.X || s.ReachMin.X > hi.X || s.ReachMax.Y < lo.Y || s.ReachMin.Y > hi.Y);
    }

    /// This character's `part` on screen, posed and projected once a
    /// frame. A part reaching behind the camera just shows less. Empty
    /// while their models load.
    public ScreenTris PartOnScreen(object? actor, IReadOnlyDictionary<string, BoneXf> live, int part)
    {
        if (actor is not ActorState a || a.Models?.Parts[part] is not { } tris) return NoTris;

        var s = a.Parts[part];
        if (s.Frame != frame)
        {
            s.Frame = frame;
            Project(tris, live, s.Screen, unbounded: false);
        }

        return s.Screen;
    }

    /// What's near the region on screen, which an arm has to be in front
    /// of to show, posed and projected once a frame. Null when it can't be
    /// known: the region's cover isn't built yet, none was found (a region
    /// always has its own skin near, so none means the models didn't
    /// decode), or some of it is at or behind the camera plane, where it
    /// could be in front of an arm anywhere.
    public ScreenTris? NearOnScreen(RegionCover? cover, IReadOnlyDictionary<string, BoneXf> live)
    {
        if (cover?.Near is not { } near) return null;
        if (cover.NearFrame == frame) return cover.NearScreen;

        cover.NearFrame = frame;
        cover.NearScreen ??= new ScreenTris();
        if (!Project(near, live, cover.NearScreen, unbounded: true)) return cover.NearScreen = null;
        return cover.NearScreen;
    }

    /// Set by the renderer each frame: some region has a Silhouette layer
    /// shaped to its skin, so covers are built with their skin triangles.
    public bool WantSkin;

    /// Set by the renderer each frame: these parts are found on the CPU,
    /// which needs the triangles near each region (Near) other than them.
    /// None: no Near is built.
    public FrontParts WantNear;

    /// The skin under the region on screen, posed and projected once a
    /// frame. Null when there's none to show: the cover isn't built yet,
    /// or was built without skin.
    public ScreenTris? SkinOnScreen(RegionCover? cover, IReadOnlyDictionary<string, BoneXf> live)
    {
        if (cover?.Skin is not { } skin) return null;
        if (cover.SkinFrame != frame)
        {
            cover.SkinFrame = frame;
            Project(skin, live, cover.SkinScreen, unbounded: false);
        }

        return cover.SkinScreen;
    }

    /// This character's `part` as built, for posing on the GPU. Null while
    /// their models load, or when they have none.
    public PinnedTris? PartMesh(object? actor, int part)
        => actor is ActorState a ? a.Models?.Parts[part] : null;

    /// The character's whole body as built, for posing on the GPU; starts
    /// building it the first time. Null until it's built.
    public PinnedTris? BodyMesh(object? actor)
        => actor is ActorState a && a.Models is { } models ? Body(models, a.Bind) : null;

    /// The character's whole body on screen, posed and projected once a
    /// frame. Null while it's being built, or their models load.
    public ScreenTris? BodyOnScreen(object? actor, IReadOnlyDictionary<string, BoneXf> live)
    {
        if (actor is not ActorState a || a.Models is not { } models) return null;
        if (Body(models, a.Bind) == null) return null;

        if (a.BodyFrame != frame)
        {
            a.BodyFrame = frame;
            Project(models.Body!, live, a.BodyScreen, unbounded: false);
        }

        return a.BodyScreen;
    }

    /// The whole body, built in the background the first time it's asked
    /// for; null until then.
    private static PinnedTris? Body(Loaded models, Dictionary<string, BoneXf> bind)
    {
        if (models.Body == null)
        {
            models.BodyBuild ??= Jobs.Run(Jobs.Kind.ModelLoad, () => BodyTriangles(models, bind));

            if (!models.BodyBuild.IsCompleted) return null;
            if (models.BodyBuild.IsFaulted)
                Svc.Log.Warning(models.BodyBuild.Exception!, "[BoneCensor] Building a body silhouette failed");
            models.Body = models.BodyBuild.IsCompletedSuccessfully ? models.BodyBuild.Result : null;
        }

        return models.Body;
    }

    /// Per part, the bones its meshes hang from, and how far past them
    /// (metres) they reach: sleeves, hands and fingers; feet and toes past
    /// the ankle; long hair, down past the chest, from the head.
    private static readonly string[][] ReachBones =
    {
        new[] { "j_ude_a_l", "j_ude_b_l", "j_te_l", "j_ude_a_r", "j_ude_b_r", "j_te_r" },
        new[] { "j_asi_a_l", "j_asi_c_l", "j_asi_d_l", "j_asi_a_r", "j_asi_c_r", "j_asi_d_r" },
        new[] { "j_kao" },
    };
    private static readonly float[] ReachPast = { 0.25f, 0.3f, 0.9f };

    /// The screen box a part can be in, from its bones, once a frame.
    /// Unknown when a bone is missing or doesn't project.
    private void PartReach(PartScreen p, int part, IReadOnlyDictionary<string, BoneXf> live)
    {
        if (p.ReachFrame == frame) return;
        p.ReachFrame = frame;
        p.ReachKnown = false;

        var past = ReachPast[part];
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var name in ReachBones[part])
        {
            if (!live.TryGetValue(name, out var b) || !Projection.WorldToScreen(b.Pos, out var s, out var z)) return;
            if (z - past * b.Largest < Projection.MinDepth) return;

            var r = 0f;
            foreach (var ax in Axes)
            {
                if (!Projection.WorldToScreen(b.Pos + ax * (past * b.Largest), out var e, out _)) return;
                r = MathF.Max(r, Vector2.Distance(s, e));
            }

            min = Vector2.Min(min, s - new Vector2(r));
            max = Vector2.Max(max, s + new Vector2(r));
        }

        p.ReachKnown = true;
        p.ReachMin = min;
        p.ReachMax = max;
    }

    // Corners on screen, for Project. Framework thread only.
    private float[] cornerX = Array.Empty<float>();
    private float[] cornerY = Array.Empty<float>();
    private float[] cornerDepth = Array.Empty<float>();

    /// The triangles posed and on screen, skipping any with a corner whose
    /// bone is missing. A corner that doesn't project skips its triangle, or
    /// with `unbounded` fails the lot: then false.
    private bool Project(PinnedTris tris, IReadOnlyDictionary<string, BoneXf> live, ScreenTris into, bool unbounded)
    {
        into.Clear();
        if (cornerX.Length < tris.Local.Length)
        {
            cornerX = new float[tris.Local.Length];
            cornerY = new float[tris.Local.Length];
            cornerDepth = new float[tris.Local.Length];
        }

        if (tris.Project(live, cornerX, cornerY, cornerDepth) > 0 && unbounded) return false;

        // Wholly past one edge of the view: can't cover any of it.
        var vMin = Projection.ViewMin;
        var vMax = Projection.ViewMax;
        for (var t = 0; t < tris.Count; t++)
        {
            var ia = tris.Index[t * 3];
            var ib = tris.Index[t * 3 + 1];
            var ic = tris.Index[t * 3 + 2];
            if (cornerDepth[ia] <= 0f || cornerDepth[ib] <= 0f || cornerDepth[ic] <= 0f) continue;
            if (cornerX[ia] < vMin.X && cornerX[ib] < vMin.X && cornerX[ic] < vMin.X ||
                cornerX[ia] > vMax.X && cornerX[ib] > vMax.X && cornerX[ic] > vMax.X ||
                cornerY[ia] < vMin.Y && cornerY[ib] < vMin.Y && cornerY[ic] < vMin.Y ||
                cornerY[ia] > vMax.Y && cornerY[ib] > vMax.Y && cornerY[ic] > vMax.Y) continue;

            into.Add(cornerX[ia], cornerY[ia], cornerX[ib], cornerY[ib], cornerX[ic], cornerY[ic],
                     cornerDepth[ia], cornerDepth[ib], cornerDepth[ic]);
        }

        return true;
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

    internal static bool Visible(long mask, uint enabled)
        => mask >= 0 && ((uint)mask & ~enabled) == 0;

    private static SurfaceProbe.Kind ProbeKind(Kind k)
        => k switch { Kind.Skin => SurfaceProbe.Kind.Skin, Kind.Cloth => SurfaceProbe.Kind.Cloth, _ => SurfaceProbe.Kind.Unknown };

    private static readonly nint ProbeZone = Tracy.Location("build: surface rays");
    private static readonly nint SkinZone = Tracy.Location("build: skin points");
    private static readonly nint NearZone = Tracy.Location("build: near triangles");

    /// `withNear`: also the triangles near the region, which only the arms
    /// pass uses on the CPU (WantNear). Without them the arms pass shows no
    /// arm over this region, which is the safe way round.
    private static RegionCover Build(Loaded loaded, Dictionary<string, BoneXf> bind, Vector3 centre, Vector3 normal,
                                     float radius, float sel, int skinTolerance, FrontParts nearParts, bool withSkin)
    {
        var cover = new RegionCover();
        var sel2 = sel * sel;
        var visibilityKnown = true;
        var decoded = 0;

        var skinPos = new List<Vector3>(512);
        var skinBone = new List<string>(512);

        // ---- what is on the surface: rays against visible triangles -------
        // The build's steps as Tracy zones, one open at a time; the finally
        // ends whichever is open however the build ends. Ending an inactive
        // zone does nothing.
        var zone = Tracy.Begin(ProbeZone);
        try
        {
            var caster = new SurfaceProbe.Caster(centre, normal, radius);
            var reach = sel + 0.15f;
            var reach2 = reach * reach;
            Span<Kind> kinds = stackalloc Kind[64];

            foreach (var (info, geo) in loaded.Models)
            {
                if (!geo.HasVertices) continue;
                if (geo.Triangles.Length == 0) { visibilityKnown = false; continue; }

                // Classified once per material, not per triangle.
                var materials = Math.Min(info.Shaders.Length, kinds.Length);
                for (var m = 0; m < materials; m++) kinds[m] = Classify(info, (ushort)m);

                var pos = geo.Positions;
                var idx = geo.Triangles;
                for (var t = 0; t < geo.TriangleMaterial.Length; t++)
                {
                    if ((geo.TriangleAttributes[t] & ~info.EnabledAttributes) != 0) continue;   // part hidden

                    var mat = geo.TriangleMaterial[t];
                    var kind = mat < materials ? kinds[mat] : Classify(info, mat);
                    if (kind == Kind.Ignore) continue;                                         // see-through

                    var pa = pos[idx[t * 3]];
                    var pb = pos[idx[t * 3 + 1]];
                    var pc = pos[idx[t * 3 + 2]];
                    if (Vector3.DistanceSquared(pa, centre) > reach2 &&
                        Vector3.DistanceSquared(pb, centre) > reach2 &&
                        Vector3.DistanceSquared(pc, centre) > reach2) continue;

                    caster.Add(pa, pb, pc, ProbeKind(kind));
                }
            }

            cover.Rays = caster.Tally();
            Tracy.Value(zone, (ulong)caster.Triangles);
            Tracy.End(zone);
            zone = Tracy.Begin(SkinZone);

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

            // The rays are only trusted when every body piece decoded with known
            // visibility; otherwise the region is neither clothed nor measured,
            // and censors. See SurfaceProbe.Clothed for the rest.
            var r = cover.Rays;
            var trusted = !loaded.BodySlotFailed && visibilityKnown && decoded > 0;
            var clothed = trusted && SurfaceProbe.Clothed(r, skinTolerance);
            cover.SkinPercent = trusted ? SurfaceProbe.SkinPercent(r) : -1;

            cover.Exposure = clothed ? Exposure.Clothed
                           : r.Skin > 0 || skinPos.Count > 0 ? Exposure.Exposed
                           : Exposure.Unknown;

            PickSupportPoints(skinPos, skinBone, bind, cover);
            Tracy.End(zone);
            zone = default;
            if (withSkin) cover.Skin = SkinTriangles(loaded, bind, centre, sel);
            if (nearParts != FrontParts.None)
            {
                zone = Tracy.Begin(NearZone);
                cover.Near = NearTriangles(loaded, bind, centre, sel + NearReach, nearParts);
                Tracy.End(zone);
                zone = default;
            }

            cover.Note = $"{cover.Exposure.ToString().ToLowerInvariant()}" +
                         (cover.SkinPercent >= 0 ? $", {cover.SkinPercent}% skin" : string.Empty) +
                         $": rays skin {r.Skin}, cloth {r.Cloth}, other {r.Unknown}, miss {r.Miss} of {r.Total}" +
                         (visibilityKnown ? string.Empty : ", visibility unknown") +
                         (loaded.BodySlotFailed ? ", body slot undecoded" : string.Empty) +
                         $" - {cover.Local.Length} cover points";
            return cover;
        }
        finally
        {
            Tracy.End(zone);
        }
    }

    /// How far beyond a region's skin (metres) what's drawn still counts as
    /// near it, for whether an arm in front of the region shows. Anything
    /// farther that is in front of the arm is shown with it; that is never
    /// this region's skin.
    private const float NearReach = 0.3f;

    /// Corners of the same bone this close (metres) are merged when
    /// building arms and what's near, which thins out dense bodies.
    private const float Merge = 0.0015f;

    /// Corners of the same bone this close (metres) are merged for whole-body
    /// silhouettes: coarser than the arms', which a silhouette doesn't miss.
    private const float BodyMerge = 0.004f;

    /// How much wider than the region's selection the skin for silhouettes
    /// is picked. Painting cuts it to the region's outline on screen; picked
    /// just to the selection, whole triangles in or out left a jagged,
    /// spiky edge across the skin (in game, 2026-12-17).
    private const float SkinReach = 1.5f;

    /// The visible skin with a corner within `reach` (times SkinReach) of
    /// the region's centre, for a Silhouette layer shaped to it.
    private static PinnedTris? SkinTriangles(Loaded loaded, Dictionary<string, BoneXf> bind, Vector3 centre,
                                             float reach)
    {
        var reach2 = reach * reach * SkinReach * SkinReach;
        var b = new PinnedTris.Builder(bind, Merge, blend: true);

        for (var m = 0; m < loaded.Models.Count; m++)
        {
            var (info, geo) = loaded.Models[m];
            for (var t = 0; t < geo.TriangleMaterial.Length; t++)
            {
                if ((geo.TriangleAttributes[t] & ~info.EnabledAttributes) != 0) continue;   // part hidden
                if (Classify(info, geo.TriangleMaterial[t]) != Kind.Skin) continue;

                if (Vector3.DistanceSquared(geo.Positions[geo.Triangles[t * 3]], centre) > reach2 &&
                    Vector3.DistanceSquared(geo.Positions[geo.Triangles[t * 3 + 1]], centre) > reach2 &&
                    Vector3.DistanceSquared(geo.Positions[geo.Triangles[t * 3 + 2]], centre) > reach2) continue;

                b.Add(m, geo, t);
            }
        }

        return b.Count > 0 ? b.Build() : null;
    }

    /// Everything drawn on the character, hair and see-through parts too:
    /// they're part of its outline. Only the invisible occlusion meshes
    /// are left out.
    private static PinnedTris? BodyTriangles(Loaded loaded, Dictionary<string, BoneXf> bind)
    {
        var b = new PinnedTris.Builder(bind, BodyMerge, blend: true);

        for (var m = 0; m < loaded.Models.Count; m++)
        {
            var (info, geo) = loaded.Models[m];
            for (var t = 0; t < geo.TriangleMaterial.Length; t++)
            {
                if ((geo.TriangleAttributes[t] & ~info.EnabledAttributes) != 0) continue;   // part hidden
                var mat = geo.TriangleMaterial[t];
                if (mat < info.Shaders.Length && info.Shaders[mat] == "characterocclusion.shpk") continue;

                b.Add(m, geo, t);
            }
        }

        return b.Count > 0 ? b.Build() : null;
    }

    /// A part (index into PartFlags) as it's drawn, posed as the game
    /// skins it, so its edge is where the game drew it.
    /// Legs and the head are merged as coarsely as a whole body: hair is
    /// the densest mesh most characters wear, and is posed every frame.
    private static PinnedTris? PartTriangles(Loaded loaded, Dictionary<string, BoneXf> bind, int part)
    {
        var b = new PinnedTris.Builder(bind, part == 0 ? Merge : BodyMerge, blend: true);

        for (var m = 0; m < loaded.Models.Count; m++)
        {
            var (info, geo) = loaded.Models[m];
            for (var t = 0; t < geo.TriangleMaterial.Length; t++)
            {
                if ((geo.TriangleAttributes[t] & ~info.EnabledAttributes) != 0) continue;   // part hidden
                if (InPart(info, geo, t, part)) b.Add(m, geo, t);
            }
        }

        return b.Count > 0 ? b.Build() : null;
    }

    /// Whether triangle `t` is part `part` (index into PartFlags). Skin and
    /// opaque cloth only, and for the head hair and eyes too: one in an
    /// unknown shader could be see-through (see NearTriangles).
    ///
    /// Arms take a triangle with any corner on an arm bone, as they always
    /// have. Legs and the head take only triangles with every corner on
    /// theirs: where a thigh meets the hips, or hair the neck, the seam
    /// stays censored, and so does anything (pubic hair in a hair shader)
    /// that only leans on a leg.
    private static bool InPart(ModelInfo info, MdlGeometry geo, int t, int part)
    {
        var mat = geo.TriangleMaterial[t];
        var solid = Classify(info, mat) is Kind.Skin or Kind.Cloth;
        switch (part)
        {
            case 0:
                return solid && OnArmBone(geo, t);
            case 1:
                return solid && AllOn(geo, t, IsLegBone);
            default:
                var shpk = mat < info.Shaders.Length ? info.Shaders[mat] : null;
                return (solid || shpk is "hair.shpk" or "iris.shpk") && AllOn(geo, t, IsHeadBone);
        }
    }

    /// Whether every corner of triangle `t` moves with a bone `pick` takes.
    private static bool AllOn(MdlGeometry geo, int t, Func<string, bool> pick)
    {
        for (var k = 0; k < 3; k++)
        {
            var db = geo.DominantBone[geo.Triangles[t * 3 + k]];
            if (db < 0 || !pick(geo.BoneNames[db])) return false;
        }

        return true;
    }

    /// Everything drawn with a corner within `reach` of the centre that
    /// isn't an arm: what can be in front of an arm there. Arms in unknown
    /// shaders count, so they can only stop an arm showing. Hair, glass and
    /// the like are left out: what's behind them shows anyway.
    private static PinnedTris? NearTriangles(Loaded loaded, Dictionary<string, BoneXf> bind, Vector3 centre,
                                             float reach, FrontParts parts)
    {
        var reach2 = reach * reach;
        var b = new PinnedTris.Builder(bind, Merge);

        for (var m = 0; m < loaded.Models.Count; m++)
        {
            var (info, geo) = loaded.Models[m];
            for (var t = 0; t < geo.TriangleMaterial.Length; t++)
            {
                if ((geo.TriangleAttributes[t] & ~info.EnabledAttributes) != 0) continue;   // part hidden

                var kind = Classify(info, geo.TriangleMaterial[t]);
                if (kind == Kind.Ignore) continue;
                if (InAnyPart(info, geo, t, parts)) continue;

                if (Vector3.DistanceSquared(geo.Positions[geo.Triangles[t * 3]], centre) > reach2 &&
                    Vector3.DistanceSquared(geo.Positions[geo.Triangles[t * 3 + 1]], centre) > reach2 &&
                    Vector3.DistanceSquared(geo.Positions[geo.Triangles[t * 3 + 2]], centre) > reach2) continue;

                b.Add(m, geo, t);
            }
        }

        return b.Count > 0 ? b.Build() : null;
    }

    /// Whether triangle `t` is one of `parts`.
    private static bool InAnyPart(ModelInfo info, MdlGeometry geo, int t, FrontParts parts)
    {
        for (var i = 0; i < PartCount; i++)
            if ((parts & PartFlags[i]) != 0 && InPart(info, geo, t, i)) return true;
        return false;
    }

    /// Whether any corner of the triangle moves with an arm or hand bone.
    private static bool OnArmBone(MdlGeometry geo, int t)
    {
        for (var k = 0; k < 3; k++)
        {
            var db = geo.DominantBone[geo.Triangles[t * 3 + k]];
            if (db >= 0 && IsArmBone(geo.BoneNames[db])) return true;
        }

        return false;
    }

    /// Upper arm, forearm, hand and fingers, and the twist helpers at the
    /// shoulder, elbow and wrist, on either side. The collarbone isn't: it
    /// moves the top of the chest.
    internal static bool IsArmBone(string bone)
        => bone.StartsWith("j_ude_", StringComparison.Ordinal) ||
           bone.StartsWith("j_te_", StringComparison.Ordinal) ||
           bone.StartsWith("j_oya_", StringComparison.Ordinal) ||
           bone.StartsWith("j_hito_", StringComparison.Ordinal) ||
           bone.StartsWith("j_naka_", StringComparison.Ordinal) ||
           bone.StartsWith("j_kusu_", StringComparison.Ordinal) ||
           bone.StartsWith("j_ko_", StringComparison.Ordinal) ||
           bone.StartsWith("n_hkata_", StringComparison.Ordinal) ||
           bone.StartsWith("n_hhiji_", StringComparison.Ordinal) ||
           bone.StartsWith("n_hte_", StringComparison.Ordinal);

    /// Thigh, knee, shin, foot and toes on either side, and IVCS's toes.
    internal static bool IsLegBone(string bone)
        => bone.StartsWith("j_asi_", StringComparison.Ordinal) ||
           bone.StartsWith("iv_asi_", StringComparison.Ordinal);

    /// Head, jaw, face, ears (Viera's too) and hair, hair mods' own bones
    /// included. Not the neck: its skin runs into the chest.
    internal static bool IsHeadBone(string bone)
        => bone == "j_kao" || bone == "j_ago" ||
           bone.StartsWith("j_f_", StringComparison.Ordinal) ||
           bone.StartsWith("j_kami", StringComparison.Ordinal) ||
           bone.StartsWith("j_mimi", StringComparison.Ordinal) ||
           bone.StartsWith("j_zer", StringComparison.Ordinal) ||
           bone.StartsWith("j_ex_h", StringComparison.Ordinal);

    /// The parts (of `among`) a bone belongs to.
    internal static FrontParts PartOf(string bone, FrontParts among)
    {
        var p = IsArmBone(bone) ? FrontParts.Arms
              : IsLegBone(bone) ? FrontParts.Legs
              : IsHeadBone(bone) ? FrontParts.Head
              : FrontParts.None;
        return p & among;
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

    /// UV distance still taken as the same spot: seams and re-exported
    /// models shift UVs a little.
    private const float NearUv = 0.004f;

    /// Bind-pose distance (metres) a by-position match may be from the
    /// picked spot before the bone fallback is safer.
    private const float NearPosition = 0.04f;

    /// Finds the anchor's spot among the triangles drawn with its shader, in
    /// three passes, stopping at the first that finds one:
    /// the triangle whose UVs contain the anchor's; else the nearest UV
    /// within NearUv; else, for bodies with a different UV layout, the
    /// surface point nearest the picked bind position within NearPosition.
    /// UVs can repeat (mirrored halves, several models), so among UV matches
    /// the copy nearest the picked bind position wins, with a small
    /// preference for the slot it was picked on.
    private static AnchorFit? ResolveAnchor(Loaded loaded, Dictionary<string, BoneXf> bind, SurfaceAnchor anchor)
    {
        foreach (var match in new[] { AnchorMatch.Uv, AnchorMatch.NearUv, AnchorMatch.Position })
            if (ResolveAnchor(loaded, bind, anchor, match) is { } fit) return fit;
        return null;
    }

    private static AnchorFit? ResolveAnchor(Loaded loaded, Dictionary<string, BoneXf> bind, SurfaceAnchor anchor,
                                            AnchorMatch match)
    {
        const float OtherSlotPenalty = 0.05f;
        var bestScore = float.MaxValue;
        AnchorFit? best = null;

        foreach (var (info, geo) in loaded.Models)
        {
            if (geo.Triangles.Length == 0 || geo.Uvs.Length != geo.Positions.Length) continue;

            for (var t = 0; t < geo.TriangleMaterial.Length; t++)
            {
                var mat = geo.TriangleMaterial[t];
                if (mat >= info.Shaders.Length || info.Shaders[mat] != anchor.Shader) continue;

                var i0 = geo.Triangles[t * 3];
                var i1 = geo.Triangles[t * 3 + 1];
                var i2 = geo.Triangles[t * 3 + 2];
                Vector3 bary;
                float score;

                if (match == AnchorMatch.Position)
                {
                    bary = SurfaceMath.Closest(anchor.BindHint, geo.Positions[i0], geo.Positions[i1], geo.Positions[i2]);
                    score = 0f;
                }
                else if (match == AnchorMatch.Uv)
                {
                    if (!SurfaceMath.UvBary(anchor.Uv, geo.Uvs[i0], geo.Uvs[i1], geo.Uvs[i2], out bary)) continue;
                    score = 0f;
                }
                else
                {
                    var uv0 = geo.Uvs[i0];
                    var uv1 = geo.Uvs[i1];
                    var uv2 = geo.Uvs[i2];
                    if (float.IsNaN(uv0.X) || float.IsNaN(uv1.X) || float.IsNaN(uv2.X)) continue;

                    bary = SurfaceMath.Closest(new Vector3(anchor.Uv, 0f), new Vector3(uv0, 0f),
                                               new Vector3(uv1, 0f), new Vector3(uv2, 0f));
                    var off = Vector2.Distance(uv0 * bary.X + uv1 * bary.Y + uv2 * bary.Z, anchor.Uv);
                    if (off > NearUv) continue;
                    score = off;
                }

                var p = geo.Positions[i0] * bary.X + geo.Positions[i1] * bary.Y + geo.Positions[i2] * bary.Z;
                var dist = Vector3.Distance(p, anchor.BindHint);
                if (match == AnchorMatch.Position && dist > NearPosition) continue;

                score += dist + (info.Slot == anchor.Slot ? 0f : OtherSlotPenalty);
                if (score >= bestScore) continue;

                var fit = Pin(geo, bind, i0, i1, i2, bary, p);
                if (fit == null) continue;

                fit.Match = match;
                bestScore = score;
                best = fit;
            }
        }

        return best;
    }

    private static AnchorFit? Pin(MdlGeometry geo, Dictionary<string, BoneXf> bind, int i0, int i1, int i2,
                                  Vector3 bary, Vector3 point)
    {
        Span<int> idx = stackalloc int[3] { i0, i1, i2 };

        // An unskinned corner borrows a skinned neighbour's bone.
        short fallback = -1;
        foreach (var i in idx)
            if (geo.DominantBone[i] >= 0 && bind.ContainsKey(geo.BoneNames[geo.DominantBone[i]])) { fallback = geo.DominantBone[i]; break; }
        if (fallback < 0) return null;

        var fit = new AnchorFit { Bary = bary };
        for (var k = 0; k < 3; k++)
        {
            var db = geo.DominantBone[idx[k]];
            if (db < 0 || !bind.ContainsKey(geo.BoneNames[db])) db = fallback;

            var b = bind[geo.BoneNames[db]];
            fit.Bones[k] = geo.BoneNames[db];
            fit.Local[k] = Vector3.Transform(geo.Positions[idx[k]] - b.Pos, Quaternion.Inverse(b.Rot)) / b.Scale;
        }

        // Skin lies outside its bone, so "away from the bone" is outward.
        var n = Vector3.Cross(geo.Positions[i1] - geo.Positions[i0], geo.Positions[i2] - geo.Positions[i0]);
        var heaviest = bary.X >= bary.Y && bary.X >= bary.Z ? 0 : bary.Y >= bary.Z ? 1 : 2;
        fit.Outward = Vector3.Dot(n, point - bind[fit.Bones[heaviest]].Pos) >= 0f ? 1f : -1f;
        return fit;
    }

    /// Every model reshaped for the wearer's race first: their vertices are
    /// pinned to this skeleton's bind pose (RaceDeformer).
    private static Loaded LoadModels(List<ModelInfo> infos, Dictionary<string, BoneXf> bind,
                                     Dictionary<string, string> parents, int wearer)
    {
        var result = new Loaded();
        var notes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var info in infos)
        {
            var geo = MeshExtents.LoadFor(info.Path, info.Slot, wearer, bind, parents, out var note);
            if (note.Length > 0) notes.Add(note);
            if (geo != null && geo.HasVertices) result.Models.Add((info, geo));
            else if (BodySlots.Contains(info.Slot)) result.BodySlotFailed = true;
        }

        result.Reshaped = string.Join("; ", notes);
        for (var i = 0; i < PartCount; i++) result.Parts[i] = PartTriangles(result, bind, i);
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

            // Accessories can't sit over the torso or hips; skipping them keeps
            // the shared model cache small in crowds. The face and any other
            // model with skin stays, for surface anchors.
            if (!BodySlots.Contains(i) && Array.IndexOf(shaders, "skin.shpk") < 0) continue;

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
