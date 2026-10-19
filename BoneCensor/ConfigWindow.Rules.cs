using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Rules tab: placement, surface anchors, overrides and auto-fit.
internal sealed partial class ConfigWindow
{
    // ================= rules =================

    // The last rule deleted and where it was, for Undo. Its Id comes back
    // with it, so per-character state still matches it.
    private (CensorRule Rule, int At)? deletedRule;

    // Rules and styles as they were before the last setup import, for Undo.
    private (List<CensorRule> Rules, List<CensorStyle> Styles)? beforeSetup;
    private string setupNote = string.Empty;

    private void DrawRules()
    {
        if (ImGui.Button("Add rule"))
        {
            cfg.Rules.Add(new CensorRule());
            Changed();
        }

        ImGui.SameLine();
        Help("Adds a region, starting on the left chest bone (j_mune_l). Each rule is one region " +
             "drawn on every character that's censored.");

        DrawSetupSharing();

        if (deletedRule is { } dr)
        {
            ImGui.SameLine();
            if (ImGui.Button($"Undo delete: {dr.Rule.Name}###undo-rule"))
            {
                cfg.Rules.Insert(Math.Min(dr.At, cfg.Rules.Count), dr.Rule);
                deletedRule = null;
                Changed();
            }
        }

        ImGui.Separator();

        int? deleteAt = null;

        for (var ri = 0; ri < cfg.Rules.Count; ri++)
        {
            var rule = cfg.Rules[ri];
            ImGui.PushID(ri);

            if (ImGui.CollapsingHeader($"{rule.Name}###hdr{ri}"))
            {
                if (ImGui.Checkbox("Enabled", ref rule.Enabled)) Changed();
                Tip("Off: this region isn't drawn on anyone.");
                ImGui.SameLine();
                if (ImGui.Button("Delete")) deleteAt = ri;
                Tip("Removes the rule. An Undo button appears at the top of the tab.");

                if (ImGui.InputText("Name", ref rule.Name, 64)) Changed();
                ImGui.SameLine();
                Help("Only a label, for this list and the Coverage tab.");

                // ---- placement ----
                ImGui.Separator();

                if (ImGui.InputText("Bone A", ref rule.BoneA, 64)) Changed();
                ImGui.SameLine();
                Help("The skeleton bone the region follows, such as j_mune_l. The Bones tab lists " +
                     "your target's bones; click one there to copy its name.");
                if (ImGui.InputText("Bone B (optional, makes a capsule)", ref rule.BoneB, 64)) Changed();
                ImGui.SameLine();
                Help("With a second bone, the region stretches from Bone A to it, like a thigh " +
                     "between hip and knee. Ignored while the rule has a surface anchor.");

                var sp = (int)rule.Space;
                if (ImGui.Combo("Offset space", ref sp, "World\0Body frame\0Bone local\0"))
                {
                    rule.Space = (OffsetSpace)sp;
                    Changed();
                }

                ImGui.SameLine();
                Help("World: metres along the world's axes. Body frame: right, up and forward of the " +
                 "character's torso, in shares of the torso's length, so it scales with their height. " +
                 "Bone local: metres along the bone's own axes, so it turns with the bone.");

                if (ImGui.DragFloat3("Offset", ref rule.Offset, 0.005f)) Changed();
                ImGui.SameLine();
                Help("Moves the region away from Bone A, as X, Y and Z in the offset space above. " +
                     "Drag a number, or ctrl+click it to type.");
                if (ImGui.DragFloat("Radius", ref rule.Radius, 0.002f, 0.01f, 1f)) Changed();
                ImGui.SameLine();
                Help("How big the region is, in metres.");

                if (Svc.Targets.Target is ICharacter pTgt && PlayerKey.For(pTgt) is { } pk &&
                    rule.Players.ContainsKey(pk))
                    ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f),
                                      $"Your target ({pk}) uses a player override - edit it below.");

                if (ImGui.Checkbox("Scale with bone", ref rule.ScaleWithBone)) Changed();
                ImGui.SameLine();
                Help("Follows the bone's live scale, which already includes Customize+.");

                if (ImGui.Checkbox("Mirror X on _r bones", ref rule.MirrorRight)) Changed();
                ImGui.SameLine();
                Help("Flips the offset's X when the bone is a right-side one (its name ends in _r). " +
                     "Leave it off when left and right are separate rules.");

                if (ImGui.SliderFloat("Bust sensitivity", ref rule.BustSensitivity, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("Grows the offset and radius with the vanilla bust slider above its middle, and " +
                     "shrinks them below it. ~0.4 on chest rules, 0 elsewhere.");

                ImGui.TextDisabled(rule.Space == OffsetSpace.World
                    ? "World space: Offset is in metres along the world axes, from the bone."
                    : "Occlusion needs a non-zero offset to derive a surface normal.");

                // ---- appearance ----
                ImGui.Separator();

                var shape = (int)rule.Shape;
                if (ImGui.Combo("Shape", ref shape, ShapeNames))
                {
                    rule.Shape = (RegionShape)shape;
                    Changed();
                }

                ImGui.SameLine();
                Help("The region's outline on screen. Layers are drawn inside it, unless a layer sets " +
                     "its own shape.");

                var part = (int)rule.Part;
                if (ImGui.Combo("Body part", ref part, BodyPartMap.RulePartNames))
                {
                    rule.Part = (RulePart)part;
                    Changed();
                }

                ImGui.SameLine();
                Help("What this region covers. Sticker folders and captions that say which body part " +
                     "they're for (imported .pstp packs and caption files do) then only use the ones " +
                     "meant for it, falling back to all of them when none are. Face, chest and genitals " +
                     "follow the character's body type. With mesh cover on, bare skin prefers ones meant " +
                     "for the exposed part and cloth ones meant for it covered. Any = no preference.");

                DrawRuleStyle(rule);

                ImGui.Separator();

                // ---- auto-fit from the character's mesh ----
                ImGui.Separator();

                if (Svc.Targets.Target is ICharacter fitTgt)
                {
                    var busy = fitTask != null;
                    if (busy) ImGui.BeginDisabled();
                    if (ImGui.Button(busy && fitRule == rule.Id ? "Fitting..." : "Auto-fit from model"))
                    {
                        var t = CharacterTraits.Read(fitTgt);
                        fitRule = rule.Id;
                        fitKey = t.Valid ? t.Key : string.Empty;
                        fitPlayer = PlayerKey.For(fitTgt);
                        fitNote = fitDetail = string.Empty;
                        fitTask = MeshExtents.FitAsync(fitTgt, rule, cfg);
                    }
                    if (busy) ImGui.EndDisabled();

                    ImGui.SameLine();
                    Help("Measures how far the model surface sits from this bone along the " +
                         "current offset direction, then rewrites Offset and Radius in bone-local " +
                         "space. Stand in a neutral pose. First press parses every equipped model.\n\n" +
                         "If the target has a player override, that is refitted instead; " +
                         "otherwise their race override if there is one. " +
                         "Switching a rule to bone-local space clears its race overrides, since " +
                         "they were saved in the old space. Player overrides keep their own space.");

                    if (fitRule == rule.Id)
                    {
                        if (fitNote.Length > 0) ImGui.TextWrapped(fitNote);
                        if (fitDetail.Length > 0) ImGui.TextDisabled(fitDetail);
                    }
                }
                else
                {
                    ImGui.TextDisabled("Target a character to auto-fit from their mesh.");
                }


                // ---- surface anchor ----
                ImGui.Separator();
                DrawAnchor(rule);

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
                            Changed();
                        }

                        ImGui.SameLine();
                        Help("Saves the current Offset as a race override: every character of your " +
                             "target's race and body type uses it, everyone else keeps the rule's " +
                             "offset. Set the Offset first, then save.");

                        if (rule.Overrides.ContainsKey(t.Key))
                        {
                            ImGui.SameLine();
                            if (ImGui.Button("Clear override"))
                            {
                                rule.Overrides.Remove(t.Key);
                                Changed();
                            }

                            Tip("This race and body type go back to the rule's own offset.");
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
                        Changed();
                    }

                    ImGui.TreePop();
                }

                DrawPlayerOverrides(rule);
            }

