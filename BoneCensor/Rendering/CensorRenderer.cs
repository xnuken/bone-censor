using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;                 // older API: using ImGuiNET;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Utility;

namespace BoneCensor;

internal sealed partial class CensorRenderer
{
    private readonly Configuration cfg;
    private readonly Occlusion occlusion;
    private readonly MeshCover meshCover;
    private readonly AutoFit autoFit;
    private readonly Genitals genitals;
    private readonly MoodlesIpc moodles;
    private readonly MoodleStats stats;
    private readonly EffectPainter painter;
    private readonly List<Vector2> coverScratch = new(32);
    private readonly List<Blob> blobs = new(16);

    // The rules drawn this frame: blanket rules as their copies (RuleSides).
    private readonly List<CensorRule> drawRules = new(16);

    // Each character's bones this frame, kept until the arm pass is done.
    private readonly List<LiveBones> bonePool = new();
    private int bonesUsed;

    // For the in-front pass: every region painted, whose arms (legs, head,
    // others) might be over it, and the whole-body boxes, where nothing is
    // known to show. Body: a layer of it covers its owner's whole body.
    private readonly record struct Painted(ulong Owner, CensorRule Rule, RegionCover? Cover,
                                           LiveBones Bones, Vector2 Lo, Vector2 Hi, bool Body);
    private readonly List<Painted> painted = new(64);
    private readonly List<(object Actor, ulong Id, LiveBones Bones)> armOwners = new(16);
    private readonly List<(Vector2 Lo, Vector2 Hi)> boxes = new(8);
    private readonly HashSet<ulong> targetIds = new();
    private readonly List<ScreenTris> armSets = new(8);
    private readonly List<ScreenTris> nearSets = new(16);
    private readonly ArmMask armMask = new();

    // Painted regions sharing one arm mask: each one's group (union-find),
    // and what's painted back, cut to the group's regions.
    private int[] armGroup = Array.Empty<int>();
    private readonly List<Blob> restore = new(64);
    private readonly List<ulong?> armKeys = new(4);
    private readonly List<Blob> holes = new(16);
    private readonly List<(PinnedTris, IReadOnlyDictionary<string, BoneXf>)> meshSets = new(16);
    private readonly HashSet<ulong> wholeBody = new();
    private FrontParts parts;
    private bool nearbyAdded;

    /// How close (metres) someone who isn't censored has to be to someone
    /// who is for their arms to be shown over that person's regions.
    private const float ArmOwnerReach = 3f;
    private readonly FrameCost cost;
    private readonly PlayerCopies copies = new();
    private readonly List<(ICharacter Chr, ICharacter? Player, CharacterTraits Traits, float Depth)> targets = new(64);
    private int budget;

    // Set when the region cap stopped a character's regions partway.
    private bool cutShort;

    // Last time each region was reported as covering most of the screen.
    private readonly Dictionary<(ulong, Guid), long> hugeLogged = new();

    /// Why censoring is enabled but drawing nothing right now, or empty.
    public string Paused { get; private set; } = string.Empty;

    public CensorRenderer(Configuration cfg, Occlusion occlusion, MeshCover meshCover, AutoFit autoFit, Genitals genitals,
                          MoodlesIpc moodles, MoodleStats stats, EffectPainter painter, FrameCost cost)
    {
        this.moodles = moodles;
        this.stats = stats;
        this.cfg = cfg;
        this.occlusion = occlusion;
        this.meshCover = meshCover;
        this.autoFit = autoFit;
        this.genitals = genitals;
        this.painter = painter;
        this.cost = cost;
    }

