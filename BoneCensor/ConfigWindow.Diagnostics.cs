using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Coverage, Occlusion, Debug and Bones tabs.
internal sealed partial class ConfigWindow
{
    // ================= coverage =================

    private void DrawCoverage()
    {
        ImGui.TextWrapped("Mesh cover finds the skin under each region in the character's equipped " +
                          "models, poses it with their live skeleton, and censors wherever it lands on " +
                          "screen. It follows the real shape from any angle, where a fixed sphere can " +
                          "leave edges showing.");
        ImGui.Separator();

        var mm = (int)cfg.MeshCover;
        if (ImGui.Combo("Mesh cover", ref mm, "Off\0Mesh + sphere (safest)\0Mesh only\0"))
        {
            cfg.MeshCover = (MeshCoverMode)mm;
            Changed();
        }

        ImGui.SameLine();
        Help("Mesh + sphere draws both. Mesh only drops the sphere once the mesh cover is ready, " +
             "and falls back to it whenever the mesh can't be used.");

        if (ImGui.SliderFloat("Skin search radius (x rule radius)", ref cfg.MeshSelectScale, 0.8f, 3f)) Changed();
        ImGui.SameLine();
        Help("How far from the region centre skin still counts as part of the region. " +
             "Raise it if edges of the area show; lower it if the cover spreads too far.");

        if (ImGui.SliderFloat("Cover padding (m)", ref cfg.MeshCoverPadding, 0f, 0.06f)) Changed();

        ImGui.Separator();

        if (ImGui.Checkbox("Skip regions covered by clothing", ref cfg.SkipClothedRegions)) Changed();
        ImGui.SameLine();
        Help("Probes each region with rays against the equipped models and checks the shader of " +
             "whatever each ray hits first. A region is only skipped when every body piece decoded, " +
             "at least 80% of rays hit visible opaque cloth, and almost none hit skin. Glass and " +
             "stocking shaders count as see-through. Anything uncertain is still censored.");

        if (cfg.SkipClothedRegions)
        {
            if (ImGui.SliderInt("Skin rays tolerated (of 25)", ref cfg.ClothedSkinTolerance, 0, 6)) Changed();
            ImGui.SameLine();
            Help("Each region is probed with 25 rays, straight on and from four tilted angles. " +
                 "A hem right at the edge catches a few of them on bare skin; this many are still " +
                 "allowed. Vanilla smallclothes need about 3. 0 is strictest.");
        }

        if (cfg.SkipClothedRegions)
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f),
                              "Lace or alpha-cut textures on ordinary cloth shaders look opaque to this " +
                              "check. Leave it off if you need certainty.");

        ImGui.Separator();

        if (Svc.Targets.Target is not ICharacter tgt)
        {
            ImGui.TextDisabled("Target a character to see what mesh cover finds on them.");
            return;
        }

        ImGui.TextUnformatted($"Target: {tgt.Name.TextValue} - {meshCover.StatusFor(tgt.GameObjectId)}");

        var any = false;
        foreach (var (id, cover) in meshCover.Describe(tgt.GameObjectId))
        {
            var rule = cfg.Rules.Find(r => r.Id == id);
            if (rule == null) continue;
            any = true;

            var col = cover.Exposure switch
            {
                Exposure.Exposed => new Vector4(1f, 0.5f, 0.5f, 1f),
                Exposure.Clothed => new Vector4(0.5f, 1f, 0.5f, 1f),
                _                => new Vector4(1f, 0.85f, 0.4f, 1f),
            };
            ImGui.TextColored(col, $"{rule.Name}: {cover.Note}");
        }

        if (!any)
            ImGui.TextDisabled("No regions built yet. They build once the target is in range " +
                               "and censoring is enabled.");
    }

    // ================= occlusion =================

    private void DrawOcclusion()
    {
        var om = (int)cfg.Occlusion;
        if (ImGui.Combo("Mode", ref om,
            "Off (always censor)\0Facing only\0Facing + walls\0Facing + walls + characters\0"))
        {
            cfg.Occlusion = (OcclusionMode)om;
            Changed();
        }

        ImGui.Separator();

        // ---- camera health, the single most useful readout here ----
        var ok = CameraInfo.Calibrated;
        ImGui.TextColored(ok ? new Vector4(0.4f, 1f, 0.4f, 1f) : new Vector4(1f, 0.4f, 0.4f, 1f),
                          ok ? $"Camera OK  ({CameraInfo.Mode})" : "Camera NOT calibrated");

        ImGui.TextDisabled($"status: {CameraInfo.Status}");

        if (ok)
        {
            var p = CameraInfo.Last;
            var me = Svc.Objects.LocalPlayer;
            var dist = me == null ? float.NaN : Vector3.Distance(p, me.Position);
            ImGui.TextDisabled($"pos ({p.X:F2}, {p.Y:F2}, {p.Z:F2})   {dist:F2} m from you");
        }
        else
        {
            ImGui.TextWrapped("While the camera is unavailable, every region is censored " +
                              "unconditionally. That is the safe fallback, but it means no " +
                              "occlusion test runs at all.");
        }

        ImGui.TextDisabled($"attempts {CameraInfo.Attempts}, successes {CameraInfo.Successes}");

        if (ImGui.Button("Recalibrate camera")) CameraInfo.Recalibrate();
        ImGui.SameLine();
        if (ImGui.Button("Log full diagnostics")) occlusion.Diagnose();

        ImGui.Separator();

        // ---- live per-frame counters ----
        var s = occlusion.Frame.Tested > 0 ? occlusion.Frame : occlusion.Prev;

        ImGui.TextUnformatted("This frame");
        if (ImGui.BeginTable("##occstats", 2, ImGuiTableFlags.SizingFixedFit))
        {
            Row("regions tested", s.Tested);
            Row("drawn (censored)", s.Drawn);
            Row("hidden", s.Hidden);
            Row("  no camera", s.NoCamera);
            Row("  backface", s.Backface);
            Row("  behind wall", s.WorldBlocked);
            Row("  behind actor", s.ActorBlocked);
            Row("  ray budget out", s.BudgetOut);
            Row("  awaiting hide delay", s.Pending);
            Row("rays cast", s.RaysCast);
            Row("rays that hit", s.RayHits);
            ImGui.EndTable();
        }

        ImGui.Separator();

        if (ImGui.SliderFloat("Backface slack", ref cfg.BackfaceSlack, 0f, 0.5f)) Changed();
        ImGui.SameLine();
        Help("Higher = censors further past the silhouette edge.");

        if (ImGui.SliderInt("Hide after N frames", ref cfg.HideAfterFrames, 1, 30)) Changed();
        ImGui.SameLine();
        Help("Hiding is delayed by N frames; revealing is always instant.");

        if (cfg.Occlusion >= OcclusionMode.BackfaceAndWorld)
        {
            if (ImGui.SliderFloat("Ray epsilon (m)", ref cfg.RayEpsilon, 0.05f, 1f)) Changed();
            if (ImGui.SliderInt("Rays per frame", ref cfg.RaysPerFrame, 0, 200)) Changed();
            if (ImGui.InputInt("Layer mask", ref cfg.RayLayerMask)) Changed();
            ImGui.SameLine();
            Help("Try 2147483647 if walls are not blocking.");
        }

        ImGui.Separator();
        ImGui.TextWrapped("Occlusion is best-effort, not a guarantee. It cannot see clothing, " +
                          "hair, or the character's own limbs. Every uncertain case falls back " +
                          "to censoring. Use 'Off' if you need maximum reliability.");
    }

    // ================= debug =================

    private void DrawDebug()
    {
        DrawCost();
        ImGui.Separator();

        if (ImGui.Checkbox("On-screen markers", ref cfg.DebugMarkers)) Changed();
        ImGui.SameLine();
        Help("Yellow = raw bone, green = offset point, red line = body forward. " +
             "The ring around the offset point is green when drawn, red when suppressed.");

        if (ImGui.Checkbox("Show occlusion verdict next to markers", ref cfg.DebugShowReasonText))
            Changed();

        ImGui.Separator();

        if (ImGui.Checkbox("Periodic summary in the log", ref cfg.DebugLogging)) Changed();
        if (cfg.DebugLogging)
        {
            if (ImGui.SliderFloat("Interval (s)", ref cfg.DebugLogInterval, 0.25f, 30f)) Changed();
        }

        if (ImGui.Checkbox("Verbose per-region logging", ref cfg.DebugVerboseOcclusion)) Changed();
        ImGui.SameLine();
        Help("Capped at 8 lines per frame. Still very noisy - turn it off when done.");

        ImGui.Separator();

        if (ImGui.Button("Log full diagnostics now")) occlusion.Diagnose();
        ImGui.SameLine();
        if (ImGui.Button("Camera only")) CameraInfo.Diagnose();
        ImGui.SameLine();
        if (ImGui.Button("Recalibrate camera")) CameraInfo.Recalibrate();

        ImGui.Separator();
        ImGui.TextWrapped("Output goes to the Dalamud log: /xllog, or " +
                          "%AppData%\\XIVLauncher\\dalamud.log. Filter on 'BoneCensor'.");

        ImGui.Separator();
        ImGui.TextUnformatted("Marker legend");
        ImGui.BulletText("ok        - visible, censor drawn");
        ImGui.BulletText("off       - occlusion disabled");
        ImGui.BulletText("no-cam    - camera unreadable, censoring unconditionally");
        ImGui.BulletText("backface  - region faces away from the camera");
        ImGui.BulletText("wall      - world geometry between camera and region");
        ImGui.BulletText("actor     - another character in the way");
        ImGui.BulletText("budget    - ran out of rays this frame, censoring to be safe");
        ImGui.BulletText("<x> n/m   - occluded, waiting out the hide delay");
        ImGui.BulletText("clothed   - only cloth under the region, skipped");
        ImGui.BulletText("[...]     - mesh cover's verdict on what is under the region");
        ImGui.BulletText("magenta   - mesh cover outline and its posed skin points");
        ImGui.Separator();
        ImGui.TextUnformatted($"Model geometry cache: {MeshExtents.CacheCount} entries");
        if (ImGui.Button("Clear geometry cache")) MeshExtents.ClearCache();

        if (ImGui.BeginChild("##geocache", new Vector2(0, 140), true))
            foreach (var (path, status) in MeshExtents.CacheEntries())
                ImGui.TextDisabled($"{System.IO.Path.GetFileName(path)} - {status}");

        ImGui.EndChild();

        if (ImGui.TreeNode("Bones present in the loaded models"))
        {
            foreach (var b in MeshExtents.KnownBones()) ImGui.TextDisabled(b);
            ImGui.TreePop();
        }

        ImGui.Separator();

        var fs = (int)cfg.FitSource;
        if (ImGui.Combo("Fit source", ref fs, "Auto\0Bone bounding box\0Mesh vertices\0"))
        {
            cfg.FitSource = (FitSource)fs;
            Changed();
        }

        ImGui.SameLine();
        Help("Bone boxes ship inside every model and always parse. Vertices are tighter " +
             "but not every file decodes.");

        if (ImGui.SliderFloat("Box shrink", ref cfg.FitBoxShrink, 0.2f, 1f)) Changed();
        if (ImGui.Checkbox("Fit by skin weights", ref cfg.FitUseWeights)) Changed();
        if (ImGui.SliderFloat("Weight threshold", ref cfg.FitWeightThreshold, 0.01f, 1f)) Changed();
        if (ImGui.Checkbox("Spatial fallback", ref cfg.FitSpatialFallback)) Changed();
        if (ImGui.SliderFloat("Fit gather radius (m)", ref cfg.FitGatherRadius, 0.05f, 0.6f)) Changed();
        if (ImGui.SliderFloat("Fit cone (deg)", ref cfg.FitConeDegrees, 10f, 80f)) Changed();
        if (ImGui.SliderFloat("Fit percentile", ref cfg.FitPercentile, 0.5f, 1f)) Changed();
        if (ImGui.SliderFloat("Fit padding", ref cfg.FitPadding, 1f, 1.5f)) Changed();

    }

    // ================= bone browser =================

    private void DrawBoneBrowser()
    {
        if (Svc.Targets.Target is not ICharacter tgt)
        {
            ImGui.TextDisabled("Target a character to list its bones.");
            return;
        }

        if (!SkeletonReader.TryGetBones(tgt.Address, browse))
        {
            ImGui.TextDisabled("Skeleton not readable right now.");
            return;
        }

        var traits = CharacterTraits.Read(tgt);
        if (traits.Valid)
            ImGui.TextDisabled($"{traits.Mask}   key={traits.Key}   " +
                               $"bust={traits.Bust}   height={traits.Height}");

        ImGui.TextDisabled($"Body: {GuessBodyKind(browse)}   ({browse.Count} bones)");
        ImGui.InputText("Filter", ref boneFilter, 64);

        // Old ImGui.NET: BeginChild(id, size, bool border).
        if (ImGui.BeginChild("##bonelist", new Vector2(0, 320), true))
        {
            foreach (var (name, pos) in browse)
            {
                if (boneFilter.Length > 0 &&
                    !name.Contains(boneFilter, StringComparison.OrdinalIgnoreCase)) continue;

                if (ImGui.Selectable($"{name}   ({pos.Pos.X:F2}, {pos.Pos.Y:F2}, {pos.Pos.Z:F2})   " +
                                     $"s {pos.Scale.X:F2}/{pos.Scale.Y:F2}/{pos.Scale.Z:F2}"))
                    ImGui.SetClipboardText(name);
            }
        }

        ImGui.EndChild();   // unconditional: BeginChild always pairs with EndChild
    }

    internal static string GuessBodyKind(Dictionary<string, BoneXf> bones) =>
          bones.ContainsKey("iv_kuritto") ? "IVCS"
        : bones.Keys.Any(b => b.StartsWith("iv_", StringComparison.Ordinal)) ? "IVCS-like"
        : bones.ContainsKey("j_mune_l") ? "vanilla-compatible"
        : "unknown";

    // ================= cost =================

    private void DrawCost()
    {
        ImGui.TextUnformatted("What censoring costs, averaged over the last second");
        ImGui.SameLine();
        Help("CPU time is what building the censor's drawing takes each frame, and it's the part " +
             "measured here. The graphics card's share isn't measured; blur passes and pixelate " +
             "quads are most of it. Smooth pixelation draws four quads per cell, and feathered blur " +
             "two to four passes. The settings window's previews aren't counted.");

        var s = cost.Last;
        if (s.Frames == 0)
        {
            ImGui.TextDisabled(cfg.Enabled ? "Measuring..." : "Censoring is off.");
            return;
        }

        if (ImGui.BeginTable("##cost", 2, ImGuiTableFlags.SizingFixedFit))
        {
            Row("CPU time per frame", $"{s.AvgMs:0.00} ms  (worst {s.MaxMs:0.00} ms)");
            Row("characters censored", $"{s.Characters:0.#}");
            Row("regions painted", $"{s.Regions:0.#}");
            Row("pieces (blobs)", $"{s.Blobs:0.#}");
            Row("effect layers", $"{s.Layers:0.#}");
            Row("blur passes", $"{s.BlurPasses:0.#}");
            Row("pixelate quads", $"{s.PixelQuads:0}");
            Row("text draws", $"{s.TextDraws:0}");
            Row("covers past the region cap", $"{s.CapCovers:0.#}");
            ImGui.EndTable();
        }

        if (s.BudgetHitShare > 0)
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.3f, 1f),
                              $"The \"Max regions per frame\" cap ({cfg.MaxRegionsPerFrame}) was reached in " +
                              $"{s.BudgetHitShare:P0} of frames. " +
                              (cfg.CoverPastCap
                                  ? "Characters past it got a full-body blur instead of their regions. "
                                  : "Regions past it weren't drawn at all. ") +
                              "Raise it in the Targets tab, or lower Max distance.");
    }
}
