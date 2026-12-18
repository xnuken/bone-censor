using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Accuracy (mesh cover, occlusion, auto-fit) and Debug (cost, markers, log, bones) tabs.
internal sealed partial class ConfigWindow
{
    // ================= coverage =================

    private void DrawCoverage()
    {
        PageNote("Mesh cover finds the skin under each region in the character's equipped models, poses it " +
                 "with their live skeleton, and censors wherever it lands on screen. It follows the real shape " +
                 "from any angle, where a fixed sphere can leave edges showing.");

        var mm = (int)cfg.MeshCover;
        if (ImGui.Combo("Mesh cover", ref mm, "Off\0Mesh + sphere (safest)\0Mesh only\0"))
        {
            cfg.MeshCover = (MeshCoverMode)mm;
            Changed();
        }

        Tip("Mesh + sphere draws both. Mesh only drops the sphere once the mesh cover is ready, " +
             "and falls back to it whenever the mesh can't be used.");

        if (ImGui.Checkbox("Leave arms in front visible", ref cfg.MeshCoverShowArms)) Changed();
        Tip("When an arm or hand passes in front of a region, the character's own or anyone's " +
             "within 3 m (you too, if you aren't censored), it's painted back over the censor from " +
             "the game's frame, so only the skin around it stays censored. Works with every layer. " +
             "Where the arm is, and whether it's in front, comes from the equipped models; the arm's " +
             "edge, a few pixels wide, stays censored, and nothing shows where something censored " +
             "could be in front of it. Copies the game frame every frame while an arm is shown, " +
             "like Pixelate.");

        if (ImGui.Checkbox("Leave legs in front visible", ref cfg.MeshCoverShowLegs)) Changed();
        Tip("The same for thighs, knees, shins and feet: a knee raised in front of the chest, a " +
            "leg crossed over. Only triangles wholly on a leg count, so where the thigh meets the " +
            "hips stays censored. A region on a leg doesn't show its own character's legs.");

        if (ImGui.Checkbox("Leave the head and hair in front visible", ref cfg.MeshCoverShowHead)) Changed();
        Tip("The same for the head, face, ears and hair: hair falling over the chest, a head " +
            "resting on someone. See-through strands at the hair's edge stay censored, since the " +
            "game doesn't draw them into its depth.");

        if (ImGui.Checkbox("Leave other people in front visible", ref cfg.MeshCoverShowOthers)) Changed();
        Tip("When someone else's body is in front of a region, standing between it and the camera, " +
            "it's painted back too, whichever part it is. What that person's own regions censor " +
            "stays censored, and someone with a whole-body layer, or covered whole, isn't shown. " +
            "Needs \"Draw under the game's UI\" (Targets tab).");
        if (cfg.MeshCoverShowOthers && !own.DrawUnderGameUi)
            Dim("Other people in front need \"Draw under the game's UI\" (Targets tab).");

        if (cfg.ShowsInFront() && Advanced)
        {
            if (cfg.FrontPartsOn() != FrontParts.None)
            {
                if (ImGui.Checkbox("Find what's in front on the CPU", ref cfg.ArmsOnCpu)) Changed();
                Tip("Drawing under the UI, arms, legs and the head are found on the GPU: kept wherever " +
                    "the game drew them at their own depth. That's much quicker, and needs no models of " +
                    "what's near each region. On, they're found on the CPU against those models instead, " +
                    "as on the overlay. Other people in front are always found on the GPU.");
            }

            if (!cfg.ArmsOnCpu || cfg.MeshCoverShowOthers)
            {
                var cm = cfg.ArmDepthMatch * 100f;
                if (Slider("Depth match in front (cm)", ref cm, 0.5f, 10f, Defaults.ArmDepthMatch * 100f, "%.1f"))
                {
                    cfg.ArmDepthMatch = cm / 100f;
                    Changed();
                }

                Tip("How far an arm (leg, head, someone else), as posed from its model, may be from what " +
                    "the game drew there and still count as on screen. Too low and parts of it stay " +
                    "censored; too high and skin just behind it, where it rests on the body, can show.");

                if (Slider("Edge kept censored in front (px)", ref cfg.ArmEdge, 0f, 16f, Defaults.ArmEdge, "%.0f")) Changed();
                Tip("How far in from the edge of what's shown the censor still covers, for where the " +
                    "posed model is a little off from the real one.");
            }
        }

        if (Advanced)
        {
            if (Slider("Skin search radius (x region radius)", ref cfg.MeshSelectScale, 0.8f, 3f, Defaults.MeshSelectScale)) Changed();
            Tip("How far from the region centre skin still counts as part of the region. " +
                 "Raise it if edges of the area show; lower it if the cover spreads too far.");

            if (Slider("Cover padding (m)", ref cfg.MeshCoverPadding, 0f, 0.06f, Defaults.MeshCoverPadding)) Changed();
            Tip("Extra margin around the skin the cover finds, in metres.");
        }

        Heading("Clothing");

        if (ImGui.Checkbox("Skip regions covered by clothing", ref cfg.SkipClothedRegions)) Changed();
        Tip("Probes each region with rays against the equipped models and checks the shader of " +
             "whatever each ray hits first. A region is only skipped when every body piece decoded, " +
             "at least 80% of the rays that meet the body hit visible opaque cloth, and almost none hit " +
             "skin. Rays that miss the body don't count. Glass and " +
             "stocking shaders count as see-through. Anything uncertain is still censored.");

        if (cfg.SkipClothedRegions && Advanced)
        {
            if (Slider("Skin rays tolerated (of 25)", ref cfg.ClothedSkinTolerance, 0, 6, Defaults.ClothedSkinTolerance)) Changed();
            Tip("Each region is probed with 25 rays, straight on and from four tilted angles. " +
                 "A hem right at the edge catches a few of them on bare skin; this many are still " +
                 "allowed. Vanilla smallclothes need about 3. 0 is strictest.");
        }

        if (cfg.SkipClothedRegions)
            Warning("Lace or alpha-cut textures on ordinary cloth shaders look opaque to this " +
                    "check. Leave it off if you need certainty.");

        MoreInAdvanced();
        Heading("On your target");

        if (Svc.Targets.Target is not ICharacter tgt)
        {
            Dim("Target a character to see what mesh cover finds on them.");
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
            Dim("No regions built yet. They build once the target is in range " +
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

        Tip("Skips drawing regions you couldn't see anyway. Facing: regions turned away from the " +
             "camera. Walls: regions behind world geometry. Characters: regions behind other " +
             "characters (never you). Off draws every region.");

        if (cfg.Occlusion != OcclusionMode.Off)
            Warning("Occlusion is best-effort, not a guarantee. It can't see clothing, hair, or the character's " +
                    "own limbs. Every uncertain case falls back to censoring. Use Off if you need certainty.");

        Heading("Camera");

        // ---- camera health, the single most useful readout here ----
        var p = ThemeStyle.P;
        var ok = CameraInfo.Calibrated;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(ok ? p.Live : p.Bad, ok ? $"Found ({CameraInfo.Mode})" : "Not found");
        if (!ok) Tip(CameraInfo.Status);
        ImGui.SameLine();
        if (ImGui.Button("Recalibrate camera")) CameraInfo.Recalibrate();
        Tip("Looks for the game camera again. Try it if the camera shows as not found.");

        if (!ok)
            Warning("While the camera can't be found, every region is censored and no occlusion test runs.");

        if (ok && Advanced)
        {
            var at = CameraInfo.Last;
            var me = Svc.Objects.LocalPlayer;
            var dist = me == null ? float.NaN : Vector3.Distance(at, me.Position);
            Dim($"At ({at.X:F2}, {at.Y:F2}, {at.Z:F2}), {dist:F2} m from you. " +
                               $"Read {CameraInfo.Successes} of {CameraInfo.Attempts} times.");
        }

        if (Advanced) DrawOcclusionTuning();
        MoreInAdvanced();
    }

    private void DrawOcclusionTuning()
    {
        // ---- live per-frame counters ----
        var s = occlusion.Frame.Tested > 0 ? occlusion.Frame : occlusion.Prev;

        Heading("This frame");
        if (ImGui.BeginTable("##occstats", 2, ImGuiTableFlags.SizingFixedFit))
        {
            Row("Regions tested", s.Tested);
            Row("Drawn (censored)", s.Drawn);
            Row("Hidden", s.Hidden);
            Row("  No camera", s.NoCamera);
            Row("  Backface", s.Backface);
            Row("  Behind wall", s.WorldBlocked);
            Row("  Behind actor", s.ActorBlocked);
            Row("  Ray budget out", s.BudgetOut);
            Row("  Awaiting hide delay", s.Pending);
            Row("Rays cast", s.RaysCast);
            Row("Rays that hit", s.RayHits);
            ImGui.EndTable();
        }

        Heading("Tuning");

        if (Slider("Backface slack", ref cfg.BackfaceSlack, 0f, 0.5f, Defaults.BackfaceSlack)) Changed();
        Tip("How far a region may turn away from the camera and still be drawn. Higher = " +
             "censors further past the silhouette edge.");

        if (Slider("Hide after N frames", ref cfg.HideAfterFrames, 1, 30, Defaults.HideAfterFrames)) Changed();
        Tip("Hiding is delayed by N frames; revealing is always instant.");

        if (cfg.Occlusion >= OcclusionMode.BackfaceAndWorld)
        {
            if (Slider("Ray epsilon (m)", ref cfg.RayEpsilon, 0.05f, 1f, Defaults.RayEpsilon)) Changed();
            Tip("Wall rays stop this far short of the region, so the character's own collision " +
                 "doesn't count as a wall in front of them.");
            if (Slider("Rays per frame", ref cfg.RaysPerFrame, 0, 200, Defaults.RaysPerFrame)) Changed();
            Tip("Most wall checks per frame, up to five per region. Regions left once they run " +
                 "out are drawn, to be safe. 0 = no wall checks.");
            if (ImGui.InputInt("Layer mask", ref cfg.RayLayerMask)) Changed();
            Tip("Try 2147483647 if walls are not blocking.");
        }
    }

    // ================= auto-fit =================

    /// Accuracy > Auto-fit: fitting regions to each body, and how fits measure.
    private void DrawAutoFit()
    {
        PageNote("Auto-fit measures where a body's skin sits around each region's bone and sizes the region to " +
                 "it. \"Auto-fit from model\" on a region does it once for your target; this does it for everyone.");

        if (ImGui.Checkbox("Fit every character automatically", ref cfg.AutoFitEveryone)) Changed();
        Tip("Fits the regions with \"Fit to each character\" on to every censored character's own model " +
            "as they come into range, a couple at a time, and again when their outfit changes. The fits " +
            "are kept in memory only. Off: every region uses its own Offset and Radius.");
        Dim($"{autoFit.Fitted} fitted now, {autoFit.Running} measuring. " +
                           $"Genitals read from {genitals.Known} characters' models, {genitals.Running} reading.");

        if (!Advanced)
        {
            MoreInAdvanced();
            return;
        }

        Heading("How fits measure");
        ImGui.TextDisabled("The defaults suit most bodies.");
        var fs = (int)cfg.FitSource;
        if (ImGui.Combo("Fit source", ref fs, "Auto\0Bone bounding box\0Mesh vertices\0"))
        {
            cfg.FitSource = (FitSource)fs;
            Changed();
        }

        Tip("Bone boxes ship inside every model and always parse. Vertices are tighter " +
             "but not every file decodes.");

        if (Slider("Box shrink", ref cfg.FitBoxShrink, 0.2f, 1f, Defaults.FitBoxShrink)) Changed();
        Tip("A bone box covers everything weighted to the bone, so on big bones like the hips it " +
             "reaches too far. Boxes are pulled in by this factor.");
        if (ImGui.Checkbox("Fit by skin weights", ref cfg.FitUseWeights)) Changed();
        Tip("Measures the vertices weighted to the region's bone. Off: only the spatial fallback " +
             "below is used, so keep that on.");
        if (Slider("Weight threshold", ref cfg.FitWeightThreshold, 0.01f, 1f, Defaults.FitWeightThreshold)) Changed();
        Tip("How much weight a vertex needs on the bone to be measured.");
        if (ImGui.Checkbox("Spatial fallback", ref cfg.FitSpatialFallback)) Changed();
        Tip("When too few weighted vertices are found, measure every vertex near the bone instead, " +
             "within the gather radius.");
        if (Slider("Fit gather radius (m)", ref cfg.FitGatherRadius, 0.05f, 0.6f, Defaults.FitGatherRadius)) Changed();
        Tip("How far from the bone the spatial search looks.");
        if (Slider("Fit cone (deg)", ref cfg.FitConeDegrees, 10f, 80f, Defaults.FitConeDegrees)) Changed();
        Tip("Only vertices within this angle of the offset's direction are measured.");
        if (Slider("Fit percentile", ref cfg.FitPercentile, 0.5f, 1f, Defaults.FitPercentile)) Changed();
        Tip("Which measured distance counts as the surface: 0.9 takes the one 90% of vertices " +
             "fall within, ignoring the farthest 10% as stray.");
        if (Slider("Fit padding", ref cfg.FitPadding, 1f, 1.5f, Defaults.FitPadding)) Changed();
        Tip("Grows the fitted radius by this factor, for a little margin.");
    }

    // ================= debug =================

    private void DrawDebug()
    {
        DrawCost();

        Heading("Markers");
        if (ImGui.Checkbox("Show markers", ref own.DebugMarkers)) Changed();
        Tip("Yellow = raw bone, green = offset point, blue line = body forward. " +
            "The ring around the offset point is green when drawn, red when suppressed.");

        if (ImGui.Checkbox("Show occlusion verdict next to markers", ref cfg.DebugShowReasonText))
            Changed();
        Tip("Writes why each region was drawn or hidden next to its marker. The legend below " +
            "explains the words.");

        if (ImGui.Checkbox("Show your target's fitted skin points", ref cfg.ShowFitPoints)) Changed();
        Tip("Cyan dots: the skin points an automatic fit measured on your target, posed on their live " +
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
        ImGui.PushStyleColor(ImGuiCol.Text, ThemeStyle.P.Paper2);
        ImGui.TextWrapped("The plugin writes to Dalamud's log (/xllog, filter on BoneCensor) and to its own file, " +
                          "which keeps going after Dalamud's fills up: " + Svc.Log.Path);
        ImGui.PopStyleColor();
        if (ImGui.Button("Copy log path")) ImGui.SetClipboardText(Svc.Log.Path);
        ImGui.SameLine();
        if (ImGui.Button("Start the log over"))
        {
            Svc.Log.StartOver();
            Svc.Log.Information("[BoneCensor] Log started over from the Debug tab.");
        }

        Tip("Keeps what it had as bonecensor.old.log next to it and starts an empty file, so what " +
            "happens next is easy to find. It also starts over by itself at 20 MB.");
        ImGui.SameLine();
        if (ImGui.Button("Log full diagnostics")) occlusion.Diagnose();
        Tip("Writes the camera and occlusion state to the log.");
        ImGui.SameLine();
        if (ImGui.Button("Camera only")) CameraInfo.Diagnose();
        Tip("Writes just the camera's state to the log.");

        if (Advanced)
        {
            if (ImGui.Checkbox("Periodic summary in the log", ref cfg.DebugLogging)) Changed();
            Tip("Writes a one-line occlusion summary to the log every interval.");
            if (cfg.DebugLogging)
            {
                if (Slider("Interval (s)", ref cfg.DebugLogInterval, 0.25f, 30f, Defaults.DebugLogInterval)) Changed();
                Tip("Seconds between summary lines.");
            }

            if (ImGui.Checkbox("Verbose per-region logging", ref cfg.DebugVerboseOcclusion)) Changed();
            Tip("Capped at 8 lines per frame. Still very noisy - turn it off when done.");

            Heading("Model cache");
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"{MeshExtents.CacheCount} models parsed");
            ImGui.SameLine();
            if (ImGui.Button("Clear")) MeshExtents.ClearCache();
            Tip("Forgets the parsed models, so they're read from the game again the next time " +
                "they're needed. Try it after changing mods.");

            if (ImGui.BeginChild("##geocache", new Vector2(0, Px(140f)), true))
                foreach (var (path, status) in MeshExtents.CacheEntries())
                    ImGui.TextDisabled($"{System.IO.Path.GetFileName(path)} - {status}");

            ImGui.EndChild();

            if (ImGui.TreeNode("Bones present in the loaded models"))
            {
                foreach (var b in MeshExtents.KnownBones()) ImGui.TextDisabled(b);
                ImGui.TreePop();
            }
        }

        Heading("Your target's bones");
        DrawBoneBrowser();
        MoreInAdvanced();
    }

    // ================= bone browser =================

    private void DrawBoneBrowser()
    {
        if (ImGui.Button("Open bone picker")) picker.IsOpen = true;
        Tip("A window with the skeleton as a figure you can turn. The bone selected here is ringed in it.");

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
                Tip("Sets the bone on the region selected in the Regions tab.");
            }
        }

        ImGui.InputText("Filter", ref boneFilter, 64);
        Tip("Shows only bones whose name contains this. Click a bone to select it and copy its name, " +
             "for a region's Bone A or B; the bone picker rings it.");

        // Old ImGui.NET: BeginChild(id, size, bool border).
        if (ImGui.BeginChild("##bonelist", new Vector2(0, Px(320f)), true))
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
        Heading("Cost");
        Tip("Averaged over the last second. CPU time is what building the censor's drawing takes each frame, " +
            "and it's the part measured here. The graphics card's share isn't measured; blur passes and " +
            "pixelate quads are most of it. Smooth pixelation draws four quads per cell, and feathered blur " +
            "two to four passes. The settings window's previews aren't counted.");

        var s = cost.Last;
        if (s.Frames == 0)
        {
            ImGui.TextDisabled(cfg.Enabled ? "Measuring..." : "Censoring is off.");
        }
        else if (ImGui.BeginTable("##cost", 3, ImGuiTableFlags.SizingFixedFit))
        {
            Row("CPU time per frame", $"{s.AvgMs:0.00} ms", $"worst {s.MaxMs:0.00} ms");
            Row("Characters censored", $"{s.Characters:0.#}");
            Row("Skipped, out of view", $"{s.OffScreen:0.#}");
            Row("Regions painted", $"{s.Regions:0.#}");
            Row("Pieces (blobs)", $"{s.Blobs:0.#}");
            Row("Effect layers", $"{s.Layers:0.#}");
            Row("Blur passes", $"{s.BlurPasses:0.#}");
            Row("Pixelate quads", $"{s.PixelQuads:0}");
            Row("Text draws", $"{s.TextDraws:0}");
            Row("Covers past the region cap", $"{s.CapCovers:0.#}");

            // Where the CPU time goes, slowest first; stages under 0.01 ms are left out.
            if (s.StageMs is { } stageMs)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.Spacing();
                ImGui.TextDisabled("Where the CPU time goes");

                var order = new int[stageMs.Length];
                for (var i = 0; i < order.Length; i++) order[i] = i;
                Array.Sort(order, (x, y) => stageMs[y].CompareTo(stageMs[x]));

                foreach (var i in order)
                {
                    if (stageMs[i] < 0.01) continue;
                    Row(char.ToUpperInvariant(FrameCost.StageNames[i][0]) + FrameCost.StageNames[i][1..], $"{stageMs[i]:0.00} ms", s.AvgMs > 0 ? $"{stageMs[i] / s.AvgMs:P0}" : "");
                }
            }

            ImGui.EndTable();
        }

