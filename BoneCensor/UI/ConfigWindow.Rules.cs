using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Regions tab: the rule list and editor, your-target actions, setup sharing.
internal sealed partial class ConfigWindow
{
    // ================= rules =================

    // The last rule deleted and where it was, for Undo. Its Id comes back
    // with it, so per-character state still matches it.
    private (CensorRule Rule, int At)? deletedRule;

    // Rules and styles as they were before the last setup import, for Undo.
    private (List<CensorRule> Rules, List<CensorStyle> Styles)? beforeSetup;
    private string setupNote = string.Empty;

    // The rule open in the editor.
    private Guid selectedRule;
    private CensorRule? deleteRule;

    /// Width of the list beside the Regions and Presets editors: enough for its
    /// longest entry, as drawn with the current font, but at most 40% of the
    /// window so the editor keeps its room. `lead` is anything drawn before
    /// each label, like a checkbox.
    private static float ListWidth(IEnumerable<string> labels, float lead = 0f)
    {
        var style = ImGui.GetStyle();
        var widest = ImGui.CalcTextSize("Sticker packs").X;
        foreach (var l in labels) widest = MathF.Max(widest, ImGui.CalcTextSize(l).X);

        var wanted = lead + widest + style.WindowPadding.X * 2f + style.ItemSpacing.X + style.ScrollbarSize;
        return MathF.Min(wanted, MathF.Max(ImGui.GetContentRegionAvail().X * 0.4f, ImGui.GetFrameHeight() * 6f));
    }

    /// The full label on hover, for one the list is too narrow for.
    private static void TipIfCut(string label)
    {
        if (ImGui.CalcTextSize(label).X > ImGui.GetItemRectSize().X) Tip(label);
    }

    /// "New region", or "New region 2" and on when that's taken, so new
    /// regions can be told apart in the list.
    private string UniqueRegionName()
    {
        const string Base = "New region";
        var name = Base;
        for (var n = 2; cfg.Rules.Exists(r => r.Name == name); n++) name = $"{Base} {n}";
        return name;
    }

    private static string RuleLabel(CensorRule r) => r.Name.Length > 0 ? r.Name : "(no name)";

    private void DrawRules()
    {
        LockBanner(ControlAreas.Regions, "Which regions there are");
        LockBanner(ControlAreas.Looks, "How regions look");

        var locked = BeginLock(ControlAreas.Regions);
        if (ImGui.Button("Add region"))
        {
            var added = new CensorRule { Name = UniqueRegionName() };
            cfg.Rules.Add(added);
            selectedRule = added.Id;
            Changed();
        }

        Tip("Adds a region, starting on the left chest bone (j_mune_l). Each region is drawn " +
            "on every character that's censored.");
        EndLock(locked);

        ImGui.SameLine();
        DrawSetupSharing();

        ImGui.SameLine();
        if (ImGui.Checkbox("Show markers", ref own.DebugMarkers)) Changed();
        Tip("Draws each region's bone and offset point on screen while you place it. The Debug tab " +
            "explains the colours.");

        if (deletedRule is { } dr && !Locked(ControlAreas.Regions))
        {
            if (ImGui.Button($"Undo delete: {dr.Rule.Name}###undo-rule"))
            {
                cfg.Rules.Insert(Math.Min(dr.At, cfg.Rules.Count), dr.Rule);
                selectedRule = dr.Rule.Id;
                deletedRule = null;
                Changed();
            }
        }

        if (setupNote.Length > 0) ImGui.TextWrapped(setupNote);
        ImGui.Separator();

        if (cfg.Rules.Count == 0)
        {
            ImGui.TextDisabled("No regions yet. Add one above, or import a setup someone shared with you.");
            return;
        }

        var rule = cfg.Rules.Find(r => r.Id == selectedRule) ?? cfg.Rules[0];
        selectedRule = rule.Id;

        DrawRuleList();
        ImGui.SameLine();
        if (ImGui.BeginChild("##ruleedit", Vector2.Zero, false))
        {
            ImGui.PushID(rule.Id.ToString());
            Pane(() => DrawRuleEditor(rule));
            ImGui.PopID();
        }

        ImGui.EndChild();

        if (deleteRule is { } gone)
        {
            var at = cfg.Rules.IndexOf(gone);
            if (at >= 0)
            {
                deletedRule = (gone, at);
                cfg.Rules.RemoveAt(at);
                Changed();
            }

            deleteRule = null;
        }
    }