    public void Draw()
    {
        Paused = string.Empty;
        if (!cfg.Enabled) return;
        if (!Svc.ClientState.IsLoggedIn) return;
        if (cfg.DisableInCutscene &&
            (Svc.Condition[ConditionFlag.WatchingCutscene] ||
             Svc.Condition[ConditionFlag.WatchingCutscene78]))
        {
            Paused = "in a cutscene";
            return;
        }

        if (cfg.DisableInGpose && Svc.ClientState.IsGPosing)
        {
            Paused = "in group pose";
            return;
        }

        var me = Svc.Objects.LocalPlayer;
        if (me == null) return;

        cost.Enter(FrameCost.Stage.Setup);

        // Only look up "Name@World" when someone has a player override.
        var anyPlayerOverrides = false;
        var anyAnchors = false;
        var anySkinMin = false;
        var anySkinSilhouette = false;
        var anyBodySilhouette = false;

        // Layers cut to a silhouette shape need the stencil drawing under the
        // UI has; as an overlay they keep a plain outline and need no triangles.
        var cuts = painter.HasUnder && painter.Under.Active;
        // Blanket rules as one copy per side; the rest as they are.
        RuleSides.Expand(cfg.Rules, drawRules);
        foreach (var r in cfg.Rules)
        {
            anyPlayerOverrides |= r.Players.Count > 0;
            anyAnchors |= r.Enabled && r.Anchor != null;
            anySkinMin |= r.Enabled && r.MinSkinPercent > 0;
            if (!r.Enabled) continue;
            foreach (var e in cfg.EffectsFor(r))
            {
                if (!e.Enabled) continue;
                anyBodySilhouette |= e.NeedsBody(cuts);
                anySkinSilhouette |= e.NeedsSkin(r.Shape, cuts);
            }
        }

        // Under the game's UI when that's on and working (UnderUi);
        // otherwise the background list: over the game, under every ImGui window.
        var dl = painter.HasUnder && painter.Under.Active ? painter.Under.List : ImGui.GetBackgroundDrawList();
        budget = cfg.MaxRegionsPerFrame;
        copies.BeginFrame(me);
        occlusion.BeginFrame();                                   // occlusion hook 1
        meshCover.BeginFrame();
        autoFit.BeginFrame();
        genitals.BeginFrame();

        // A silhouette shaped to the skin needs the cover's skin triangles,
        // a whole-body one only the character's models.
        meshCover.WantSkin = anySkinSilhouette;

        // Arms in front: under the UI, found on the GPU against the game's
        // own depth, which needs only the arms; otherwise on the CPU, which
        // needs what's near each region, from its cover.
        // Other people's whole bodies are only found on the GPU.
        parts = cfg.FrontPartsOn();
        var underUi = painter.HasUnder && painter.Under.Active;
        var others = cfg.MeshCoverShowOthers && underUi;
        var inFront = parts != FrontParts.None || others;
        var gpuArms = parts != FrontParts.None && !cfg.ArmsOnCpu && underUi;
        meshCover.WantNear = gpuArms ? FrontParts.None : parts;
        var useCover = cfg.MeshCover != MeshCoverMode.Off || cfg.SkipClothedRegions || anySkinMin ||
                       meshCover.WantNear != FrontParts.None || anySkinSilhouette;
        var useMesh = useCover || anyAnchors || anyBodySilhouette || inFront;

        // Everyone to censor, nearest the camera first: if the cap runs out,
        // it runs out on the far ones, whose cover is small on screen.
        // Otherwise a character right by the camera could get the whole-body
        // cover and blur most of the screen. Nearest the camera, not you:
        // the camera can sit well back from you, by other characters.
        cost.Enter(FrameCost.Stage.FindTargets);
        targets.Clear();
        var byMoodle = moodles.Active && (cfg.MoodlesCensor.Count > 0 || cfg.MoodlesSkip.Count > 0);
        var counting = stats.Active;
        foreach (var obj in Svc.Objects)
        {
            if (obj is not ICharacter chr) continue;
            if (chr.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc
                                       or ObjectKind.EventNpc or ObjectKind.Cutscene)) continue;

            // Wholly out of view: nothing of theirs can show, so their
            // skeleton isn't read. Occlusion reveals instantly when they're
            // back, so a stale verdict can't leave them uncovered.
            if (!Projection.CharacterMayShow(chr.Position, chr.HitboxRadius))
            {
                cost.OffScreen++;
                continue;
            }

            // A cutscene or group pose copy of a player counts as that player.
            var player = cfg.PlayersOnly || anyPlayerOverrides || byMoodle || counting ? copies.PlayerFor(chr) : null;
            if (cfg.PlayersOnly && player == null) continue;
            if (!ShouldCensor(chr, player, me.GameObjectId, byMoodle)) continue;

            var traits = CharacterTraits.Read(chr);
            if (!traits.Passes(cfg)) continue;
            if (cfg.Genitals != GenitalFilter.Any &&
                !Genitals.Matches(cfg.Genitals, genitals.For(chr, traits))) continue;

            if (Vector3.DistanceSquared(chr.Position, me.Position) > cfg.MaxDistance * cfg.MaxDistance)
                continue;

            // Depth from the camera; behind it goes last, it's not on screen.
            Projection.WorldToScreen(chr.Position + new Vector3(0, 0.9f, 0), out _, out var depth);
            targets.Add((chr, player, traits, depth > 0f ? depth : float.MaxValue));
        }

        targets.Sort((x, y) => x.Depth.CompareTo(y.Depth));
        cost.Leave();

        ReportTarget(me);

        bonesUsed = 0;
        painted.Clear();
        armOwners.Clear();
        nearbyAdded = false;
        boxes.Clear();

