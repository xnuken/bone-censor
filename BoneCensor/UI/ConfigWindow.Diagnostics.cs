using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Accuracy (mesh cover, occlusion) and Lab (profiles, bones, debug) tabs.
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

        if (ImGui.Checkbox("Leave arms in front visible", ref cfg.MeshCoverShowArms)) Changed();
        ImGui.SameLine();
        Help("When an arm or hand passes in front of a region, the character's own or anyone's " +
             "within 3 m (you too, if you aren't censored), it's painted back over the censor from " +
             "the game's frame, so only the skin around it stays censored. Works with every layer. " +
             "Where the arm is, and whether it's in front, comes from the equipped models; the arm's " +
             "edge, a few pixels wide, stays censored, and nothing shows where something censored " +
             "could be in front of it. Copies the game frame every frame while an arm is shown, " +
             "like Pixelate.");

        if (Advanced)
        {
            if (ImGui.SliderFloat("Skin search radius (x region radius)", ref cfg.MeshSelectScale, 0.8f, 3f)) Changed();
            ImGui.SameLine();
            Help("How far from the region centre skin still counts as part of the region. " +
                 "Raise it if edges of the area show; lower it if the cover spreads too far.");

            if (ImGui.SliderFloat("Cover padding (m)", ref cfg.MeshCoverPadding, 0f, 0.06f)) Changed();
            ImGui.SameLine();
            Help("Extra margin around the skin the cover finds, in metres.");
        }

        Heading("Clothing");

        if (ImGui.Checkbox("Skip regions covered by clothing", ref cfg.SkipClothedRegions)) Changed();
        ImGui.SameLine();
        Help("Probes each region with rays against the equipped models and checks the shader of " +
             "whatever each ray hits first. A region is only skipped when every body piece decoded, " +
             "at least 80% of the rays that meet the body hit visible opaque cloth, and almost none hit " +
             "skin. Rays that miss the body don't count. Glass and " +
             "stocking shaders count as see-through. Anything uncertain is still censored.");

        if (cfg.SkipClothedRegions && Advanced)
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

        MoreInAdvanced();
        Heading("On your target");

        if (Svc.Targets.Target is not ICharacter tgt)
        {
            ImGui.TextDisabled("Target a character to see what mesh cover finds on them.");
            return;
        }

        ImGui.TextUnformatted($"Target: {tgt.Name.TextValue} - {meshCover.StatusFor(tgt.GameObjectId)}");

        // Why they are or aren't censored, rule by rule (also in the log).
        foreach (var line in renderer.TargetReport)
            if (line.StartsWith("NOT CENSORED", StringComparison.Ordinal))
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.4f, 1f), line);
            else
                ImGui.TextDisabled(line);

        var any = false;
        foreach (var (id, cover) in meshCover.Describe(tgt.GameObjectId))
        {
            // A blanket rule's other side reports under an Id of its own.
            var source = RuleSides.SourceOf(id);
            var rule = cfg.Rules.Find(r => r.Id == source);
            if (rule == null) continue;
            any = true;

            var col = cover.Exposure switch
            {
                Exposure.Exposed => new Vector4(1f, 0.5f, 0.5f, 1f),
                Exposure.Clothed => new Vector4(0.5f, 1f, 0.5f, 1f),
                _                => new Vector4(1f, 0.85f, 0.4f, 1f),
            };
            ImGui.TextColored(col, $"{rule.Name}{(source != id ? " (other side)" : "")}: {cover.Note}");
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

        ImGui.SameLine();
        Help("Skips drawing regions you couldn't see anyway. Facing: regions turned away from the " +
             "camera. Walls: regions behind world geometry. Characters: regions behind other " +
             "characters (never you). Off draws every region.");

        Heading("Camera");

        // ---- camera health, the single most useful readout here ----
        var ok = CameraInfo.Calibrated;
        ImGui.TextColored(ok ? new Vector4(0.4f, 1f, 0.4f, 1f) : new Vector4(1f, 0.4f, 0.4f, 1f),
                          ok ? $"Camera OK  ({CameraInfo.Mode})" : "Camera NOT calibrated");

        if (!ok || Advanced) ImGui.TextDisabled($"status: {CameraInfo.Status}");

        if (ok && Advanced)
        {
            var p = CameraInfo.Last;
            var me = Svc.Objects.LocalPlayer;
            var dist = me == null ? float.NaN : Vector3.Distance(p, me.Position);
            ImGui.TextDisabled($"pos ({p.X:F2}, {p.Y:F2}, {p.Z:F2})   {dist:F2} m from you");
        }
        else if (!ok)
        {
            ImGui.TextWrapped("While the camera is unavailable, every region is censored " +
                              "unconditionally. That is the safe fallback, but it means no " +
                              "occlusion test runs at all.");
        }

        if (Advanced) ImGui.TextDisabled($"attempts {CameraInfo.Attempts}, successes {CameraInfo.Successes}");

        if (ImGui.Button("Recalibrate camera")) CameraInfo.Recalibrate();
        Tip("Looks for the game camera again. Try it if the camera shows as not calibrated.");
        ImGui.SameLine();
        if (ImGui.Button("Log full diagnostics")) occlusion.Diagnose();
        Tip("Writes the camera and occlusion state to the Dalamud log (/xllog).");

        if (Advanced) DrawOcclusionTuning();
        MoreInAdvanced();

        ImGui.Spacing();
        ImGui.TextWrapped("Occlusion is best-effort, not a guarantee. It cannot see clothing, " +
                          "hair, or the character's own limbs. Every uncertain case falls back " +
                          "to censoring. Use 'Off' if you need maximum reliability.");
    }

    private void DrawOcclusionTuning()
    {
        // ---- live per-frame counters ----
        var s = occlusion.Frame.Tested > 0 ? occlusion.Frame : occlusion.Prev;

        Heading("This frame");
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

        Heading("Tuning");

        if (ImGui.SliderFloat("Backface slack", ref cfg.BackfaceSlack, 0f, 0.5f)) Changed();
        ImGui.SameLine();
        Help("How far a region may turn away from the camera and still be drawn. Higher = " +
             "censors further past the silhouette edge.");

        if (ImGui.SliderInt("Hide after N frames", ref cfg.HideAfterFrames, 1, 30)) Changed();
        ImGui.SameLine();
        Help("Hiding is delayed by N frames; revealing is always instant.");

        if (cfg.Occlusion >= OcclusionMode.BackfaceAndWorld)
        {
            if (ImGui.SliderFloat("Ray epsilon (m)", ref cfg.RayEpsilon, 0.05f, 1f)) Changed();
            ImGui.SameLine();
            Help("Wall rays stop this far short of the region, so the character's own collision " +
                 "doesn't count as a wall in front of them.");
            if (ImGui.SliderInt("Rays per frame", ref cfg.RaysPerFrame, 0, 200)) Changed();
            ImGui.SameLine();
            Help("Most wall checks per frame, up to five per region. Regions left once they run " +
                 "out are drawn, to be safe. 0 = no wall checks.");
            if (ImGui.InputInt("Layer mask", ref cfg.RayLayerMask)) Changed();
            ImGui.SameLine();
            Help("Try 2147483647 if walls are not blocking.");
        }
    }

    // ================= debug =================

    private void DrawDebug()
    {
        DrawCost();

        Heading("Log");
        ImGui.TextWrapped($"Everything the plugin logs is also written to {Svc.Log.Path}, which keeps going after " +
                          "Dalamud's own log fills up.");
        if (ImGui.Button("Copy log path")) ImGui.SetClipboardText(Svc.Log.Path);
        ImGui.SameLine();
        if (ImGui.Button("Start the log over"))
        {
            Svc.Log.StartOver();
            Svc.Log.Information("[BoneCensor] Log started over from Lab > Debug.");
        }

        ImGui.SameLine();
        Help("Keeps what it had as bonecensor.old.log next to it and starts an empty file, so what " +
             "happens next is easy to find. It also starts over by itself at 20 MB.");

        Heading("Markers");
        if (ImGui.Checkbox("Show markers", ref own.DebugMarkers)) Changed();
        ImGui.SameLine();
        Help("Yellow = raw bone, green = offset point, blue line = body forward. " +
             "The ring around the offset point is green when drawn, red when suppressed.");

        if (ImGui.Checkbox("Show occlusion verdict next to markers", ref cfg.DebugShowReasonText))
            Changed();
        ImGui.SameLine();
        Help("Writes why each region was drawn or hidden next to its marker. The legend below " +
             "explains the words.");

        if (ImGui.Checkbox("Show your target's fitted skin points", ref cfg.ShowFitPoints)) Changed();
        ImGui.SameLine();
        Help("Cyan dots: the skin points an automatic fit measured on your target, posed on their live " +
             "skeleton; the cyan ring is the centre the region is drawn at. They should sit on the body " +
             "part and move with it.");

        if (ImGui.TreeNode("Marker legend"))
        {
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
            ImGui.TreePop();
        }

        Heading("Log");
        if (ImGui.Button("Log full diagnostics now")) occlusion.Diagnose();
        Tip("Writes the camera and occlusion state to the Dalamud log.");
        ImGui.SameLine();
        if (ImGui.Button("Camera only")) CameraInfo.Diagnose();
        Tip("Writes just the camera's state to the Dalamud log.");
        ImGui.SameLine();
        if (ImGui.Button("Recalibrate camera")) CameraInfo.Recalibrate();
        Tip("Looks for the game camera again.");
        ImGui.TextDisabled("Output goes to the Dalamud log: /xllog, or " +
                           "%AppData%\\XIVLauncher\\dalamud.log. Filter on 'BoneCensor'.");

        if (!Advanced)
        {
            MoreInAdvanced();
            return;
        }

        if (ImGui.Checkbox("Periodic summary in the log", ref cfg.DebugLogging)) Changed();
        ImGui.SameLine();
        Help("Writes a one-line occlusion summary to the Dalamud log every interval.");
        if (cfg.DebugLogging)
        {
            if (ImGui.SliderFloat("Interval (s)", ref cfg.DebugLogInterval, 0.25f, 30f)) Changed();
            ImGui.SameLine();
            Help("Seconds between summary lines.");
        }

        if (ImGui.Checkbox("Verbose per-region logging", ref cfg.DebugVerboseOcclusion)) Changed();
        ImGui.SameLine();
        Help("Capped at 8 lines per frame. Still very noisy - turn it off when done.");

        Heading("Model cache");
        ImGui.TextUnformatted($"Model geometry cache: {MeshExtents.CacheCount} entries");
        if (ImGui.Button("Clear geometry cache")) MeshExtents.ClearCache();
        ImGui.SameLine();
        Help("Forgets the parsed models, so they're read from the game again the next time " +
             "they're needed. Try it after changing mods.");

        if (ImGui.BeginChild("##geocache", new Vector2(0, 140), true))
            foreach (var (path, status) in MeshExtents.CacheEntries())
                ImGui.TextDisabled($"{System.IO.Path.GetFileName(path)} - {status}");

        ImGui.EndChild();

        if (ImGui.TreeNode("Bones present in the loaded models"))
        {
            foreach (var b in MeshExtents.KnownBones()) ImGui.TextDisabled(b);
            ImGui.TreePop();
        }

        Heading("Auto-fit tuning");
        ImGui.TextDisabled("How \"Auto-fit from model\" in the Regions tab measures. The defaults suit most bodies.");

        if (ImGui.Checkbox("Fit every character automatically", ref cfg.AutoFitEveryone)) Changed();
        ImGui.SameLine();
        Help("Fits the regions with \"Fit to each character\" on to every censored character's own model " +
             "as they come into range, a couple at a time, and again when their outfit changes. The fits " +
             "are kept in memory only. Off: every region uses its own Offset and Radius.");
        ImGui.TextDisabled($"{autoFit.Fitted} fitted now, {autoFit.Running} measuring");
        ImGui.TextDisabled($"Genitals read from the models of {genitals.Known} characters, {genitals.Running} reading");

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
        ImGui.SameLine();
        Help("A bone box covers everything weighted to the bone, so on big bones like the hips it " +
             "reaches too far. Boxes are pulled in by this factor.");
        if (ImGui.Checkbox("Fit by skin weights", ref cfg.FitUseWeights)) Changed();
        ImGui.SameLine();
        Help("Measures the vertices weighted to the region's bone. Off: only the spatial fallback " +
             "below is used, so keep that on.");
        if (ImGui.SliderFloat("Weight threshold", ref cfg.FitWeightThreshold, 0.01f, 1f)) Changed();
        ImGui.SameLine();
        Help("How much weight a vertex needs on the bone to be measured.");
        if (ImGui.Checkbox("Spatial fallback", ref cfg.FitSpatialFallback)) Changed();
        ImGui.SameLine();
        Help("When too few weighted vertices are found, measure every vertex near the bone instead, " +
             "within the gather radius.");
        if (ImGui.SliderFloat("Fit gather radius (m)", ref cfg.FitGatherRadius, 0.05f, 0.6f)) Changed();
        ImGui.SameLine();
        Help("How far from the bone the spatial search looks.");
        if (ImGui.SliderFloat("Fit cone (deg)", ref cfg.FitConeDegrees, 10f, 80f)) Changed();
        ImGui.SameLine();
        Help("Only vertices within this angle of the offset's direction are measured.");
        if (ImGui.SliderFloat("Fit percentile", ref cfg.FitPercentile, 0.5f, 1f)) Changed();
        ImGui.SameLine();
        Help("Which measured distance counts as the surface: 0.9 takes the one 90% of vertices " +
             "fall within, ignoring the farthest 10% as stray.");
        if (ImGui.SliderFloat("Fit padding", ref cfg.FitPadding, 1f, 1.5f)) Changed();
        ImGui.SameLine();
        Help("Grows the fitted radius by this factor, for a little margin.");

    }

    // ================= bone browser =================

    private void DrawBoneBrowser()
    {
        if (ImGui.Button("Open bone picker")) picker.IsOpen = true;
        ImGui.SameLine();
        Help("A window with the skeleton as a figure you can turn. The bone selected here is ringed in it.");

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

        if (labBone.Length > 0)
        {
            ImGui.TextUnformatted(labBone);
            var what = SkeletonView.Describe(labBone);
            if (what.Length > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(what);
            }

            // Straight into the rule open on the Regions tab.
            if (cfg.Rules.Find(r => r.Id == selectedRule) is { } rule && !Locked(ControlAreas.Regions))
            {
                if (ImGui.SmallButton($"Bone A of \"{RuleLabel(rule)}\"##labA")) SetBone(rule, labBone, false);
                ImGui.SameLine();
                if (ImGui.SmallButton($"Bone B of \"{RuleLabel(rule)}\"##labB")) SetBone(rule, labBone, true);
                ImGui.SameLine();
                Help("Sets the bone on the region selected in the Regions tab.");
            }
        }

        ImGui.InputText("Filter", ref boneFilter, 64);
        ImGui.SameLine();
        Help("Shows only bones whose name contains this. Click a bone to select it and copy its name, " +
             "for a region's Bone A or B; the bone picker rings it.");

        // Old ImGui.NET: BeginChild(id, size, bool border).
        if (ImGui.BeginChild("##bonelist", new Vector2(0, 320), true))
        {
            foreach (var (name, pos) in browse)
            {
                if (boneFilter.Length > 0 &&
                    !name.Contains(boneFilter, StringComparison.OrdinalIgnoreCase)) continue;

                if (ImGui.Selectable($"{name}   ({pos.Pos.X:F2}, {pos.Pos.Y:F2}, {pos.Pos.Z:F2})   " +
                                     $"s {pos.Scale.X:F2}/{pos.Scale.Y:F2}/{pos.Scale.Z:F2}", name == labBone))
                {
                    labBone = name;
                    ImGui.SetClipboardText(name);
                }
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

        var onGpu = GpuShapes.Enabled;
        if (ImGui.Checkbox("Draw pixelate, feathered boxes and noise on the GPU", ref onGpu)) GpuShapes.Enabled = onGpu;
        ImGui.SameLine();
        Help("Pixel shaders draw these as one quad a blob. Off, the CPU draws them as before; for " +
             "comparing the two. Not saved: it's on again next time the plugin loads.");
        ImGui.TextDisabled($"GPU shapes: {painter.GpuStatus}.");
        if (painter.HasUnder) ImGui.TextDisabled($"Under the UI: {painter.Under.Status}.");
        ImGui.TextDisabled($"Camera: {Projection.Source}.");

        if (Tracy.Running)
            ImGui.TextDisabled(Tracy.Connected
                                   ? "Tracy: profiler connected."
                                   : "Tracy: running; connect the profiler to 127.0.0.1.");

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
            Row("skipped, out of view", $"{s.OffScreen:0.#}");
            Row("regions painted", $"{s.Regions:0.#}");
            Row("pieces (blobs)", $"{s.Blobs:0.#}");
            Row("effect layers", $"{s.Layers:0.#}");
            Row("blur passes", $"{s.BlurPasses:0.#}");
            Row("pixelate quads", $"{s.PixelQuads:0}");
            Row("text draws", $"{s.TextDraws:0}");
            Row("covers past the region cap", $"{s.CapCovers:0.#}");
            ImGui.EndTable();
        }

        // Where the CPU time goes, slowest first; stages under 0.01 ms are left out.
        if (s.StageMs is { } stageMs && ImGui.BeginTable("##stages", 3, ImGuiTableFlags.SizingFixedFit))
        {
            var order = new int[stageMs.Length];
            for (var i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(order, (x, y) => stageMs[y].CompareTo(stageMs[x]));

            foreach (var i in order)
            {
                if (stageMs[i] < 0.01) continue;
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(FrameCost.StageNames[i]);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{stageMs[i]:0.00} ms");
                ImGui.TableNextColumn();
                ImGui.TextDisabled(s.AvgMs > 0 ? $"{stageMs[i] / s.AvgMs:P0}" : "");
            }

            ImGui.EndTable();
        }

        if (s.BudgetHitShare > 0)
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.3f, 1f),
                              $"The \"Max regions per frame\" cap ({cfg.MaxRegionsPerFrame}) was reached in " +
                              $"{s.BudgetHitShare:P0} of frames. " +
                              (cfg.CoverPastCap
                                  ? "Characters past it got a full-body blur instead of their regions. "
                                  : "Regions past it weren't drawn at all. ") +
                              "Raise it in the Scope tab (with Advanced settings on), or lower Max distance.");
    }
}