    private void DrawRuleList()
    {
        var lead = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        if (ImGui.BeginChild("##rulelist", new Vector2(ListWidth(cfg.Rules.ConvertAll(RuleLabel), lead), 0f), true))
        {
            foreach (var r in cfg.Rules)
            {
                ImGui.PushID(r.Id.ToString());
                var locked = BeginLock(ControlAreas.Regions);
                if (ImGui.Checkbox("##on", ref r.Enabled)) Changed();
                EndLock(locked);
                Tip(r.Enabled ? "On - click to turn this region off" : "Off - click to turn it on");
                ImGui.SameLine();

                if (!r.Enabled) ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
                if (ImGui.Selectable($"{RuleLabel(r)}###sel", r.Id == selectedRule)) selectedRule = r.Id;
                TipIfCut(RuleLabel(r));
                if (!r.Enabled) ImGui.PopStyleColor();
                ImGui.PopID();
            }
        }

        ImGui.EndChild();
    }

    private void DrawRuleEditor(CensorRule rule)
    {
        var locked = BeginLock(ControlAreas.Regions);
        if (ImGui.InputText("Name", ref rule.Name, 64)) Changed();
        ImGui.SameLine();
        if (ImGui.Button("Delete region")) deleteRule = rule;
        Tip("Removes this region. An Undo button appears at the top of the tab.");
        EndLock(locked);

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Placement", ImGuiTreeNodeFlags.DefaultOpen)) DrawPlacement(rule);
        if (ImGui.CollapsingHeader("Look", ImGuiTreeNodeFlags.DefaultOpen)) DrawLook(rule);

        // What's done with your target changes with who that is, so it comes
        // after the settings that stay put, not above them.
        if (ImGui.CollapsingHeader("Your target", ImGuiTreeNodeFlags.DefaultOpen)) DrawTargetPanel(rule);

        var overrides = rule.Overrides.Count + rule.Players.Count;
        if (ImGui.CollapsingHeader($"Overrides ({overrides})###overrides")) DrawOverrides(rule);
    }