        foreach (var (chr, player, traits, _) in targets)
        {
            cost.NextCharacter(Tracy.Connected ? chr.Name.TextValue : null);
            var who = anyPlayerOverrides ? NameCache.Key(player ?? chr) : null;

            if (budget <= 0)
            {
                cost.BudgetHit = true;
                if (!cfg.CoverPastCap) break;

                // Someone with every region turned off for them has nothing to cover.
                if (CoverFor(traits, who) is { } capLook) DrawCapCover(dl, chr, capLook);
                continue;
            }

            cost.Enter(FrameCost.Stage.Skeleton);
            var bones = Bones();
            if (!bones.Read(chr.Address))
            {
                cost.Leave();
                if (cfg.FailSafeFullBody && CoverFor(traits, who) is { } safeLook) DrawFallback(dl, chr, safeLook);
                continue;
            }

            cost.Characters++;
            var yawFwd = new Vector3(MathF.Sin(chr.Rotation), 0f, MathF.Cos(chr.Rotation));
            var frame  = BodyFrame.Build(bones, yawFwd);
            cost.Enter(FrameCost.Stage.MeshActor);
            var actor  = useMesh ? meshCover.Actor(chr) : null;
            cost.Leave();
            cutShort = false;
            if (inFront && actor != null) armOwners.Add((actor, chr.GameObjectId, bones));

            foreach (var rule in drawRules)
            {
                if (!rule.Enabled) continue;
                if (budget <= 0)
                {
                    cost.BudgetHit = true;
                    cutShort = true;
                    break;
                }

                cost.Enter(FrameCost.Stage.Placement);
                if (!bones.TryGetValue(rule.BoneA, out var a)) continue;
                if (!rule.ForBodyType(traits) || RuleSides.Skip(rule, bones)) continue;
                if (rule.OnlyIf != GenitalFilter.Any &&
                    !Genitals.Matches(rule.OnlyIf, genitals.For(chr, traits))) continue;

                var rr = RulePlacement.Resolve(rule, traits, who);
                if (!rr.Enabled) continue;

                // Their own fit, once measured, in place of the rule's offset
                // and radius, the same as pressing Auto-fit with them targeted.
                FitPins? pins = null;
                var isTarget = chr.GameObjectId == reportedTarget;
                var fitApplies = autoFit.Applies(rule, rr);
                var fitOff = default(Vector3);
                var fitRad = 0f;
                var fitted = fitApplies && autoFit.TryGet(chr, rule, rr, out fitOff, out fitRad, out pins);
                if (fitted)
                    rr = rr with { Space = OffsetSpace.BoneLocal, Offset = fitOff, Radius = fitRad };

                var bustBoost = RulePlacement.BustBoost(rule, traits);
                var scaleA    = RulePlacement.OffsetScale(rule, rr.Space, a, bustBoost);
                var radius    = rr.Radius * RulePlacement.RadiusScale(rule, a, bustBoost);

                var offA = RulePlacement.Mirror(rule, rule.BoneA, rr.Offset);
                var pa   = RulePlacement.Apply(rr.Space, a, offA, scaleA, frame);

                // Surface normal ~= the direction the censor was pushed in.
                var nrm = RulePlacement.Direction(rr.Space, a, offA, frame);
                if (nrm.LengthSquared() < 1e-6f && frame.Valid) nrm = frame.Fwd;

                // A fit pinned to the skin it measured goes where that skin
                // is now, sized by the bone carrying it (FitPins).
                Vector3 pinAt = default, pinNrm = default;
                BoneXf carrier = default;
                var posed = pins != null && pins.TryPose(bones, out pinAt, out pinNrm, out carrier);
                if (posed)
                {
                    pa = pinAt;
                    nrm = pinNrm;
                    radius = rr.Radius * RulePlacement.RadiusScale(rule, carrier, bustBoost);
                    if (cfg.ShowFitPoints && isTarget) DrawFitPoints(dl, pins!, bones, pa);
                }

                if (isTarget) NoteFit(rule, fitApplies, fitted, pins, posed, bones);

                // A surface anchor, once found on this body, replaces the bone
                // placement; until then the bone placement is the fallback.
                cost.Enter(FrameCost.Stage.MeshCover);
                var anchorPos = default(Vector3);
                var anchorNrm = default(Vector3);
                var anchored = rule.Anchor != null &&
                               meshCover.TryAnchor(actor, rule, bones, out anchorPos, out anchorNrm);
                cost.Enter(FrameCost.Stage.Placement);
                if (anchored)
                {
                    pa = anchorPos;
                    if (anchorNrm.LengthSquared() > 1e-6f) nrm = anchorNrm;
                }

                // Capsule end, if any.
                Vector3? pb = null;
                if (!anchored && !string.IsNullOrEmpty(rule.BoneB) && bones.TryGetValue(rule.BoneB, out var b))
                {
                    var scaleB = RulePlacement.OffsetScale(rule, rr.Space, b, bustBoost);
                    var offB   = RulePlacement.Mirror(rule, rule.BoneB, rr.Offset);
                    pb = RulePlacement.Apply(rr.Space, b, offB, scaleB, frame);
                }

                // What's actually under the region. A capsule is treated as
                // one sphere around its whole length.
                cost.Enter(FrameCost.Stage.MeshCover);
                var regionCentre = pb is { } e ? (pa + e) * 0.5f : pa;
                var regionRadius = pb is { } e2 ? Vector3.Distance(pa, e2) * 0.5f + radius : radius;
                var cover = useCover && actor != null
                    ? meshCover.Region(actor, rule, regionCentre, regionRadius, nrm, a)
                    : null;
                cost.Enter(FrameCost.Stage.Occlusion);

                // Too little skin showing for this rule. While that's unknown
                // or still being measured, it's drawn.
                var tooLittleSkin = rule.MinSkinPercent > 0 && cover is { SkinPercent: >= 0 } &&
                                    cover.SkinPercent < rule.MinSkinPercent;
                var clothed = (cfg.SkipClothedRegions && cover?.Exposure == Exposure.Clothed) || tooLittleSkin;

                var visible = !clothed && occlusion.ShouldDraw(    // occlusion hook 2
                    chr.GameObjectId, rule.Id, pa, nrm, radius);
                cost.Leave();

                var coverPx = 0f;
                var coverAt = default(Vector2);
                if (visible)
                {
                    cost.Enter(FrameCost.Stage.Project);
                    // Every screen piece of the region first, then the stack
                    // once over all of them, so text and stickers appear once.
                    blobs.Clear();
                    var drewMesh = false;
                    if (cfg.MeshCover != MeshCoverMode.Off && cover != null &&
                        MeshCover.TryProject(cover, bones, regionCentre, regionRadius * 3f + 0.1f,
                                             cfg.MeshCoverPadding, coverScratch, out coverAt, out coverPx))
                    {
                        blobs.Add(Blob.Of(coverAt, coverPx, rule.Shape));
                        budget--;
                        drewMesh = true;
                    }

                    if (!drewMesh || cfg.MeshCover == MeshCoverMode.AddToSphere)
                    {
                        if (pb is { } end) AddCapsule(pa, end, radius, rule.Shape);
                        else AddSphere(pa, radius, rule.Shape);
                    }

                    ReportHuge(chr, rule, drewMesh, pa, radius, pb != null);
                    cost.Enter(FrameCost.Stage.Paint);
                    Paint(dl, chr, rule, frame, pa, traits, cover, actor, bones);
                    if (counting) stats.Region(player != null ? NameCache.Key(player) : null, rule);
                    cost.Leave();

                    if (inFront && blobs.Count > 0)
                    {
                        var effects = cfg.EffectsFor(rule);
                        PaintedArea(effects, out var lo, out var hi);
                        painted.Add(new Painted(chr.GameObjectId, rule, cover, bones, lo, hi, CoversBody(effects)));
                    }
                }

                if (cfg.DebugMarkers)
                {
                    cost.Enter(FrameCost.Stage.Markers);
                    DrawMarkers(dl, a.Pos, pa, frame);

                    if (coverPx > 0f)
                    {
                        dl.AddCircle(coverAt, coverPx, 0xFFFF00FFu, 32, 1f);           // mesh cover, magenta
                        foreach (var sp in coverScratch) dl.AddCircleFilled(sp, 2f, 0xFFFF00FFu);
                    }

                    if (Projection.WorldToScreen(pa, out var sv, out _))
                    {
                        dl.AddCircle(sv, 6f, visible ? 0xFF00FF00u : 0xFF0000FFu, 12, 1.5f);

                        if (cfg.DebugShowReasonText)
                        {
                            var reason = tooLittleSkin ? $"skin {cover!.SkinPercent}% < {rule.MinSkinPercent}%"
                                       : clothed ? "clothed"
                                       : occlusion.ReasonFor(chr.GameObjectId, rule.Id);
                            if (cover != null && !clothed) reason += $" [{cover.Exposure.ToString().ToLowerInvariant()}]";
                            if (reason.Length > 0)
                                dl.AddText(sv + new Vector2(9f, -7f),
                                           visible ? 0xFF80FF80u : 0xFF8080FFu,
                                           reason);
                        }
                    }

                    cost.Leave();
                }
            }

            cost.Leave();

            // Some of this character's regions didn't fit under the cap.
            if (cutShort && cfg.CoverPastCap && CoverFor(traits, who) is { } cutLook) DrawCapCover(dl, chr, cutLook);
        }