            ImGui.PopID();
        }

        if (deleteAt is { } d)
        {
            deletedRule = (cfg.Rules[d], d);
            cfg.Rules.RemoveAt(d);
            Changed();
        }
    }

    /// Copy or import every rule at once, with the styles they use.
    private void DrawSetupSharing()
    {
        if (ImGui.Button("Copy setup"))
        {
            ImGui.SetClipboardText(SetupShare.Export(cfg));
            setupNote = $"Copied {cfg.Rules.Count} rules and the styles they use. Player overrides " +
                        "aren't included, since they name other players.";
        }

        ImGui.SameLine();
        if (ImGui.Button("Import setup"))
        {
            if (SetupShare.TryRead(ImGui.GetClipboardText(), out var setup, out var error))
            {
                var before = (cfg.Rules.ConvertAll(SetupShare.Copy), cfg.Styles.ConvertAll(SetupShare.Copy));
                var r = SetupShare.Merge(cfg, setup);
                beforeSetup = before;
                setupNote = $"Added {r.RulesAdded} rules and {r.StylesAdded} styles. " +
                            (r.RulesMerged > 0
                                ? $"{r.RulesMerged} rules you already had kept your placement" +
                                  (r.OverridesAdded > 0 ? $" and gained {r.OverridesAdded} race overrides." : ".")
                                : "") +
                            (r.StylesKept > 0 ? $" {r.StylesKept} styles were already here." : "");
                Changed();
            }
            else
            {
                setupNote = $"Couldn't import: {error}.";
            }
        }

        ImGui.SameLine();
        Help("Copy setup puts every rule, with the styles they use, on the clipboard as text to share " +
             "or back up. Import setup adds one from the clipboard without overwriting yours: rules you " +
             "already have (same rule, or same name and Bone A) keep your bones, offsets, radius, anchor, " +
             "style and overrides, and only gain race overrides for races you hadn't set. Styles you " +
             "have stay as they are; a shared one that differs comes in as a copy. Player overrides " +
             "are never shared.");

        if (beforeSetup is { } undo)
        {
            ImGui.SameLine();
            if (ImGui.Button("Undo import"))
            {
                cfg.Rules.Clear();
                cfg.Rules.AddRange(undo.Rules);
                cfg.Styles.Clear();
                cfg.Styles.AddRange(undo.Styles);
                beforeSetup = null;
                setupNote = "Import undone.";
                Changed();
            }

            Tip("Puts every rule and style back as they were before the import.");
        }

        if (setupNote.Length > 0) ImGui.TextWrapped(setupNote);
    }

    private void DrawAnchor(CensorRule rule)
    {
        if (rule.Anchor is { } anchor)
        {
            ImGui.TextUnformatted($"Anchored to a spot on {anchor.Shader}, UV ({anchor.Uv.X:F4}, {anchor.Uv.Y:F4})");
            if (Svc.Targets.Target is ICharacter on)
                ImGui.TextDisabled($"On your target: {meshCover.AnchorStatus(on.GameObjectId, rule)}");

            if (ImGui.Button("Clear anchor"))
            {
                rule.Anchor = null;
                Changed();
            }

            ImGui.SameLine();
        }

        if (Svc.Targets.Target is ICharacter tgt)
        {
            var armed = pickRule == rule.Id;
            var label = armed ? "Cancel picking" : rule.Anchor == null ? "Pick spot on target" : "Re-pick spot";
            if (ImGui.Button(label))
            {
                pickRule = armed ? null : rule.Id;
                pickTarget = tgt.GameObjectId;
                pickNoteRule = rule.Id;
                pickNote = armed ? string.Empty : "Click the spot on your target in the game. Right-click cancels.";
            }

            ImGui.SameLine();
            Help("Pins the region to a spot on the model's surface instead of a bone: nipples, eyes, " +
                 "mouth, a tattoo. The spot is remembered by its texture coordinate, so it is found " +
                 "again on other bodies that use the same textures, and it follows the mesh as it " +
                 "moves. Bone A and Offset are rewritten to the picked spot and stay as the fallback " +
                 "for bodies the spot can't be found on. Race overrides are cleared, since they were " +
                 "relative to the old bone.");
        }
        else
        {
            ImGui.TextDisabled("Target a character to pick a spot on their mesh.");
        }

        if (pickNoteRule == rule.Id && pickNote.Length > 0) ImGui.TextWrapped(pickNote);
    }

    private void PollPick()
    {
        if (pickRule is not { } id) return;

        // Dalamud only hands mouse buttons to ImGui while it wants the mouse;
        // otherwise a click on the world goes straight to the game. Claim it
        // for as long as picking is armed, as Dalamud's own element selector
        // does. This also keeps the pick click from retargeting.
        ImGui.GetIO().WantCaptureMouse = true;

        var mouse = ImGui.GetMousePos();
        var overWindow = ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow);
        if (!overWindow) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var fg = ImGui.GetForegroundDrawList();
        fg.AddText(mouse + new Vector2(18f, 10f), 0xFF00FFFFu, "Click a spot on your target (right-click cancels)");
        if (pickNote.Length > 0 && pickNoteRule == id)
            fg.AddText(mouse + new Vector2(18f, 26f), 0xFFC0C0C0u, pickNote);

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            pickRule = null;
            pickNote = "Picking cancelled.";
            return;
        }

        if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left) || overWindow) return;

        var rule = cfg.Rules.Find(r => r.Id == id);
        ICharacter? chr = null;
        foreach (var o in Svc.Objects)
            if (o.GameObjectId == pickTarget && o is ICharacter c) { chr = c; break; }

        if (rule == null || chr == null)
        {
            pickRule = null;
            pickNote = rule == null ? "Rule was deleted." : "Target is gone.";
            return;
        }

        // A miss stays armed so the next click can try again.
        var res = meshCover.Pick(chr, mouse);
        pickNote = res.Note;
        Svc.Log.Debug($"[BoneCensor] Pick on {chr.Name.TextValue} at {mouse}: {res.Note}");
        if (!res.Ok || res.Anchor == null) return;
        pickRule = null;

        var bones = new Dictionary<string, BoneXf>(256, StringComparer.Ordinal);
        if (!SkeletonReader.TryGetBones(chr.Address, bones) || !bones.TryGetValue(res.Bone, out var bone))
        {
            pickNote = "skeleton changed while picking - try again";
            return;
        }

        // Bone fallback: the same spot as a bone-local offset, laid out the
        // way the renderer reads it back.
        var bust = RulePlacement.BustBoost(rule, CharacterTraits.Read(chr));
        var scale = RulePlacement.OffsetScale(rule, OffsetSpace.BoneLocal, bone, bust);
        var local = Vector3.Transform(res.World - bone.Pos, Quaternion.Inverse(bone.Rot)) / MathF.Max(scale, 1e-4f);

        if (rule.Overrides.Count > 0)
        {
            pickNote += $" - cleared {rule.Overrides.Count} race override(s)";
            rule.Overrides.Clear();
        }

        rule.Space = OffsetSpace.BoneLocal;
        rule.BoneA = res.Bone;
        rule.BoneB = string.Empty;
        rule.Offset = RulePlacement.Mirror(rule, res.Bone, local);
        rule.Anchor = res.Anchor;
        Changed();
    }

    /// Per-player versions of one rule, for bodies the defaults don't fit.
    private void DrawPlayerOverrides(CensorRule rule)
    {
        ImGui.Separator();

        var key = Svc.Targets.Target is ICharacter tgt ? PlayerKey.For(tgt) : null;
        if (key == null)
        {
            ImGui.TextDisabled("Target a character to give them their own offset and radius.");
        }
        else if (!rule.Players.ContainsKey(key))
        {
            if (ImGui.Button($"Add player override for {key}"))
            {
                // Start from what they get now, so nothing jumps.
                var now = RulePlacement.Resolve(rule, CharacterTraits.Read((ICharacter)Svc.Targets.Target!), null);
                rule.Players[key] = new PlayerOverride { Space = now.Space, Offset = now.Offset, Radius = now.Radius };
                Changed();
            }

            ImGui.SameLine();
            Help("A player override replaces this rule's offset, radius and offset space for one " +
                 "character (matched by name and home world). It wins over race overrides. " +
                 "Use it for players whose body mods or scaling the defaults don't fit.");
        }

        if (rule.Players.Count == 0) return;
        if (!ImGui.TreeNode($"Player overrides ({rule.Players.Count})###pov")) return;

        string? removeKey = null;
        foreach (var (k, po) in rule.Players)
        {
            ImGui.PushID(k);

            var isTarget = k == key;
            if (isTarget) ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), $"{k}  (target)");
            else ImGui.TextUnformatted(k);
            ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) removeKey = k;

            ImGui.Indent();
            if (ImGui.Checkbox("Censor this region on them", ref po.Enabled)) Changed();
            ImGui.SameLine();
            Help("Off: this region is skipped on this player only.");

            var sp = (int)po.Space;
            if (ImGui.Combo("Offset space", ref sp, "World\0Body frame\0Bone local\0"))
            {
                po.Space = (OffsetSpace)sp;
                Changed();
            }

            ImGui.SameLine();
            Help("World: metres along the world's axes. Body frame: right, up and forward of the " +
                 "character's torso, in shares of the torso's length, so it scales with their height. " +
                 "Bone local: metres along the bone's own axes, so it turns with the bone.");

            if (ImGui.DragFloat3("Offset", ref po.Offset, 0.005f)) Changed();
            if (ImGui.DragFloat("Radius", ref po.Radius, 0.002f, 0.01f, 1f)) Changed();
            ImGui.Unindent();

            ImGui.PopID();
        }

        if (removeKey != null)
        {
            rule.Players.Remove(removeKey);
            Changed();
        }

        ImGui.TreePop();
    }

    // ================= auto-fit =================

    private void PollFit()
    {
        if (fitTask is not { IsCompleted: true } task) return;
        fitTask = null;

        if (task.IsFaulted)
        {
            fitNote = $"fit failed: {task.Exception?.GetBaseException().Message}";
            fitDetail = string.Empty;
            Svc.Log.Error(task.Exception!, "[BoneCensor] Auto-fit failed");
            return;
        }

        var fit = task.Result;
        fitNote = fit.Note;
        fitDetail = fit.Detail;
        if (!fit.Ok) return;

        var rule = cfg.Rules.Find(r => r.Id == fitRule);
        if (rule == null) { fitNote = "rule was deleted before the fit finished"; return; }

        if (fitPlayer != null && rule.Players.TryGetValue(fitPlayer, out var po))
        {
            // Measured along this player's override; it keeps its own space,
            // so the rule and everyone else are untouched.
            po.Space = OffsetSpace.BoneLocal;
            po.Offset = fit.LocalOffset;
            po.Radius = fit.Radius;
            fitNote += $" - written to {fitPlayer}'s override";
            Changed();
            return;
        }

        if (rule.Space != OffsetSpace.BoneLocal)
        {
            // Race overrides are stored in the rule's current space and would
            // be wrong in bone-local; the base offset is the only one we
            // measured. Player overrides carry their own space and survive.
            if (rule.Overrides.Count > 0)
                fitNote += $" - cleared {rule.Overrides.Count} race override(s) saved in {rule.Space} space";

            rule.Overrides.Clear();
            rule.Space = OffsetSpace.BoneLocal;
            rule.Offset = fit.LocalOffset;
        }
        else if (fitKey.Length > 0 && rule.Overrides.ContainsKey(fitKey))
        {
            // The fit measured along this race's override, so it belongs there.
            rule.Overrides[fitKey] = fit.LocalOffset;
            fitNote += $" - written to the {fitKey} override";
        }
        else
        {
            rule.Offset = fit.LocalOffset;
        }

        rule.Radius = fit.Radius;
        Changed();
    }
}
