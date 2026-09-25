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
    private readonly Dictionary<string, BoneXf> bones = new(256, StringComparer.Ordinal);
    private int budget;

    public CensorRenderer(Configuration cfg, Occlusion occlusion)
    {
        this.cfg = cfg;
        this.occlusion = occlusion;
    }

    public void Draw()
    {
        if (!cfg.Enabled) return;
        if (!Svc.ClientState.IsLoggedIn) return;
        if (cfg.DisableInCutscene &&
            (Svc.Condition[ConditionFlag.WatchingCutscene] ||
             Svc.Condition[ConditionFlag.WatchingCutscene78])) return;
        if (cfg.DisableInGpose && Svc.Condition[ConditionFlag.WatchingCutscene78]) return;

        var me = Svc.Objects.LocalPlayer;
        if (me == null) return;

        var dl = ImGui.GetForegroundDrawList();
        budget = cfg.MaxRegionsPerFrame;
        occlusion.BeginFrame();                                   // occlusion hook 1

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

            // Indexed loop: gives us ruleIdx for the occlusion cache key without
            // an O(n) IndexOf per rule per character per frame.
            for (var ri = 0; ri < cfg.Rules.Count; ri++)
            {
                var rule = cfg.Rules[ri];
                if (!rule.Enabled || budget <= 0) continue;
                if (!bones.TryGetValue(rule.BoneA, out var a)) continue;

                var bustBoost = rule.BustSensitivity > 0f && traits.Valid
                    ? 1f + (traits.BustNorm - 0.5f) * rule.BustSensitivity
                    : 1f;

                var scaleA   = (rule.ScaleWithBone ? Math.Clamp(a.Uniform, 0.05f, 8f) : 1f) * bustBoost;
                var radScale = (rule.ScaleWithBone ? Math.Clamp(a.Largest, 0.05f, 8f) : 1f) * bustBoost;

                var offA = rule.OffsetFor(traits);
                if (rule.MirrorRight && rule.BoneA.EndsWith("_r", StringComparison.Ordinal))
                    offA.X = -offA.X;

                var pa = Offset(a, offA, scaleA, rule.Space, frame);

                // Surface normal ~= the direction the censor was pushed in.
                var nrm = rule.Space switch
                {
                    OffsetSpace.Body when frame.Valid =>
                        frame.Right * offA.X + frame.Up * offA.Y + frame.Fwd * offA.Z,
                    OffsetSpace.BoneLocal => Vector3.Transform(offA, a.Rot),
                    _ => frame.Valid ? frame.Fwd : Vector3.Zero,
                };
                if (nrm.LengthSquared() < 1e-6f && frame.Valid) nrm = frame.Fwd;

                var visible = occlusion.ShouldDraw(                // occlusion hook 2
                    chr.GameObjectId, ri, pa, nrm, rule.Radius * radScale);

                if (visible)
                {
                    if (!string.IsNullOrEmpty(rule.BoneB) && bones.TryGetValue(rule.BoneB, out var b))
                    {
                        var scaleB = (rule.ScaleWithBone ? Math.Clamp(b.Uniform, 0.05f, 8f) : 1f) * bustBoost;
                        var offB = rule.OffsetFor(traits);
                        if (rule.MirrorRight && rule.BoneB.EndsWith("_r", StringComparison.Ordinal))
                            offB.X = -offB.X;

                        DrawCapsule(dl, pa, Offset(b, offB, scaleB, rule.Space, frame), rule, radScale);
                    }
                    else
                    {
                        DrawSphere(dl, pa, rule.Radius * radScale, rule);
                    }
                }

                if (cfg.DebugMarkers)
                {
                    DrawMarkers(dl, a.Pos, pa, frame);

                    if (Svc.GameGui.WorldToScreen(pa, out var sv))
                    {
                        dl.AddCircle(sv, 6f, visible ? 0xFF00FF00u : 0xFF0000FFu, 12, 1.5f);

                        if (cfg.DebugShowReasonText)
                        {
                            var reason = occlusion.ReasonFor(chr.GameObjectId, ri);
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
        var isMe = chr.GameObjectId == myId;
        if (isMe && !cfg.CensorSelf) return false;

        return cfg.Filter switch
        {
            TargetFilter.Everyone      => true,
            TargetFilter.EveryoneButMe => !isMe || cfg.CensorSelf,
            TargetFilter.Whitelist     => cfg.NameList.Contains(chr.Name.TextValue),
            TargetFilter.Blacklist     => !cfg.NameList.Contains(chr.Name.TextValue),
            _ => false,
        };
    }

    // --- projection -------------------------------------------------------

    /// Projects a world-space sphere to a screen-space circle without needing
    /// the camera basis: probe three orthogonal world axes and take the largest
    /// projected offset. Conservative (never under-covers) and cheap enough.
    private static bool TryProject(Vector3 world, float radius, out Vector2 center, out float px)
    {
        px = 0f;
        if (!Svc.GameGui.WorldToScreen(world, out center)) return false;

        Span<Vector3> axes = stackalloc Vector3[3]
        {
            new(radius, 0, 0), new(0, radius, 0), new(0, 0, radius),
        };

        foreach (var ax in axes)
            if (Svc.GameGui.WorldToScreen(world + ax, out var p))
                px = MathF.Max(px, Vector2.Distance(center, p));

        return px >= 1.5f;
    }

    private static Vector3 Offset(in BoneXf bone, Vector3 off, float scale,
                                  OffsetSpace space, in BodyFrame frame)
        => space switch
        {
            OffsetSpace.Body      => frame.Valid ? frame.Apply(bone.Pos, off, scale) : bone.Pos,
            OffsetSpace.BoneLocal => bone.Pos + Vector3.Transform(off * scale, bone.Rot),
            _                     => bone.Pos,
        };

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

    private void DrawCapsule(ImDrawListPtr dl, Vector3 a, Vector3 b, CensorRule rule, float scale = 1f)
    {
        var rad = rule.Radius * scale;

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
        => string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)
               ? null
               : Svc.Textures.GetFromFile(path).GetWrapOrDefault();
}