        cost.EndCharacters();
        if (inFront)
        {
            cost.Enter(FrameCost.Stage.Arms);
            if (parts != FrontParts.None)
            {
                if (gpuArms) ShowArmsGpu(dl);
                else ShowArms(dl, useMesh);
            }

            if (others) ShowOthersGpu(dl);
            cost.Leave();
        }
    }

    private LiveBones Bones()
    {
        if (bonesUsed == bonePool.Count) bonePool.Add(new LiveBones());
        return bonePool[bonesUsed++];
    }

    // --- arms in front ----------------------------------------------------

    /// Paints arms and hands back over the regions they pass in front of,
    /// once every region is drawn: the censored characters' own, and those
    /// of anyone near them, censored or not.
    ///
    /// What's painted back is the game frame, so it must never be censored
    /// skin. An arm cell shows only where the arm is in front of what's
    /// near every painted region overlapping it, whoever's region that is,
    /// and all censored skin is near its own region. Where one of those
    /// isn't known yet, or a whole-body box was drawn, nothing shows. A
    /// region on an arm doesn't show its own character's arms: that arm is
    /// what's censored there.
    ///
    /// Regions that overlap (both sides of a chest, two people close
    /// together) share one mask over the box around them all, so the arms
    /// and what's near are drawn into a grid once, not once per region.
    /// What's near any of them counts all over that box, which can only
    /// show less, and what's painted back is cut to the regions themselves.
    private void ShowArms(ImDrawListPtr dl, bool useMesh)
    {
        if (painted.Count == 0 || !useMesh) return;

        AddNearbyArmOwners();
        GroupPainted();

        for (var g = 0; g < painted.Count; g++)
        {
            if (armGroup[g] != g) continue;

            var p = painted[g];
            Vector2 lo = p.Lo, hi = p.Hi;
            var members = 0;
            for (var i = g; i < painted.Count; i++)
            {
                if (armGroup[i] != g) continue;
                lo = Vector2.Min(lo, painted[i].Lo);
                hi = Vector2.Max(hi, painted[i].Hi);
                members++;
            }

            armSets.Clear();
            var leftOut = ArmLeftOut(p);
            foreach (var o in armOwners)
            {
                if (o.Id == leftOut) continue;
                AddParts(o.Actor, o.Bones, lo, hi);
            }

            if (armSets.Count == 0) continue;
            var cells = ArmMask.MaxCells * Math.Min(members, 4);
            if (!armMask.FindArms(lo, hi, armSets, Projection.ViewMin, Projection.ViewMax, cells)) continue;

            nearSets.Clear();
            var known = true;
            foreach (var q in painted)
            {
                if (q.Hi.X < lo.X || q.Lo.X > hi.X || q.Hi.Y < lo.Y || q.Lo.Y > hi.Y) continue;
                if (meshCover.NearOnScreen(q.Cover, q.Bones) is not { } near) { known = false; break; }
                nearSets.Add(near);
            }

            if (!known || !armMask.Finish(nearSets)) continue;

            restore.Clear();
            for (var i = g; i < painted.Count; i++)
            {
                if (armGroup[i] != g) continue;
                foreach (var r in armMask.Rects)
                {
                    var rMin = Vector2.Max(r.Min, painted[i].Lo);
                    var rMax = Vector2.Min(r.Max, painted[i].Hi);
                    if (rMax.X > rMin.X && rMax.Y > rMin.Y) restore.Add(r with { Min = rMin, Max = rMax });
                }
            }

            if (restore.Count == 0 || !painter.Restore(dl, restore)) continue;

            if (cfg.DebugMarkers)
                foreach (var r in restore) dl.AddRect(r.Min, r.Max, 0x80FFFF00u);   // arm shown, cyan
        }
    }

    /// ShowArms under the UI: the arms of everyone who could be over a
    /// region go into one mask, kept only where the game drew them (their
    /// depth matches the game's), and the game frame is painted back
    /// through it over each region. Whatever is in front of an arm, or
    /// shows past its posed edge, isn't at its depth and stays censored, so
    /// what's near each region isn't needed. Regions on an arm leave their
    /// own character's arms out, so they get a mask of their own.
    private void ShowArmsGpu(ImDrawListPtr dl)
    {
        if (painted.Count == 0) return;

        AddNearbyArmOwners();
        var under = painter.Under;
        under.ArmsReadViewPosition = cfg.ArmsReadViewPosition;
        under.ArmsDebug = cfg.ArmsDebugView;

        // One pass per person whose arms are left out (null: no one).
        armKeys.Clear();
        foreach (var p in painted)
            if (!Overlaps(p.Lo, p.Hi, boxes) && !armKeys.Contains(ArmLeftOut(p))) armKeys.Add(ArmLeftOut(p));

        foreach (var key in armKeys)
        {
            restore.Clear();
            var lo = new Vector2(float.MaxValue);
            var hi = new Vector2(float.MinValue);
            foreach (var p in painted)
            {
                if (ArmLeftOut(p) != key || Overlaps(p.Lo, p.Hi, boxes)) continue;
                var pLo = Vector2.Max(p.Lo, Projection.ViewMin);
                var pHi = Vector2.Min(p.Hi, Projection.ViewMax);
                if (!(pHi.X > pLo.X && pHi.Y > pLo.Y)) continue;
                restore.Add(new Blob(pLo, pHi, 0f));
                lo = Vector2.Min(lo, pLo);
                hi = Vector2.Max(hi, pHi);
            }

            if (restore.Count == 0) continue;

            meshSets.Clear();
            foreach (var o in armOwners)
                if (o.Id != key) AddPartMeshes(o.Actor, o.Bones, lo, hi);

            if (meshSets.Count == 0) continue;

            // Someone else's region on one of their parts censors that
            // part: it isn't painted back over this one.
            holes.Clear();
            foreach (var q in painted)
                if (q.Owner != key && ArmLeftOut(q) == q.Owner) holes.Add(new Blob(q.Lo, q.Hi, 0f));
            foreach (var b in boxes) holes.Add(new Blob(b.Lo, b.Hi, 0f));

            under.BeginArmMask(dl, meshSets, lo, hi, cfg.ArmDepthMatch, cfg.ArmEdge, holes);
            painter.Restore(dl, restore);
            under.EndMask(dl);
        }
    }

    /// As AddParts, the meshes themselves, posed on the GPU.
    private void AddPartMeshes(object actor, LiveBones bones, Vector2 lo, Vector2 hi)
    {
        for (var i = 0; i < MeshCover.PartCount; i++)
        {
            if ((parts & MeshCover.PartFlags[i]) == 0) continue;
            if (!meshCover.PartCanReach(actor, bones, i, lo, hi)) continue;
            if (meshCover.PartMesh(actor, i) is { Count: > 0 } mesh) meshSets.Add((mesh, bones));
        }
    }

    /// The parts on of one person, those that can reach [lo, hi], into armSets.
    private void AddParts(object actor, LiveBones bones, Vector2 lo, Vector2 hi)
    {
        for (var i = 0; i < MeshCover.PartCount; i++)
        {
            if ((parts & MeshCover.PartFlags[i]) == 0) continue;
            if (!meshCover.PartCanReach(actor, bones, i, lo, hi)) continue;
            cost.Enter(FrameCost.Stage.PoseInFront);
            var tris = meshCover.PartOnScreen(actor, bones, i);
            cost.Enter(FrameCost.Stage.Arms);
            if (tris.Count > 0) armSets.Add(tris);
        }
    }

    /// Other people's whole bodies in front of a region, under the UI: as
    /// ShowArmsGpu, one pass per person with regions, with everyone else's
    /// body in the mask. What anyone else's regions censor is cut out of
    /// it, and someone with a whole-body layer isn't in it at all, so no
    /// one is shown uncensored over someone else.
    private void ShowOthersGpu(ImDrawListPtr dl)
    {
        if (painted.Count == 0) return;

        AddNearbyArmOwners();
        var under = painter.Under;
        under.ArmsReadViewPosition = cfg.ArmsReadViewPosition;
        under.ArmsDebug = cfg.ArmsDebugView;

        wholeBody.Clear();
        foreach (var p in painted)
            if (p.Body) wholeBody.Add(p.Owner);

        armKeys.Clear();
        foreach (var p in painted)
            if (!Overlaps(p.Lo, p.Hi, boxes) && !armKeys.Contains(p.Owner)) armKeys.Add(p.Owner);

        foreach (var key in armKeys)
        {
            restore.Clear();
            var lo = new Vector2(float.MaxValue);
            var hi = new Vector2(float.MinValue);
            foreach (var p in painted)
            {
                if (p.Owner != key || Overlaps(p.Lo, p.Hi, boxes)) continue;
                var pLo = Vector2.Max(p.Lo, Projection.ViewMin);
                var pHi = Vector2.Min(p.Hi, Projection.ViewMax);
                if (!(pHi.X > pLo.X && pHi.Y > pLo.Y)) continue;
                restore.Add(new Blob(pLo, pHi, 0f));
                lo = Vector2.Min(lo, pLo);
                hi = Vector2.Max(hi, pHi);
            }

            if (restore.Count == 0) continue;

            meshSets.Clear();
            foreach (var o in armOwners)
            {
                if (o.Id == key || wholeBody.Contains(o.Id)) continue;
                if (meshCover.BodyMesh(o.Actor) is { Count: > 0 } body) meshSets.Add((body, o.Bones));
            }

            if (meshSets.Count == 0) continue;

            holes.Clear();
            foreach (var q in painted)
                if (q.Owner != key) holes.Add(new Blob(q.Lo, q.Hi, 0f));
            foreach (var b in boxes) holes.Add(new Blob(b.Lo, b.Hi, 0f));

            under.BeginArmMask(dl, meshSets, lo, hi, cfg.ArmDepthMatch, cfg.ArmEdge, holes);
            painter.Restore(dl, restore);
            under.EndMask(dl);
        }
    }

    /// Whether a layer of `effects` covers its character's whole body.
    private static bool CoversBody(List<CensorEffect> effects)
    {
        foreach (var e in effects)
            if (e.Enabled && (e.Kind == EffectKind.Silhouette && e.WholeBody || e.CutToBody)) return true;
        return false;
    }

    /// Puts painted regions that overlap in one group, each group named by
    /// its first region, in armGroup. Regions under a whole-body box get
    /// none (-1). Only regions whose arms aren't left out by the same
    /// person (see ShowArms) are grouped.
    private void GroupPainted()
    {
        var n = painted.Count;
        if (armGroup.Length < n) armGroup = new int[Math.Max(n, 64)];

        for (var i = 0; i < n; i++)
            armGroup[i] = Overlaps(painted[i].Lo, painted[i].Hi, boxes) ? -1 : i;

        for (var i = 0; i < n; i++)
        {
            if (armGroup[i] < 0) continue;
            var pi = painted[i];
            var leaves = ArmLeftOut(pi);

            for (var j = i + 1; j < n; j++)
            {
                if (armGroup[j] < 0) continue;
                var pj = painted[j];
                if (pj.Hi.X < pi.Lo.X || pj.Lo.X > pi.Hi.X || pj.Hi.Y < pi.Lo.Y || pj.Lo.Y > pi.Hi.Y) continue;
                if (ArmLeftOut(pj) != leaves) continue;

                var a = Root(i);
                var b = Root(j);
                if (a != b) armGroup[Math.Max(a, b)] = Math.Min(a, b);
            }
        }

        // Every region straight to its group's first, which is its root.
        for (var i = 0; i < n; i++)
            if (armGroup[i] >= 0) armGroup[i] = Root(i);
    }

    private int Root(int i)
    {
        while (armGroup[i] != i) i = armGroup[i] = armGroup[armGroup[i]];
        return i;
    }

    /// Whose parts a region doesn't show: its own character's, when it's on
    /// one of the parts shown (an arm, a leg, the head); null for no one.
    private ulong? ArmLeftOut(in Painted p)
        => MeshCover.PartOf(p.Rule.BoneA, parts) != FrontParts.None ? p.Owner : null;

    /// Adds everyone within ArmOwnerReach of a censored character who
    /// isn't censored themselves, so their arms can show too: you, with
    /// "everyone but me", or a friend left off the list.
    private void AddNearbyArmOwners()
    {
        if (nearbyAdded) return;
        nearbyAdded = true;

        targetIds.Clear();
        foreach (var t in targets) targetIds.Add(t.Chr.GameObjectId);

        foreach (var obj in Svc.Objects)
        {
            if (obj is not ICharacter chr || targetIds.Contains(chr.GameObjectId)) continue;
            if (chr.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc
                                       or ObjectKind.EventNpc or ObjectKind.Cutscene)) continue;

            var near = false;
            foreach (var t in targets)
                near |= Vector3.DistanceSquared(t.Chr.Position, chr.Position) <= ArmOwnerReach * ArmOwnerReach;
            if (!near) continue;

            if (meshCover.Actor(chr) is not { } actor) continue;
            var bones = Bones();
            if (!bones.Read(chr.Address)) continue;
            armOwners.Add((actor, chr.GameObjectId, bones));
        }
    }

    private static bool Overlaps(Vector2 lo, Vector2 hi, List<(Vector2 Lo, Vector2 Hi)> rects)
    {
        foreach (var r in rects)
            if (!(r.Hi.X < lo.X || r.Lo.X > hi.X || r.Hi.Y < lo.Y || r.Lo.Y > hi.Y)) return true;
        return false;
    }

    /// The look of the first region that's on for this character, after
    /// player overrides, for covering their whole body; null when none is.
    private List<CensorEffect>? CoverFor(in CharacterTraits traits, string? who)
    {
        foreach (var rule in cfg.Rules)
            if (rule.Enabled && rule.ForBodyType(traits) && RulePlacement.Resolve(rule, traits, who).Enabled)
                return cfg.EffectsFor(rule);
        return null;
    }

    /// By the Who filter, then, with `byMoodle`, by the moodles the
    /// player shows (a cutscene or group pose copy shows its player's).
    private bool ShouldCensor(ICharacter chr, ICharacter? player, ulong myId, bool byMoodle)
    {
        var byFilter = cfg.Filter switch
        {
            TargetFilter.Everyone      => true,
            TargetFilter.EveryoneButMe => !copies.IsMe(chr, myId),
            TargetFilter.Whitelist     => cfg.NameList.Contains(NameCache.Name(chr)),
            TargetFilter.Blacklist     => !cfg.NameList.Contains(NameCache.Name(chr)),
            _ => false,
        };

        // Only players have moodles; nothing to look up that can't change it.
        if (!byMoodle || player == null) return byFilter;
        if (byFilter ? cfg.MoodlesSkip.Count == 0 : cfg.MoodlesCensor.Count == 0) return byFilter;

        var showing = moodles.Showing(player);
        return MoodleMatch.Decide(byFilter, MoodleMatch.Any(showing, cfg.MoodlesCensor),
                                  MoodleMatch.Any(showing, cfg.MoodlesSkip));
    }

    // --- projection -------------------------------------------------------

    /// Projects a world-space sphere to a screen-space circle without needing
    /// the camera basis: probe three orthogonal world axes and take the largest
    /// projected offset. Conservative (never under-covers) and cheap enough.
    ///
    /// A centre just off-screen still yields a usable position, and the part
    /// of the circle that pokes into the viewport has to be covered; ImGui
    /// clips the rest. A sphere wholly outside the view is skipped: beside
    /// the lens, the probes can blow it up to a circle over the whole screen.
    ///
    /// A sphere that reaches the camera plane has no bounded projection (the
    /// camera is clipping into the body), so it is skipped rather than drawn
    /// as a screen-filling blob.
    private static bool TryProject(Vector3 world, float radius, out Vector2 center, out float px)
    {
        px = 0f;
        if (!Projection.WorldToScreen(world, out center, out var depth)) return false;
        if (depth - radius < Projection.MinDepth) return false;
        if (!Projection.InView(world, radius)) return false;

        Span<Vector3> axes = stackalloc Vector3[3]
        {
            new(radius, 0, 0), new(0, radius, 0), new(0, 0, radius),
        };

        foreach (var ax in axes)
            if (Projection.WorldToScreen(world + ax, out var p, out _))
                px = MathF.Max(px, Vector2.Distance(center, p));

        return px >= 1.5f;
    }

    private static void DrawMarkers(ImDrawListPtr dl, Vector3 raw, Vector3 shifted, in BodyFrame frame)
    {
        if (!Projection.WorldToScreen(raw, out var s0, out _)) return;
        dl.AddCircleFilled(s0, 3f, 0xFF00FFFF);                       // raw bone, yellow

        if (Projection.WorldToScreen(shifted, out var s1, out _))
        {
            dl.AddCircleFilled(s1, 3f, 0xFF00FF00);                   // offset point, green
            dl.AddLine(s0, s1, 0xFF00FF00, 1f);
        }

        if (frame.Valid && Projection.WorldToScreen(raw + frame.Fwd * 0.2f, out var sf, out _))
            dl.AddLine(s0, sf, 0xFFFF0000, 1f);                       // body-forward, red
    }

    private void AddSphere(Vector3 world, float radius, RegionShape shape)
    {
        if (!TryProject(world, radius, out var c, out var r)) return;
        blobs.Add(Blob.Of(c, r, shape));
        budget--;
    }

    private void AddCapsule(Vector3 a, Vector3 b, float rad, RegionShape shape)
    {
        // Sample along the bone segment; each sample is one blob.
        if (!TryProject(a, rad, out var ca, out var ra)) return;
        if (!TryProject(b, rad, out var cb, out _)) { blobs.Add(Blob.Of(ca, ra, shape)); budget--; return; }

        var steps = Math.Clamp((int)(Vector2.Distance(ca, cb) / MathF.Max(ra * 0.9f, 4f)), 1, 8);
        for (var i = 0; i <= steps; i++)
        {
            if (budget <= 0)
            {
                // The rest of the capsule is left off.
                cost.BudgetHit = true;
                cutShort = true;
                break;
            }

            var w = Vector3.Lerp(a, b, i / (float)steps);
            if (!TryProject(w, rad, out var c, out var r)) continue;
            blobs.Add(Blob.Of(c, r, shape));
            budget--;
        }
    }

    // --- the actual censoring --------------------------------------------

    private void Paint(ImDrawListPtr dl, ICharacter chr, CensorRule rule, in BodyFrame frame, Vector3 at,
                       in CharacterTraits traits, RegionCover? cover, object? actor, LiveBones bones)
    {
        if (blobs.Count == 0) return;
        var effects = cfg.EffectsFor(rule);

        // The model's triangles on screen, only for a stack with a Silhouette
        // layer or a layer cut to one.
        var cuts = painter.HasUnder && painter.Under.Active;
        // Under the UI they're posed on the GPU: only the meshes go along.
        ScreenTris? skinTris = null, bodyTris = null;
        PinnedTris? skinMesh = null, bodyMesh = null;
        cost.Enter(FrameCost.Stage.PoseSilhouette);
        foreach (var e in effects)
        {
            if (!e.Enabled) continue;
            if (e.NeedsBody(cuts))
            {
                if (cuts) bodyMesh ??= meshCover.BodyMesh(actor);
                else bodyTris ??= meshCover.BodyOnScreen(actor, bones);
            }

            if (e.NeedsSkin(rule.Shape, cuts))
            {
                if (cuts) skinMesh ??= cover?.Skin;
                else skinTris ??= meshCover.SkinOnScreen(cover, bones);
            }
        }

        cost.Enter(FrameCost.Stage.Paint);

        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var b in blobs)
        {
            min = Vector2.Min(min, b.Min);
            max = Vector2.Max(max, b.Max);
        }

        // Screen angle of the body's left-right axis, for layers that follow it.
        var bodyAngle = 0f;
        if (frame.Valid && Projection.WorldToScreen(at, out var s0, out _) &&
            Projection.WorldToScreen(at + frame.Right * 0.1f, out var s1, out _) &&
            Vector2.DistanceSquared(s0, s1) > 1e-4f)
            bodyAngle = MathF.Atan2(s1.Y - s0.Y, s1.X - s0.X);

        var half = (max - min) * 0.5f;
        var target = new PaintTarget((min + max) * 0.5f, MathF.Max(half.X, half.Y), bodyAngle,
                                     HashCode.Combine(chr.GameObjectId, rule.Id),
                                     PartsFor(chr, rule.Part, traits), cover?.Exposure ?? Exposure.Unknown,
                                     chr.GameObjectId, skinTris, bodyTris, rule.Shape, skinMesh, bodyMesh,
                                     cuts ? bones : null);
        cost.Regions++;
        cost.Blobs += blobs.Count;
        painter.Paint(dl, blobs, target, effects);
    }

    /// The screen area the stack just painted over: the blobs, grown by the
    /// largest layer size.
    private void PaintedArea(List<CensorEffect> effects, out Vector2 lo, out Vector2 hi)
    {
        var size = 1f;
        foreach (var e in effects)
            if (e.Enabled) size = MathF.Max(size, Math.Clamp(e.Size, 0.1f, 4f));

        lo = new Vector2(float.MaxValue);
        hi = new Vector2(float.MinValue);
        foreach (var b in blobs)
        {
            lo = Vector2.Min(lo, b.Centre - b.Half * size);
            hi = Vector2.Max(hi, b.Centre + b.Half * size);
        }
    }

    /// What sticker and caption layers should be meant for. Genitals go by
    /// what the character has rather than their body type.
    private BodyParts PartsFor(ICharacter chr, RulePart part, in CharacterTraits traits)
        => part == RulePart.Genitals
            ? BodyPartMap.ForGenitals(genitals.For(chr, traits))
            : BodyPartMap.For(part, traits.Valid ? traits.Gender : -1);

    private void DrawFallback(ImDrawListPtr dl, ICharacter chr, List<CensorEffect> look)
    {
        // Skeleton unreadable -> cover a generous body-sized box.
        if (!BodyBox(dl, chr, look)) return;
        cost.Regions++;
        budget--;
    }

    /// Logs a region about to be painted over a quarter of the screen or
    /// more, with where each of its pieces came from, at most once a second
    /// per region. A region that size is almost always a projection gone wrong.
    private void ReportHuge(ICharacter chr, CensorRule? rule, bool drewMesh, Vector3 at, float radius, bool capsule)
    {
        var vpPos = ImGuiHelpers.MainViewport.Pos;
        var vp = ImGuiHelpers.MainViewport.Size;
        var huge = false;
        foreach (var bl in blobs)
        {
            var on = Vector2.Max(Vector2.Min(bl.Max, vpPos + vp) - Vector2.Max(bl.Min, vpPos), Vector2.Zero);
            huge |= on.X * on.Y >= 0.25f * vp.X * vp.Y;
        }

        if (!huge) return;

        var key = (chr.GameObjectId, rule?.Id ?? Guid.Empty);
        var now = Environment.TickCount64;
        if (hugeLogged.TryGetValue(key, out var last) && now - last < 1000) return;
        if (hugeLogged.Count > 256) hugeLogged.Clear();
        hugeLogged[key] = now;

        // Blob 0 is the mesh cover's when it drew; the rest are the sphere's
        // or the capsule's samples, or the whole-body box.
        string Source(int i) => rule == null ? "body box" : drewMesh && i == 0 ? "mesh cover" : capsule ? "capsule" : "sphere";

        var sb = new System.Text.StringBuilder();
        sb.Append($"[BoneCensor] Huge region: {(rule == null ? "whole-body cover" : $"'{rule.Name}'")} on " +
                  $"{chr.GameObjectId:X} ({NameCache.Name(chr)}), screen {vp.X:F0}x{vp.Y:F0}; ");
        Projection.WorldToScreen(at, out var atScreen, out var depth);
        sb.Append($"centre {at:F2} at depth {depth:F2} m (screen {atScreen:F0}), radius {radius:F3} m; pieces:");
        for (var i = 0; i < blobs.Count; i++)
            sb.Append($" [{Source(i)} {blobs[i].Centre:F0} half {blobs[i].Half:F0}]");

        if (drewMesh && coverScratch.Count > 0)
        {
            var lo = new Vector2(float.MaxValue);
            var hi = new Vector2(float.MinValue);
            foreach (var p in coverScratch) { lo = Vector2.Min(lo, p); hi = Vector2.Max(hi, p); }
            sb.Append($"; mesh cover {coverScratch.Count} points spanning {lo:F0} to {hi:F0}");
        }

        Svc.Log.Warning(sb.ToString());
    }

    /// Covers a character the region cap left out, or left partly done.
    /// Doesn't count against the cap, so it's drawn however full that is,
    /// and ignores occlusion: nothing was checked for it.
    private void DrawCapCover(ImDrawListPtr dl, ICharacter chr, List<CensorEffect> look)
    {
        if (BodyBox(dl, chr, look)) cost.CapCovers++;
    }

    /// A generous body-sized box over the character, from its position alone.
    private bool BodyBox(ImDrawListPtr dl, ICharacter chr, List<CensorEffect> effects)
    {
        var centre = chr.Position + new Vector3(0, 0.9f, 0);
        if (!TryProject(centre, 0.9f, out var c, out var r)) return false;

        blobs.Clear();
        blobs.Add(new Blob(c - new Vector2(r * 0.55f, r), c + new Vector2(r * 0.55f, r), r * 0.3f));
        boxes.Add((blobs[0].Min, blobs[0].Max));
        ReportHuge(chr, null, false, centre, 0.9f, false);
        cost.Blobs += blobs.Count;
        painter.Paint(dl, blobs, new PaintTarget(c, r * 0.55f, 0f, (int)chr.GameObjectId), effects);
        return true;
    }
}