    /// Everything that needs your target, together: fitting, picking a spot
    /// and saving their own offsets.
    private void DrawTargetPanel(CensorRule rule)
    {
        if (Svc.Targets.Target is not ICharacter tgt)
        {
            ImGui.TextDisabled("Target a character to fit this region to them, pick a spot on their body, " +
                               "or save an offset just for their race or for them.");
            return;
        }

        var traits = CharacterTraits.Read(tgt);
        var key = PlayerKey.For(tgt);
        ImGui.TextUnformatted(NameCache.Name(tgt));
        if (traits.Valid)
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"{traits.Mask}, {(traits.Gender == 1 ? "feminine" : "masculine")} ({traits.Key}), " +
                               $"{GenitalNames(genitals.For(tgt, traits))}");
        }

        if (key != null && rule.Players.ContainsKey(key))
            ImGui.TextColored(ThemeStyle.P.Warn,
                              "They have their own offset for this region (a player override) - edit it under Overrides.");
        else if (traits.Valid && rule.Overrides.ContainsKey(traits.Key))
            ImGui.TextDisabled("Their race and body type use their own offset for this region (a race override).");

        // ---- fit and pick ----
        var busy = fitTask != null;
        if (busy) ImGui.BeginDisabled();
        if (ImGui.Button(busy && fitRule == rule.Id ? "Fitting..." : "Auto-fit from model"))
        {
            fitRule = rule.Id;
            fitKey = traits.Valid ? traits.Key : string.Empty;
            fitPlayer = key;
            fitNote = fitDetail = string.Empty;
            fitTask = MeshExtents.FitAsync(tgt, rule, cfg);
        }

        if (busy) ImGui.EndDisabled();
        Tip("Measures how far the model surface sits from this bone along the current offset direction, " +
            "then rewrites Offset and Radius in bone-local space. Stand in a neutral pose. The first press " +
            "parses every equipped model.\n\nIf the target has a player override, that is refitted " +
            "instead; otherwise their race override if there is one. Switching a region to bone-local space " +
            "clears its race overrides, since they were saved in the old space. Player overrides keep " +
            "their own space.");

        ImGui.SameLine();
        var armed = pickRule == rule.Id;
        if (ImGui.Button(armed ? "Cancel picking" : rule.Anchor == null ? "Pick a spot on them" : "Pick the spot again"))
        {
            pickRule = armed ? null : rule.Id;
            pickTarget = tgt.GameObjectId;
            pickNoteRule = rule.Id;
            pickNote = armed ? string.Empty : "Click the spot on your target in the game. Right-click cancels.";
        }

        Tip("Pins the region to a spot on the model's surface instead of a bone: nipples, eyes, mouth, a " +
            "tattoo. The spot is remembered by its texture coordinate, so it is found again on other " +
            "bodies that use the same textures, and it follows the mesh as it moves. Bone A and Offset " +
            "are rewritten to the picked spot and stay as the fallback for bodies the spot can't be found " +
            "on. Race overrides are cleared, since they were relative to the old bone.");

        if (fitRule == rule.Id)
        {
            if (fitNote.Length > 0) ImGui.TextWrapped(fitNote);
            if (fitDetail.Length > 0) ImGui.TextDisabled(fitDetail);
        }

        if (pickNoteRule == rule.Id && pickNote.Length > 0) ImGui.TextWrapped(pickNote);

        // ---- their own offsets ----
        if (traits.Valid)
        {
            if (ImGui.Button($"Save offset for {traits.Mask} ({traits.Key})"))
            {
                rule.Overrides[traits.Key] = rule.Offset;
                Changed();
            }

            Tip("Saves the current Offset as a race override: every character of your target's race and " +
                "body type uses it, everyone else keeps the region's offset. Set the Offset first, then save.");

            if (rule.Overrides.ContainsKey(traits.Key))
            {
                ImGui.SameLine();
                if (ImGui.Button("Clear race offset"))
                {
                    rule.Overrides.Remove(traits.Key);
                    Changed();
                }

                Tip("This race and body type go back to the region's own offset.");
            }

            ImGui.SameLine();
        }

        if (key != null && !rule.Players.ContainsKey(key))
        {
            if (ImGui.Button("Give them their own offset"))
            {
                // Start from what they get now, so nothing jumps.
                var now = RulePlacement.Resolve(rule, traits, null);
                rule.Players[key] = new PlayerOverride { Space = now.Space, Offset = now.Offset, Radius = now.Radius };
                Changed();
            }

            Tip($"Adds a player override for {key}: their own offset, radius and offset space for this region, " +
                "matched by name and home world. It wins over race overrides. Use it for players whose " +
                "body mods or scaling the defaults don't fit. Edit it under Overrides.");
        }
        else if (traits.Valid)
        {
            // The race buttons left the line open.
            ImGui.NewLine();
        }

        ImGui.Spacing();
    }

    /// The Blanket switch and what it covers on the rule's Bone A.
    private void DrawBlanket(CensorRule rule)
    {
        var useful = RuleSides.HasCounterparts(rule.BoneA);
        if (!useful) ImGui.BeginDisabled();
        if (ImGui.Checkbox("Blanket: both sides, every skeleton", ref rule.Blanket)) Changed();
        if (!useful) ImGui.EndDisabled();
        Tip("Covers Bone A's body part on both sides of the body, and on whichever bone each " +
             "character's skeleton has for it, such as an IVCS body's breast bones, from this one region. " +
             "Set it up on one side; the other side gets the same offset, radius and look, mirrored. " +
             "A surface anchor stays on the side it was picked on. Bones in the middle of the body " +
             "have no other side, so it does nothing for them.");

        if (rule.Blanket && useful)
            ImGui.TextDisabled($"Covers: {string.Join(", ", RuleSides.BonesFor(rule.BoneA))}");
    }

    private const string BodyTypeNames = "Any\0Masculine only\0Feminine only\0";

    private void DrawBodyType(CensorRule rule)
    {
        var bt = (int)rule.BodyType;
        if (ImGui.Combo("Body type", ref bt, BodyTypeNames))
        {
            rule.BodyType = (GenderFilter)bt;
            Changed();
        }

        Tip("Draw this region only on masculine or only on feminine bodies, the body type chosen in " +
             "character creation, for every race. Characters whose body type can't be read get it anyway.");
    }

    private void DrawPlacement(CensorRule rule)
    {
        if (ImGui.InputText("Bone A", ref rule.BoneA, 64)) Changed();
        Tip("The skeleton bone the region follows, such as j_mune_l (_l is the character's own left). " +
             "Open bone picker shows where each bone is; the Debug tab lists them by name.");
        if (ImGui.InputText("Bone B (optional)", ref rule.BoneB, 64)) Changed();
        Tip("With a second bone, the region stretches from Bone A to it as a capsule, like a thigh " +
             "between hip and knee. Ignored while the region has a surface anchor.");

        DrawBlanket(rule);

        if (ImGui.Button("Open bone picker")) picker.IsOpen = true;
        Tip("Opens a window with your target's skeleton (or yours, with no player targeted) as a figure " +
            "you can turn, with this region on it. Click a bone for Bone A, right-click one for Bone B.");

        if (Advanced)
        {
            var sp = (int)rule.Space;
            if (ImGui.Combo("Offset space", ref sp, "World\0Body frame\0Bone local\0"))
            {
                rule.Space = (OffsetSpace)sp;
                Changed();
            }

            Tip(SpaceHelp);
        }

        if (ImGui.DragFloat3("Offset", ref rule.Offset, 0.005f)) Changed();
        Tip("Moves the region away from Bone A, as X, Y and Z" +
             (rule.Space switch
             {
                 OffsetSpace.Body      => " across, up and forward of the body, in shares of the torso's length",
                 OffsetSpace.BoneLocal => " along the bone's own axes, in metres",
                 _                     => " along the world's axes, in metres",
             }) + ". Drag a number, or ctrl+click it to type.");
        if (ImGui.DragFloat("Radius", ref rule.Radius, 0.002f, 0.01f, 1f)) Changed();
        Tip("How big the region is, in metres.");

        if (ImGui.Checkbox("Fit to each character", ref rule.AutoFit)) Changed();
        Tip("Measures every censored character's own model and fits this region to it by itself, the " +
             "same as Auto-fit from model with them targeted. Offset gives the direction to measure in, " +
             "and the fit replaces how far out the region sits. Its radius stays within a quarter of Radius " +
             "above, larger or smaller, so Radius still sets the size. Until a character is " +
             "measured, or if they can't be, Offset and Radius above are used. A player override still " +
             "wins, and the fits aren't saved. Not for capsules (with a Bone B), since it measures Bone A " +
             "only. Accuracy > Auto-fit can turn it off for every region.");
        if (rule.AutoFit && !cfg.AutoFitEveryone)
            ImGui.TextDisabled("Fitting to each character is turned off for every region in Accuracy > Auto-fit.");
        else if (rule.AutoFit && !string.IsNullOrEmpty(rule.BoneB))
            ImGui.TextDisabled("Capsules aren't fitted to each character; Offset and Radius above are used.");

        if (Advanced)
        {
            if (ImGui.Checkbox("Scale with bone", ref rule.ScaleWithBone)) Changed();
            Tip("Follows the bone's live scale, which already includes Customize+.");

            if (ImGui.Checkbox("Mirror X on _r bones", ref rule.MirrorRight)) Changed();
            Tip("Flips the offset's X when the bone is a right-side one (its name ends in _r). Leave it " +
                 "off when left and right are separate regions.");

            if (ImGui.SliderFloat("Bust sensitivity", ref rule.BustSensitivity, 0f, 1f)) Changed();
            Tip("Grows the offset and radius with the vanilla bust slider above its middle, and shrinks " +
                 "them below it. ~0.4 on chest regions, 0 elsewhere.");

            if (rule.Space != OffsetSpace.World && rule.Offset == Vector3.Zero)
                ImGui.TextDisabled("Occlusion needs a non-zero offset to tell which way the region faces.");
        }

        if (rule.Anchor is { } anchor)
        {
            ImGui.Spacing();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Pinned to a spot on the body");
            Tip($"Picked on a surface drawn with {anchor.Shader}. It's found again on bodies that use the same " +
                "textures; elsewhere Bone A and Offset place the region.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Unpin")) { rule.Anchor = null; Changed(); }
            Tip("Goes back to placing the region by Bone A and Offset.");
            if (Svc.Targets.Target is ICharacter on)
                ImGui.TextDisabled($"On your target: {meshCover.AnchorStatus(on.GameObjectId, rule)}");
        }

        MoreInAdvanced();
    }

    private const string SpaceHelp =
        "World: metres along the world's axes. Body frame: right, up and forward of the character's " +
        "torso, in shares of the torso's length, so it scales with their height. Bone local: metres along " +
        "the bone's own axes, so it turns with the bone.";

    private void DrawLook(CensorRule rule)
    {
        var lockLooks = BeginLock(ControlAreas.Looks);
        var shape = (int)rule.Shape;
        if (ImGui.Combo("Shape", ref shape, ShapeNames))
        {
            rule.Shape = (RegionShape)shape;
            Changed();
        }

        Tip("The region's outline on screen. Layers are drawn inside it, unless a layer sets its own shape.\n\n" +
             "Silhouette cuts the layers to the skin under the region, from the equipped models, so a blur " +
             "or pixelation follows the body's edge. It needs \"Draw under the game's UI\" (Targets tab); " +
             "without it, and while the models load, the region is a rounded square.");
        EndLock(lockLooks);

        var lockRegions = BeginLock(ControlAreas.Regions);
        var part = (int)rule.Part;
        if (ImGui.Combo("Body part", ref part, BodyPartMap.RulePartNames))
        {
            rule.Part = (RulePart)part;
            Changed();
        }

        Tip("What this region covers. Sticker folders and captions that say which body part they're for " +
             "(imported .pstp packs and caption files do) then only use the ones meant for it, falling back " +
             "to all of them when none are. Face and chest follow the character's body type, genitals what " +
             "they have (see Only if they have). With " +
             "mesh cover on, bare skin prefers ones meant for the exposed part and cloth ones meant for it " +
             "covered. Any = no preference.");

        DrawBodyType(rule);

        var only = (int)rule.OnlyIf;
        if (ImGui.Combo("Only if they have", ref only, GenitalFilterNames))
        {
            rule.OnlyIf = (GenitalFilter)only;
            Changed();
        }

        Tip("Draw this region only on characters who have a penis, or a vagina. It's read from the " +
             "genital mods in their models, whatever their body type, so a feminine body with Yet Another " +
             "Hotdog has a penis; one with both has both. Without any, as on a vanilla body, it goes by body " +
             "type. With Body part on Genitals, stickers and captions follow it the same way.");

        if (ImGui.SliderInt("Only if skin shows (%)", ref rule.MinSkinPercent, 0, 100,
                            rule.MinSkinPercent == 0 ? "always" : "%d%%"))
        {
            rule.MinSkinPercent = Math.Clamp(rule.MinSkinPercent, 0, 100);
            Changed();
        }

        Tip("Draw this region only when at least this much of what's under it is bare skin. It's probed " +
             "with rays against the equipped models, as for clothing detection, whether that's on or not; " +
             "rays that miss the body don't count, and anything they can't classify counts as skin. Until " +
             "it's measured, or if a body piece didn't decode, the region is drawn. Lace or alpha-cut cloth " +
             "counts as cloth. Accuracy > Mesh cover shows the percentage on your target. 0 = always.");
        EndLock(lockRegions);

        lockLooks = BeginLock(ControlAreas.Looks);
        DrawRuleStyle(rule);
        EndLock(lockLooks);
    }

    private void DrawOverrides(CensorRule rule)
    {
        if (rule.Overrides.Count + rule.Players.Count == 0)
        {
            ImGui.TextDisabled("None yet. Target a character and use the buttons under Your target to give " +
                               "their race, or just them, their own offset.");
            return;
        }

        if (rule.Overrides.Count > 0)
        {
            ImGui.TextUnformatted("By race and body type");
            Tip("Offsets saved with \"Save offset for...\". Characters of that race and body type use them " +
                 "instead of the region's offset. Keys are race:body type, e.g. 3:1 = feminine Lalafell.");

            string? removeKey = null;
            foreach (var (k, v) in rule.Overrides)
            {
                ImGui.BulletText($"{k}  ({v.X:F3}, {v.Y:F3}, {v.Z:F3})");
                ImGui.SameLine();
                if (ImGui.SmallButton($"Remove##race{k}")) removeKey = k;
            }

            if (removeKey != null)
            {
                rule.Overrides.Remove(removeKey);
                Changed();
            }
        }

        if (rule.Players.Count == 0) return;

        ImGui.Spacing();
        ImGui.TextUnformatted("By player");
        Tip("A player override replaces this region's offset, radius and offset space for one character " +
             "(matched by name and home world). It wins over race overrides.");

        var key = Svc.Targets.Target is ICharacter tgt ? PlayerKey.For(tgt) : null;
        string? removePlayer = null;
        foreach (var (k, po) in rule.Players)
        {
            ImGui.PushID(k);

            if (!ImGui.TreeNodeEx($"{k}{(k == key ? "  (your target)" : "")}###player",
                                  k == key ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Remove")) removePlayer = k;
                ImGui.PopID();
                continue;
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) removePlayer = k;

            if (ImGui.Checkbox("Censor this region on them", ref po.Enabled)) Changed();
            Tip("Off: this region is skipped on this player only.");

            if (Advanced)
            {
                var sp = (int)po.Space;
                if (ImGui.Combo("Offset space", ref sp, "World\0Body frame\0Bone local\0"))
                {
                    po.Space = (OffsetSpace)sp;
                    Changed();
                }

                Tip(SpaceHelp);
            }

            if (ImGui.DragFloat3("Offset", ref po.Offset, 0.005f)) Changed();
            if (ImGui.DragFloat("Radius", ref po.Radius, 0.002f, 0.01f, 1f)) Changed();

            ImGui.TreePop();
            ImGui.PopID();
        }

        if (removePlayer != null)
        {
            rule.Players.Remove(removePlayer);
            Changed();
        }
    }

    /// Copy or import every rule at once, with the styles they use.
    private void DrawSetupSharing()
    {
        if (ImGui.Button("Copy setup"))
        {
            ImGui.SetClipboardText(SetupShare.Export(cfg));
            setupNote = $"Copied {cfg.Rules.Count} regions and the styles they use. Player overrides " +
                        "aren't included, since they name other players.";
        }

        ImGui.SameLine();
        var locked = BeginLock(ControlAreas.Regions | ControlAreas.Looks);
        if (ImGui.Button("Import setup"))
        {
            if (SetupShare.TryRead(ImGui.GetClipboardText(), out var setup, out var error))
            {
                var before = (cfg.Rules.ConvertAll(SetupShare.Copy), cfg.Styles.ConvertAll(SetupShare.Copy));
                var r = SetupShare.Merge(cfg, setup);
                beforeSetup = before;
                setupNote = $"Added {r.RulesAdded} regions and {r.StylesAdded} styles. " +
                            (r.RulesMerged > 0
                                ? $"{r.RulesMerged} regions you already had kept your placement" +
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

        EndLock(locked);

        Tip("Copy setup puts every region, with the styles they use, on the clipboard as text to share " +
             "or back up. Import setup adds one from the clipboard without overwriting yours: regions you " +
             "already have (same region, or same name and Bone A) keep your bones, offsets, radius, anchor, " +
             "style and overrides, and only gain race overrides for races you hadn't set. Styles you " +
             "have stay as they are; a shared one that differs comes in as a copy. Player overrides " +
             "are never shared.");

        if (beforeSetup is { } undo && !Locked(ControlAreas.Regions | ControlAreas.Looks))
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

            Tip("Puts every region and style back as they were before the import.");
        }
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
            pickNote = rule == null ? "Region was deleted." : "Target is gone.";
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
        if (rule == null) { fitNote = "region was deleted before the fit finished"; return; }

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
