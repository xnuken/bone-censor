using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;                 // newer projects: using Dalamud.Bindings.ImGui;

namespace BoneCensor;

internal sealed class ConfigWindow : Window
{
    private readonly Configuration cfg;
    private readonly Occlusion occlusion;
    private readonly Dictionary<string, BoneXf> browse = new(256, StringComparer.Ordinal);
    private string fitNote = string.Empty;
    private string boneFilter = string.Empty;
    private string nameInput = string.Empty;
    private string fitDetail = string.Empty;

    private static readonly (string Label, TargetFilter Value)[] FilterOptions =
    {
        ("Everyone",                             TargetFilter.Everyone),
        ("Everyone but me",                      TargetFilter.EveryoneButMe),
        ("Whitelist (only names below)",         TargetFilter.Whitelist),
        ("Blacklist (everyone but names below)", TargetFilter.Blacklist),
    };

    public ConfigWindow(Configuration cfg, Occlusion occlusion) : base("BoneCensor###bonecensor")
    {
        this.cfg = cfg;
        this.occlusion = occlusion;
        Size = new Vector2(600, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        if (ImGui.Checkbox("Enabled", ref cfg.Enabled)) cfg.Save();
        ImGui.SameLine();
        if (ImGui.Checkbox("Debug markers", ref cfg.DebugMarkers)) cfg.Save();

        if (!ImGui.BeginTabBar("##tabs")) return;

        if (ImGui.BeginTabItem("Targets"))   { DrawTargets();     ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Rules"))     { DrawRules();       ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Style"))     { DrawStyle();       ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Occlusion")) { DrawOcclusion();   ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Bodies"))    { DrawBodies();      ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Bones"))     { DrawBoneBrowser(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Debug"))     { DrawDebug();       ImGui.EndTabItem(); }

        ImGui.EndTabBar();
    }

    // ================= targets =================

    private void DrawTargets()
    {
        var idx = Array.FindIndex(FilterOptions, o => o.Value == cfg.Filter);
        if (idx < 0) idx = 0;

        if (ImGui.BeginCombo("Who to censor", FilterOptions[idx].Label))
        {
            for (var i = 0; i < FilterOptions.Length; i++)
            {
                if (!ImGui.Selectable(FilterOptions[i].Label, i == idx)) continue;
                cfg.Filter = FilterOptions[i].Value;
                cfg.Save();
            }

            ImGui.EndCombo();
        }

        if (ImGui.Checkbox("Also censor myself", ref cfg.CensorSelf)) cfg.Save();
        ImGui.SameLine();
        Help("Required for any self-censoring: yourself is rejected before the filter runs.");

        if (cfg.Filter is TargetFilter.Whitelist or TargetFilter.Blacklist)
            DrawNameList();

        ImGui.Separator();

        if (ImGui.SliderFloat("Max distance (m)", ref cfg.MaxDistance, 2f, 60f)) cfg.Save();
        if (ImGui.SliderInt("Max regions per frame", ref cfg.MaxRegionsPerFrame, 4, 256)) cfg.Save();
        ImGui.SameLine();
        Help("Hard cap on blobs drawn per frame. Lower this first if crowded zones stutter.");

        ImGui.Separator();

        if (ImGui.Checkbox("Cover whole body if the skeleton can't be read", ref cfg.FailSafeFullBody))
            cfg.Save();
        if (ImGui.Checkbox("Disable during cutscenes", ref cfg.DisableInCutscene)) cfg.Save();
        if (ImGui.Checkbox("Disable in group pose", ref cfg.DisableInGpose)) cfg.Save();
    }

    private void DrawNameList()
    {
        ImGui.Separator();
        ImGui.TextDisabled($"{cfg.NameList.Count} name(s) - matching is case sensitive");

        if (Svc.Targets.Target is ICharacter tgt)
        {
            var tn = tgt.Name.TextValue;
            if (ImGui.Button($"Add target: {tn}") && !cfg.NameList.Contains(tn))
            {
                cfg.NameList.Add(tn);
                cfg.Save();
            }
        }
        else
        {
            ImGui.TextDisabled("Target a character to add it quickly.");
        }

        ImGui.SetNextItemWidth(240f);
        ImGui.InputText("##nameinput", ref nameInput, 64);
        ImGui.SameLine();

        if (ImGui.Button("Add") && nameInput.Trim().Length > 0)
        {
            var n = nameInput.Trim();
            if (!cfg.NameList.Contains(n))
            {
                cfg.NameList.Add(n);
                cfg.Save();
            }

            nameInput = string.Empty;
        }

        string? remove = null;
        foreach (var n in cfg.NameList)
        {
            ImGui.TextUnformatted(n);
            ImGui.SameLine();
            if (ImGui.SmallButton($"x##nm{n}")) remove = n;
        }

        // Deferred: mutating the list inside its own foreach throws.
        if (remove != null)
        {
            cfg.NameList.Remove(remove);
            cfg.Save();
        }
    }

    // ================= rules =================

    private void DrawRules()
    {
        if (ImGui.Button("Add rule"))
        {
            cfg.Rules.Add(new CensorRule());
            cfg.Save();
        }

        ImGui.Separator();

        int? deleteAt = null;

        for (var ri = 0; ri < cfg.Rules.Count; ri++)
        {
            var rule = cfg.Rules[ri];
            ImGui.PushID(ri);

            if (ImGui.CollapsingHeader($"{rule.Name}###hdr{ri}"))
            {
                if (ImGui.Checkbox("Enabled", ref rule.Enabled)) cfg.Save();
                ImGui.SameLine();
                if (ImGui.Button("Delete")) deleteAt = ri;

                if (ImGui.InputText("Name", ref rule.Name, 64)) cfg.Save();

                // ---- placement ----
                ImGui.Separator();

                if (ImGui.InputText("Bone A", ref rule.BoneA, 64)) cfg.Save();
                if (ImGui.InputText("Bone B (optional, makes a capsule)", ref rule.BoneB, 64)) cfg.Save();

                var sp = (int)rule.Space;
                if (ImGui.Combo("Offset space", ref sp, "World\0Body frame\0Bone local\0"))
                {
                    rule.Space = (OffsetSpace)sp;
                    cfg.Save();
                }

                if (ImGui.DragFloat3("Offset", ref rule.Offset, 0.005f)) cfg.Save();
                if (ImGui.DragFloat("Radius", ref rule.Radius, 0.002f, 0.01f, 1f)) cfg.Save();

                if (ImGui.Checkbox("Scale with bone", ref rule.ScaleWithBone)) cfg.Save();
                ImGui.SameLine();
                Help("Follows the bone's live scale, which already includes Customize+.");

                if (ImGui.Checkbox("Mirror X on _r bones", ref rule.MirrorRight)) cfg.Save();

                if (ImGui.SliderFloat("Bust sensitivity", ref rule.BustSensitivity, 0f, 1f)) cfg.Save();
                ImGui.SameLine();
                Help("Scales the offset by the vanilla bust slider. ~0.4 on chest rules, 0 elsewhere.");

                if (rule.Space != OffsetSpace.World)
                {
                    ImGui.TextDisabled("Occlusion needs a non-zero offset to derive a surface normal.");
                }
                else
                {
                    ImGui.TextDisabled("World space: the backface test falls back to body-forward.");
                }

                // ---- appearance ----
                ImGui.Separator();

                var mode = (int)rule.Mode;
                if (ImGui.Combo("Mode", ref mode, "Blur\0Mosaic\0Solid\0Sticker\0"))
                {
                    rule.Mode = (CensorMode)mode;
                    cfg.Save();
                }

                if (rule.Mode == CensorMode.Sticker)
                {
                    if (ImGui.InputText("Sticker PNG path", ref rule.StickerPath, 260)) cfg.Save();
                    if (rule.StickerPath.Length > 0 && !System.IO.File.Exists(rule.StickerPath))
                        ImGui.TextDisabled("File not found - will fall back to the solid colour.");
                }

                // ---- auto-fit from the character's mesh ----
                ImGui.Separator();

                if (Svc.Targets.Target is ICharacter fitTgt)
                {
                    if (ImGui.Button("Auto-fit from model"))
                    {
                        var fit = MeshExtents.Fit(fitTgt, rule, cfg);
                        fitNote = fit.Note;
                        fitDetail = fit.Detail;

                        if (fit.Ok)
                        {
                            rule.Space = OffsetSpace.BoneLocal;
                            rule.Offset = fit.LocalOffset;
                            rule.Radius = fit.Radius;
                            cfg.Save();
                        }
                    }

                    ImGui.SameLine();
                    Help("Finds the vertices skinned to this bone, measures how far they reach " +
                         "along the current offset direction, and rewrites Offset and Radius in " +
                         "bone-local space. Stand in a neutral pose. First press parses every " +
                         "equipped model, so it may take a moment.");

                    if (fitNote.Length > 0) ImGui.TextWrapped(fitNote);
                    if (fitDetail.Length > 0) ImGui.TextDisabled(fitDetail);
                }
                else
                {
                    ImGui.TextDisabled("Target a character to auto-fit from their mesh.");
                }


                // ---- per-race offset overrides ----
                ImGui.Separator();

                if (Svc.Targets.Target is ICharacter tgt)
                {
                    var t = CharacterTraits.Read(tgt);
                    if (t.Valid)
                    {
                        if (ImGui.Button($"Save offset for {t.Mask} ({t.Key})"))
                        {
                            rule.Overrides[t.Key] = rule.Offset;
                            cfg.Save();
                        }

                        if (rule.Overrides.ContainsKey(t.Key))
                        {
                            ImGui.SameLine();
                            if (ImGui.Button("Clear override"))
                            {
                                rule.Overrides.Remove(t.Key);
                                cfg.Save();
                            }
                        }
                    }
                    else
                    {
                        ImGui.TextDisabled("Target's appearance can't be read.");
                    }
                }
                else
                {
                    ImGui.TextDisabled("Target a character to save a race-specific offset.");
                }

                if (rule.Overrides.Count > 0 &&
                    ImGui.TreeNode($"Overrides ({rule.Overrides.Count})##ov{ri}"))
                {
                    string? removeKey = null;
                    foreach (var (k, v) in rule.Overrides)
                    {
                        ImGui.TextUnformatted($"{k}  ->  ({v.X:F3}, {v.Y:F3}, {v.Z:F3})");
                        ImGui.SameLine();
                        if (ImGui.SmallButton($"x##{ri}{k}")) removeKey = k;
                    }

                    if (removeKey != null)
                    {
                        rule.Overrides.Remove(removeKey);
                        cfg.Save();
                    }

                    ImGui.TreePop();
                }
            }

            ImGui.PopID();
        }

        if (deleteAt is { } d)
        {
            cfg.Rules.RemoveAt(d);
            cfg.Save();
        }
    }

    // ================= style =================

    private void DrawStyle()
    {
        ImGui.TextDisabled("Each rule picks its own mode. These are the shared paint settings.");
        ImGui.Separator();

        if (ImGui.SliderFloat("Blur strength", ref cfg.BlurStrength, 0.5f, 16f)) cfg.Save();
        ImGui.SameLine();
        Help("Dalamud's own default is 1.5. Mosaic mode clamps this to at least 4.");

        if (ImGui.ColorEdit4("Tint", ref cfg.Tint)) cfg.Save();
        ImGui.SameLine();
        Help("Laid over blurred and mosaic regions. Alpha 0 = no tint.");

        if (ImGui.SliderFloat("Noise opacity", ref cfg.NoiseOpacity, 0f, 1f)) cfg.Save();
        ImGui.SameLine();
        Help("Grain over the blur, hides banding. Dalamud's default is 0.17.");

        ImGui.Separator();

        var solid = ImGui.ColorConvertU32ToFloat4(cfg.SolidColor);
        if (ImGui.ColorEdit4("Solid colour", ref solid))
        {
            cfg.SolidColor = ImGui.ColorConvertFloat4ToU32(solid);
            cfg.Save();
        }

        ImGui.SameLine();
        Help("Used by Solid mode, and as the fallback when a sticker won't load.");

        ImGui.Separator();

        if (ImGui.SliderFloat("Mosaic cell (px)", ref cfg.MosaicCell, 3f, 48f)) cfg.Save();
        if (ImGui.SliderFloat("Mosaic grid alpha", ref cfg.MosaicGridAlpha, 0f, 1f)) cfg.Save();
    }

    // ================= occlusion =================

    private void DrawOcclusion()
    {
        var om = (int)cfg.Occlusion;
        if (ImGui.Combo("Mode", ref om,
            "Off (always censor)\0Facing only\0Facing + walls\0Facing + walls + characters\0"))
        {
            cfg.Occlusion = (OcclusionMode)om;
            cfg.Save();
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

        if (ImGui.SliderFloat("Backface slack", ref cfg.BackfaceSlack, 0f, 0.5f)) cfg.Save();
        ImGui.SameLine();
        Help("Higher = censors further past the silhouette edge.");

        if (ImGui.SliderInt("Hide after N frames", ref cfg.HideAfterFrames, 1, 30)) cfg.Save();
        ImGui.SameLine();
        Help("Hiding is delayed by N frames; revealing is always instant.");

        if (cfg.Occlusion >= OcclusionMode.BackfaceAndWorld)
        {
            if (ImGui.SliderFloat("Ray epsilon (m)", ref cfg.RayEpsilon, 0.05f, 1f)) cfg.Save();
            if (ImGui.SliderInt("Rays per frame", ref cfg.RaysPerFrame, 0, 200)) cfg.Save();
            if (ImGui.InputInt("Layer mask", ref cfg.RayLayerMask)) cfg.Save();
            ImGui.SameLine();
            Help("Try 2147483647 if walls are not blocking.");
        }

        ImGui.Separator();
        ImGui.TextWrapped("Occlusion is best-effort, not a guarantee. It cannot see clothing, " +
                          "hair, or the character's own limbs. Every uncertain case falls back " +
                          "to censoring. Use 'Off' if you need maximum reliability.");
    }

    private static void Row(string label, int value)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value.ToString());
    }

    // ================= debug =================

    private void DrawDebug()
    {
        if (ImGui.Checkbox("On-screen markers", ref cfg.DebugMarkers)) cfg.Save();
        ImGui.SameLine();
        Help("Yellow = raw bone, green = offset point, red line = body forward. " +
             "The ring around the offset point is green when drawn, red when suppressed.");

        if (ImGui.Checkbox("Show occlusion verdict next to markers", ref cfg.DebugShowReasonText))
            cfg.Save();

        ImGui.Separator();

        if (ImGui.Checkbox("Periodic summary in the log", ref cfg.DebugLogging)) cfg.Save();
        if (cfg.DebugLogging)
        {
            if (ImGui.SliderFloat("Interval (s)", ref cfg.DebugLogInterval, 0.25f, 30f)) cfg.Save();
        }

        if (ImGui.Checkbox("Verbose per-region logging", ref cfg.DebugVerboseOcclusion)) cfg.Save();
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
        ImGui.Separator();
        ImGui.TextUnformatted($"Model geometry cache: {MeshExtents.CacheCount} entries");
        if (ImGui.Button("Clear geometry cache")) MeshExtents.ClearCache();

        if (ImGui.BeginChild("##geocache", new Vector2(0, 120), true))
            foreach (var (path, status) in MeshExtents.CacheEntries())
                ImGui.TextDisabled($"{System.IO.Path.GetFileName(path)} - {status}");

        ImGui.EndChild();

        if (ImGui.TreeNode("Bones the loaded meshes are skinned to"))
        {
            foreach (var b in MeshExtents.KnownBones()) ImGui.TextDisabled(b);
            ImGui.TreePop();
        }

        ImGui.Separator();

        if (ImGui.Checkbox("Fit by skin weights", ref cfg.FitUseWeights)) cfg.Save();
        ImGui.SameLine();
        Help("Off falls back to the purely spatial cone, which also picks up " +
             "neighbouring geometry.");

        if (ImGui.SliderFloat("Weight threshold", ref cfg.FitWeightThreshold, 0.01f, 1f)) cfg.Save();
        if (ImGui.Checkbox("Spatial fallback", ref cfg.FitSpatialFallback)) cfg.Save();
        if (ImGui.SliderFloat("Fit gather radius (m)", ref cfg.FitGatherRadius, 0.05f, 0.6f)) cfg.Save();
        if (ImGui.SliderFloat("Fit cone (deg)", ref cfg.FitConeDegrees, 10f, 80f)) cfg.Save();
        if (ImGui.SliderFloat("Fit percentile", ref cfg.FitPercentile, 0.5f, 1f)) cfg.Save();
        if (ImGui.SliderFloat("Fit padding", ref cfg.FitPadding, 1f, 1.5f)) cfg.Save();

    }

    // ================= bodies =================

    private void DrawBodies()
    {
        foreach (RaceMask r in Enum.GetValues<RaceMask>())
        {
            if (r is RaceMask.None or RaceMask.All) continue;

            var on = (cfg.Races & r) != 0;
            if (!ImGui.Checkbox(r.ToString(), ref on)) continue;

            cfg.Races = on ? cfg.Races | r : cfg.Races & ~r;
            cfg.Save();
        }

        ImGui.Separator();

        var g = (int)cfg.Gender;
        if (ImGui.Combo("Body type", ref g, "Any\0Masculine only\0Feminine only\0"))
        {
            cfg.Gender = (GenderFilter)g;
            cfg.Save();
        }

        var mb = (int)cfg.MinBust;
        if (ImGui.SliderInt("Minimum bust slider", ref mb, 0, 100))
        {
            cfg.MinBust = (byte)mb;
            cfg.Save();
        }

        if (ImGui.Checkbox("Skip characters whose appearance can't be read", ref cfg.SkipUnknownRace))
            cfg.Save();
        if (ImGui.Checkbox("Query Customize+ for extra scaling (experimental)", ref cfg.UseCustomizePlusIpc))
            cfg.Save();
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

    private static void Help(string text)
    {
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }
}