        if (s.Frames > 0 && s.BudgetHitShare > 0)
            Warning($"The \"Max regions per frame\" cap ({cfg.MaxRegionsPerFrame}) was reached in " +
                    $"{s.BudgetHitShare:P0} of frames. " +
                    (cfg.CoverPastCap
                        ? "Characters past it got a full-body blur instead of their regions. "
                        : "Regions past it weren't drawn at all. ") +
                    "Raise it in the Scope tab (with Advanced settings on), or lower Max distance.");

        Heading("Renderer");
        var onGpu = GpuShapes.Enabled;
        if (ImGui.Checkbox("Draw layers on the GPU", ref onGpu)) GpuShapes.Enabled = onGpu;
        Tip("Pixelate, the image effects, noise, bars, glitch, Mosaic's grid, feathered boxes and " +
            "the grain on blurs are drawn by pixel shaders, one quad a blob. Off, the CPU draws " +
            "them as before (image effects as pixelate; blur grain holds still); for comparing " +
            "the two. Not saved: it's on again next time the plugin loads.");
        ImGui.TextDisabled($"GPU shapes: {painter.GpuStatus}.");
        if (painter.HasUnder)
        {
            ImGui.TextDisabled($"Under the UI: {painter.Under.Status}.");
            if (cfg.FrontPartsOn() != FrontParts.None && !cfg.ArmsOnCpu || cfg.MeshCoverShowOthers)
            {
                ImGui.TextDisabled($"Arms in front: {painter.Under.ArmStatus}.");
                ImGui.TextDisabled($"Arms recorded: {painter.Under.ArmRecorded}.");
                if (ImGui.Checkbox("Arms: show the depth test", ref cfg.ArmsDebugView)) Changed();
                Tip("Draws the arms over the frame, coloured by what the depth test finds: green where " +
                    "the arm is what the game drew (it shows), blue where the game drew something farther " +
                    "back, red where something is in front, yellow where no depth was read.");
                if (ImGui.Checkbox("Arms: compare with the game's ViewPosition", ref cfg.ArmsReadViewPosition)) Changed();
                Tip("Which of the game's textures the arms are compared with: its depth buffer (off), " +
                    "or its view-space positions (on). For finding out which one is right where the " +
                    "censor draws; if arms only show with one of them, that's the one.");
            }
        }
        ImGui.TextDisabled($"Camera: {Projection.Source}.");

        if (Tracy.Running)
            ImGui.TextDisabled(Tracy.Connected
                                   ? "Tracy: profiler connected."
                                   : "Tracy: running; connect the profiler to 127.0.0.1.");
    }

    /// A row of a three-column readout: the name, its value, and a quieter note.
    private static void Row(string label, string value, string note)
    {
        Row(label, value);
        ImGui.TableNextColumn();
        // Not Dim: wrapped text squeezes an auto-sized column to one letter a line.
        if (note.Length > 0) ImGui.TextDisabled(note);
    }
}
