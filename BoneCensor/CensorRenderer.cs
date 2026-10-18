using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;                 // older API: using ImGuiNET;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;

namespace BoneCensor;

internal sealed class CensorRenderer
{
    private readonly Configuration cfg;
    private readonly Occlusion occlusion;
    private readonly MeshCover meshCover;
    private readonly List<Vector2> coverScratch = new(32);
    private readonly Dictionary<string, BoneXf> bones = new(256, StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Exists, long CheckedAt)> stickerExists = new(StringComparer.Ordinal);
    private int budget;

    public CensorRenderer(Configuration cfg, Occlusion occlusion, MeshCover meshCover)
    {
        this.cfg = cfg;
        this.occlusion = occlusion;
        this.meshCover = meshCover;
    }

    public void Draw()
    {
        if (!cfg.Enabled) return;
        if (!Svc.ClientState.IsLoggedIn) return;
        if (cfg.DisableInCutscene &&
            (Svc.Condition[ConditionFlag.WatchingCutscene] ||
             Svc.Condition[ConditionFlag.WatchingCutscene78])) return;
        if (cfg.DisableInGpose && Svc.ClientState.IsGPosing) return;

        var me = Svc.Objects.LocalPlayer;
        if (me == null) return;

        // Building "Name@World" allocates, so only do it when someone has one.
        var anyPlayerOverrides = false;
        var anyAnchors = false;
        foreach (var r in cfg.Rules)
        {
            anyPlayerOverrides |= r.Players.Count > 0;
            anyAnchors |= r.Enabled && r.Anchor != null;
        }

        // Background list: over the game, under every ImGui window.
        var dl = ImGui.GetBackgroundDrawList();
        budget = cfg.MaxRegionsPerFrame;
        occlusion.BeginFrame();                                   // occlusion hook 1
        meshCover.BeginFrame();

        var useCover = cfg.MeshCover != MeshCoverMode.Off || cfg.SkipClothedRegions;
        var useMesh = useCover || anyAnchors;

        foreach (var obj in Svc.Objects)
        {
            if (budget <= 0) break;
            if (obj is not ICharacter chr) continue;
            if (chr.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc
                                       or ObjectKind.EventNpc or ObjectKind.Cutscene)) continue;
            if (!ShouldCensor(chr, me.GameObjectId)) continue;

            var traits = CharacterTraits.Read(chr);
            if (!traits.Passes(cfg)) continue;

            if (Vector3.DistanceSquared(chr.Position, me.Position) > cfg.MaxDistance * cfg.MaxDistance)
                continue;

            if (!SkeletonReader.TryGetBones(chr.Address, bones))
            {
                if (cfg.FailSafeFullBody) DrawFallback(dl, chr);
                continue;
            }

            var yawFwd = new Vector3(MathF.Sin(chr.Rotation), 0f, MathF.Cos(chr.Rotation));
            var frame  = BodyFrame.Build(bones, yawFwd);
            var who    = anyPlayerOverrides ? PlayerKey.For(chr) : null;
            var actor  = useMesh ? meshCover.Actor(chr) : null;

            foreach (var rule in cfg.Rules)
            {
                if (!rule.Enabled || budget <= 0) continue;
                if (!bones.TryGetValue(rule.BoneA, out var a)) continue;

                var rr = RulePlacement.Resolve(rule, traits, who);
                if (!rr.Enabled) continue;

                var bustBoost = RulePlacement.BustBoost(rule, traits);
                var scaleA    = RulePlacement.OffsetScale(rule, rr.Space, a, bustBoost);
                var radius    = rr.Radius * RulePlacement.RadiusScale(rule, a, bustBoost);

                var offA = RulePlacement.Mirror(rule, rule.BoneA, rr.Offset);
                var pa   = RulePlacement.Apply(rr.Space, a, offA, scaleA, frame);

                // Surface normal ~= the direction the censor was pushed in.
                var nrm = RulePlacement.Direction(rr.Space, a, offA, frame);
                if (nrm.LengthSquared() < 1e-6f && frame.Valid) nrm = frame.Fwd;

                // A surface anchor, once found on this body, replaces the bone
                // placement; until then the bone placement is the fallback.
                var anchorPos = default(Vector3);
                var anchorNrm = default(Vector3);
                var anchored = rule.Anchor != null &&
                               meshCover.TryAnchor(actor, rule, bones, out anchorPos, out anchorNrm);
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
                var regionCentre = pb is { } e ? (pa + e) * 0.5f : pa;
                var regionRadius = pb is { } e2 ? Vector3.Distance(pa, e2) * 0.5f + radius : radius;
                var cover = useCover && actor != null
                    ? meshCover.Region(actor, rule, regionCentre, regionRadius, nrm, a)
                    : null;

                var clothed = cfg.SkipClothedRegions && cover?.Exposure == Exposure.Clothed;

                var visible = !clothed && occlusion.ShouldDraw(    // occlusion hook 2
                    chr.GameObjectId, rule.Id, pa, nrm, radius);

                var coverPx = 0f;
                var coverAt = default(Vector2);
                if (visible)
                {
                    var drewMesh = false;
                    if (cfg.MeshCover != MeshCoverMode.Off && cover != null &&
                        MeshCover.TryProject(cover, bones, regionCentre, regionRadius * 3f + 0.1f,
                                             cfg.MeshCoverPadding, coverScratch, out coverAt, out coverPx))
                    {
                        Blob(dl, coverAt, coverPx, rule);
                        budget--;
                        drewMesh = true;
                    }

                    if (!drewMesh || cfg.MeshCover == MeshCoverMode.AddToSphere)
                    {
                        if (pb is { } end) DrawCapsule(dl, pa, end, radius, rule);
                        else DrawSphere(dl, pa, radius, rule);
                    }
                }

                if (cfg.DebugMarkers)
                {
                    DrawMarkers(dl, a.Pos, pa, frame);

                    if (coverPx > 0f)
                    {
                        dl.AddCircle(coverAt, coverPx, 0xFFFF00FFu, 32, 1f);           // mesh cover, magenta
                        foreach (var sp in coverScratch) dl.AddCircleFilled(sp, 2f, 0xFFFF00FFu);
                    }

                    if (Svc.GameGui.WorldToScreen(pa, out var sv))
                    {
                        dl.AddCircle(sv, 6f, visible ? 0xFF00FF00u : 0xFF0000FFu, 12, 1.5f);

                        if (cfg.DebugShowReasonText)
                        {
                            var reason = clothed ? "clothed" : occlusion.ReasonFor(chr.GameObjectId, rule.Id);
                            if (cover != null && !clothed) reason += $" [{cover.Exposure.ToString().ToLowerInvariant()}]";
                            if (reason.Length > 0)
                                dl.AddText(sv + new Vector2(9f, -7f),
                                           visible ? 0xFF80FF80u : 0xFF8080FFu,
                                           reason);
                        }
                    }
                }
            }
        }
    }

    private bool ShouldCensor(ICharacter chr, ulong myId)
    {
        return cfg.Filter switch
        {
            TargetFilter.Everyone      => true,
            TargetFilter.EveryoneButMe => chr.GameObjectId != myId,
            TargetFilter.Whitelist     => cfg.NameList.Contains(chr.Name.TextValue),
            TargetFilter.Blacklist     => !cfg.NameList.Contains(chr.Name.TextValue),
            _ => false,
        };
    }

    // --- projection -------------------------------------------------------

    /// Projects a world-space sphere to a screen-space circle without needing
    /// the camera basis: probe three orthogonal world axes and take the largest
    /// projected offset. Conservative (never under-covers) and cheap enough.
    ///
    /// Only "behind the camera" rejects. A centre just off-screen still yields
    /// a usable position, and the part of the circle that pokes into the
    /// viewport has to be covered; ImGui clips the rest.
    ///
    /// A sphere that reaches the camera plane has no bounded projection (the
    /// camera is clipping into the body), so it is skipped rather than drawn
    /// as a screen-filling blob.
    private static bool TryProject(Vector3 world, float radius, out Vector2 center, out float px)
    {
        px = 0f;
        if (!Projection.WorldToScreen(world, out center, out var depth)) return false;
        if (depth - radius < Projection.MinDepth) return false;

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
        if (!Svc.GameGui.WorldToScreen(raw, out var s0)) return;
        dl.AddCircleFilled(s0, 3f, 0xFF00FFFF);                       // raw bone, yellow

        if (Svc.GameGui.WorldToScreen(shifted, out var s1))
        {
            dl.AddCircleFilled(s1, 3f, 0xFF00FF00);                   // offset point, green
            dl.AddLine(s0, s1, 0xFF00FF00, 1f);
        }

        if (frame.Valid && Svc.GameGui.WorldToScreen(raw + frame.Fwd * 0.2f, out var sf))
            dl.AddLine(s0, sf, 0xFFFF0000, 1f);                       // body-forward, red
    }

    private void DrawSphere(ImDrawListPtr dl, Vector3 world, float radius, CensorRule rule)
    {
        if (!TryProject(world, radius, out var c, out var r)) return;
        Blob(dl, c, r, rule);
        budget--;
    }

    private void DrawCapsule(ImDrawListPtr dl, Vector3 a, Vector3 b, float rad, CensorRule rule)
    {
        // Sample along the bone segment; each sample is one blob.
        if (!TryProject(a, rad, out var ca, out var ra)) return;
        if (!TryProject(b, rad, out var cb, out _)) { Blob(dl, ca, ra, rule); budget--; return; }

        var steps = Math.Clamp((int)(Vector2.Distance(ca, cb) / MathF.Max(ra * 0.9f, 4f)), 1, 8);
        for (var i = 0; i <= steps && budget > 0; i++)
        {
            var w = Vector3.Lerp(a, b, i / (float)steps);
            if (!TryProject(w, rad, out var c, out var r)) continue;
            Blob(dl, c, r, rule);
            budget--;
        }
    }

    // --- the actual censoring --------------------------------------------

    private void Blob(ImDrawListPtr dl, Vector2 c, float r, CensorRule rule)
    {
        var min = c - new Vector2(r);
        var max = c + new Vector2(r);

        switch (rule.Mode)
        {
            case CensorMode.Blur:
                // rounding == r turns the square mask into a circle.
                ImGuiHelpers.AddBlurBehind(dl, min, max, cfg.BlurStrength, r,
                                           cfg.Tint, default, cfg.NoiseOpacity);
                break;

            case CensorMode.Solid:
                dl.AddRectFilled(min, max, ImGui.GetColorU32(cfg.SolidColor), r);
                break;

            case CensorMode.Mosaic:
                ImGuiHelpers.AddBlurBehind(dl, min, max, MathF.Max(cfg.BlurStrength, 4f), r,
                                           cfg.Tint, default, 0f);
                DrawGrid(dl, min, max, r);
                break;

            case CensorMode.Sticker:
                var tex = GetSticker(rule.StickerPath);
                if (tex != null) dl.AddImage(tex.Handle, min, max);   // older API: tex.ImGuiHandle
                else dl.AddRectFilled(min, max, ImGui.GetColorU32(cfg.SolidColor), r);
                break;
        }
    }

    /// Fake pixelation: blur, then lay a hard pixel grid over it. Reads as a
    /// mosaic without needing a custom downsample shader.
    private void DrawGrid(ImDrawListPtr dl, Vector2 min, Vector2 max, float rounding)
    {
        var col = ImGui.GetColorU32(new Vector4(0, 0, 0, cfg.MosaicGridAlpha));
        var cell = MathF.Max(cfg.MosaicCell, 3f);

        dl.PushClipRect(min, max, true);
        for (var x = MathF.Floor(min.X / cell) * cell; x < max.X; x += cell)
            dl.AddLine(new Vector2(x, min.Y), new Vector2(x, max.Y), col, 1f);
        for (var y = MathF.Floor(min.Y / cell) * cell; y < max.Y; y += cell)
            dl.AddLine(new Vector2(min.X, y), new Vector2(max.X, y), col, 1f);
        dl.PopClipRect();
    }

    private void DrawFallback(ImDrawListPtr dl, ICharacter chr)
    {
        // Skeleton unreadable -> cover a generous body-sized box.
        var centre = chr.Position + new Vector3(0, 0.9f, 0);
        if (!TryProject(centre, 0.9f, out var c, out var r)) return;
        ImGuiHelpers.AddBlurBehind(dl, c - new Vector2(r * 0.55f, r),
                                   c + new Vector2(r * 0.55f, r),
                                   cfg.BlurStrength, r * 0.3f, cfg.Tint, default, cfg.NoiseOpacity);
        budget--;
    }

    private IDalamudTextureWrap? GetSticker(string path)
        => string.IsNullOrWhiteSpace(path) || !StickerExists(path)
               ? null
               : Svc.Textures.GetFromFile(path).GetWrapOrDefault();

    /// File.Exists is a disk hit; Blob runs per region per frame. Re-check
    /// every couple of seconds so a newly saved sticker still shows up.
    private bool StickerExists(string path)
    {
        var now = Environment.TickCount64;
        if (stickerExists.TryGetValue(path, out var e) && now - e.CheckedAt < 2000) return e.Exists;

        var exists = System.IO.File.Exists(path);
        stickerExists[path] = (exists, now);
        return exists;
    }
}
