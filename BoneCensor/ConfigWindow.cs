using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

internal sealed class ConfigWindow : Window
{
    private readonly Configuration cfg;
    private readonly Occlusion occlusion;
    private readonly MeshCover meshCover;
    private readonly EffectPainter painter;
    private readonly List<Blob> previewBlobs = new(1);
    private int addKind;
    private readonly Dictionary<string, BoneXf> browse = new(256, StringComparer.Ordinal);
    private string boneFilter = string.Empty;
    private string nameInput = string.Empty;

    // Auto-fit runs in the background; the result is applied to whichever rule
    // has fitRule's Id once it lands.
    private Task<MeshExtents.FitResult>? fitTask;
    private Guid fitRule;
    private string fitKey = string.Empty;
    private string? fitPlayer;
    private string fitNote = string.Empty;
    private string fitDetail = string.Empty;

    // Picking a surface anchor: armed for one rule and one character, fired
    // by the next left click that lands on the game rather than on ImGui.
    private Guid? pickRule;
    private ulong pickTarget;
    private Guid pickNoteRule;
    private string pickNote = string.Empty;

    private bool dirty;

    private static readonly (string Label, TargetFilter Value)[] FilterOptions =
    {
        ("Everyone",                             TargetFilter.Everyone),
        ("Everyone but me",                      TargetFilter.EveryoneButMe),
        ("Whitelist (only names below)",         TargetFilter.Whitelist),
        ("Blacklist (everyone but names below)", TargetFilter.Blacklist),
    };

    public ConfigWindow(Configuration cfg, Occlusion occlusion, MeshCover meshCover, EffectPainter painter)
        : base("BoneCensor###bonecensor")
    {
        this.cfg = cfg;
        this.occlusion = occlusion;
        this.meshCover = meshCover;
        this.painter = painter;
        Size = new Vector2(600, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        PollFit();
        PollPick();

        if (ImGui.Checkbox("Enabled", ref cfg.Enabled)) Changed();
        ImGui.SameLine();
        if (ImGui.Checkbox("Debug markers", ref cfg.DebugMarkers)) Changed();

        if (ImGui.BeginTabBar("##tabs"))
        {
            DrawTabs();
            ImGui.EndTabBar();
        }

        // Sliders and drags report a change every frame while held; write the
        // file once the user lets go instead of ~60 times a second.
        if (dirty && !ImGui.IsAnyItemActive()) Flush();
    }

    public override void OnClose()
    {
        pickRule = null;
        Flush();
    }

    private void Changed() => dirty = true;

    private void Flush()
    {
        if (!dirty) return;
        dirty = false;
        cfg.Save();
    }

    private void DrawTabs()
    {
        if (ImGui.BeginTabItem("Targets"))   { DrawTargets();     ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Rules"))     { DrawRules();       ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Style"))     { DrawStyle();       ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Coverage"))  { DrawCoverage();    ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Occlusion")) { DrawOcclusion();   ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Bodies"))    { DrawBodies();      ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Bones"))     { DrawBoneBrowser(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Debug"))     { DrawDebug();       ImGui.EndTabItem(); }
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
                Changed();
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        Help("Everyone and Blacklist include you; Whitelist includes you if your name is listed.");

        if (cfg.Filter is TargetFilter.Whitelist or TargetFilter.Blacklist)
            DrawNameList();

        ImGui.Separator();

        if (ImGui.SliderFloat("Max distance (m)", ref cfg.MaxDistance, 2f, 60f)) Changed();
        if (ImGui.SliderInt("Max regions per frame", ref cfg.MaxRegionsPerFrame, 4, 256)) Changed();
        ImGui.SameLine();
        Help("Hard cap on blobs drawn per frame. Lower this first if crowded zones stutter.");

        ImGui.Separator();

        if (ImGui.Checkbox("Cover whole body if the skeleton can't be read", ref cfg.FailSafeFullBody))
            Changed();
        if (ImGui.Checkbox("Disable during cutscenes", ref cfg.DisableInCutscene)) Changed();
        if (ImGui.Checkbox("Disable in group pose", ref cfg.DisableInGpose)) Changed();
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
                Changed();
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
                Changed();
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
            Changed();
        }
    }

    // ================= rules =================

    private void DrawRules()
    {
        if (ImGui.Button("Add rule"))
        {
            cfg.Rules.Add(new CensorRule());
            Changed();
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
                ImGui.SameLine();
                if (ImGui.Button("Delete")) deleteAt = ri;

                if (ImGui.InputText("Name", ref rule.Name, 64)) Changed();

                // ---- placement ----
                ImGui.Separator();

                if (ImGui.InputText("Bone A", ref rule.BoneA, 64)) Changed();
                if (ImGui.InputText("Bone B (optional, makes a capsule)", ref rule.BoneB, 64)) Changed();

                var sp = (int)rule.Space;
                if (ImGui.Combo("Offset space", ref sp, "World\0Body frame\0Bone local\0"))
                {
                    rule.Space = (OffsetSpace)sp;
                    Changed();
                }

                if (ImGui.DragFloat3("Offset", ref rule.Offset, 0.005f)) Changed();
                if (ImGui.DragFloat("Radius", ref rule.Radius, 0.002f, 0.01f, 1f)) Changed();

                if (Svc.Targets.Target is ICharacter pTgt && PlayerKey.For(pTgt) is { } pk &&
                    rule.Players.ContainsKey(pk))
                    ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f),
                                      $"Your target ({pk}) uses a player override - edit it below.");

                if (ImGui.Checkbox("Scale with bone", ref rule.ScaleWithBone)) Changed();
                ImGui.SameLine();
                Help("Follows the bone's live scale, which already includes Customize+.");

                if (ImGui.Checkbox("Mirror X on _r bones", ref rule.MirrorRight)) Changed();

                if (ImGui.SliderFloat("Bust sensitivity", ref rule.BustSensitivity, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("Scales the offset by the vanilla bust slider. ~0.4 on chest rules, 0 elsewhere.");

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
                         "Switching a rule to bone-local space clears its overrides, since they " +
                         "were saved in the old space.");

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

                        if (rule.Overrides.ContainsKey(t.Key))
                        {
                            ImGui.SameLine();
                            if (ImGui.Button("Clear override"))
                            {
                                rule.Overrides.Remove(t.Key);
                                Changed();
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
            cfg.Rules.RemoveAt(d);
            Changed();
        }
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

            var sp = (int)po.Space;
            if (ImGui.Combo("Offset space", ref sp, "World\0Body frame\0Bone local\0"))
            {
                po.Space = (OffsetSpace)sp;
                Changed();
            }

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

    // ================= style =================

    private const string ShapeNames = "Circle\0Rounded square\0Square\0";
    private const string KindNames = "Blur\0Mosaic\0Box\0Bars\0Sticker\0Noise\0Text\0Glitch\0Pixelate\0";
    private static readonly string[] KindLabels = { "Blur", "Mosaic", "Box", "Bars", "Sticker", "Noise", "Text", "Glitch", "Pixelate" };

    private void DrawStyle()
    {
        ImGui.TextWrapped("Styles are effect stacks that rules link to: change a style and every rule " +
                          "using it changes with it. A rule can also have its own stack instead. " +
                          "Layers are drawn top of the list first, each one over the last.");
        ImGui.Separator();

        if (ImGui.CollapsingHeader($"Default ({Uses(Guid.Empty)} rules)###style-default"))
        {
            ImGui.PushID("style-default");
            ImGui.TextDisabled("Used by rules with no style of their own, and when a style is deleted.");
            DrawEffectStack(cfg.DefaultEffects, RegionShape.Circle);
            ImGui.PopID();
        }

        CensorStyle? delete = null, duplicate = null;
        foreach (var st in cfg.Styles)
        {
            ImGui.PushID(st.Id.ToString());
            if (ImGui.CollapsingHeader($"{st.Name} ({Uses(st.Id)} rules)###style"))
            {
                if (ImGui.InputText("Name", ref st.Name, 64)) Changed();
                if (ImGui.Button("Duplicate")) duplicate = st;
                ImGui.SameLine();
                if (ImGui.Button("Delete")) delete = st;
                ImGui.SameLine();
                Help("Rules using a deleted style go back to the default.");
                DrawEffectStack(st.Effects, RegionShape.Circle);
            }

            ImGui.PopID();
        }

        if (delete != null) { cfg.Styles.Remove(delete); Changed(); }
        if (duplicate != null) { cfg.Styles.Add(CopyStyle(duplicate.Effects, $"{duplicate.Name} copy")); Changed(); }

        ImGui.Separator();
        if (ImGui.Button("New style"))
        {
            cfg.Styles.Add(CopyStyle(cfg.DefaultEffects, $"Style {cfg.Styles.Count + 1}"));
            Changed();
        }

        ImGui.SameLine();
        Help("Starts as a copy of the default stack.");
    }

    private int Uses(Guid style)
    {
        var n = 0;
        foreach (var r in cfg.Rules)
            if (r.Effects.Count == 0 && (style == Guid.Empty ? cfg.StyleById(r.StyleId) == null : r.StyleId == style))
                n++;
        return n;
    }

    private static CensorStyle CopyStyle(List<CensorEffect> from, string name)
    {
        var st = new CensorStyle { Name = name };
        foreach (var e in from) st.Effects.Add(e.Clone());
        return st;
    }

    /// Default, a named style, or this rule's own stack.
    private void DrawRuleStyle(CensorRule rule)
    {
        var linked = cfg.StyleById(rule.StyleId);
        var current = rule.Effects.Count > 0 ? "Custom (this rule only)" : linked?.Name ?? "Default";

        if (ImGui.BeginCombo("Style", current))
        {
            if (ImGui.Selectable("Default", rule.Effects.Count == 0 && linked == null))
            {
                rule.Effects.Clear();
                rule.StyleId = Guid.Empty;
                Changed();
            }

            foreach (var st in cfg.Styles)
            {
                ImGui.PushID(st.Id.ToString());
                if (ImGui.Selectable(st.Name, rule.Effects.Count == 0 && linked == st))
                {
                    rule.Effects.Clear();
                    rule.StyleId = st.Id;
                    Changed();
                }

                ImGui.PopID();
            }

            if (ImGui.Selectable("Custom (this rule only)", rule.Effects.Count > 0) && rule.Effects.Count == 0)
            {
                // Starts from what the rule looks like now.
                foreach (var e in cfg.EffectsFor(rule)) rule.Effects.Add(e.Clone());
                if (rule.Effects.Count == 0) rule.Effects.Add(new CensorEffect());
                rule.StyleId = Guid.Empty;
                Changed();
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        Help("Link the rule to a style so it changes with every other rule on that style, or pick " +
             "Custom to give this rule layers of its own. Styles are edited in the Style tab.");

        if (rule.Effects.Count > 0)
        {
            if (ImGui.Button("Save as a new style"))
            {
                var st = CopyStyle(rule.Effects, rule.Name);
                cfg.Styles.Add(st);
                rule.Effects.Clear();
                rule.StyleId = st.Id;
                Changed();
            }

            ImGui.SameLine();
            Help("Turns these layers into a named style and links this rule to it, so other rules can use it too.");

            DrawEffectStack(rule.Effects, rule.Shape);
        }
        else
        {
            ImGui.TextDisabled("Edit this style in the Style tab. Preview with this rule's shape:");
            DrawPreview(cfg.EffectsFor(rule), rule.Shape);
        }
    }

    /// Edits one stack in place: add, remove, reorder, toggle and tune layers,
    /// with a live preview painted the same way the renderer paints regions.
    private void DrawEffectStack(List<CensorEffect> stack, RegionShape shape)
    {
        DrawPreview(stack, shape);

        int? remove = null, up = null, down = null;

        for (var i = 0; i < stack.Count; i++)
        {
            var e = stack[i];
            ImGui.PushID($"fx{i}");

            if (ImGui.Checkbox("##on", ref e.Enabled)) Changed();
            ImGui.SameLine();
            var open = ImGui.TreeNode($"{i + 1}. {KindLabels[(int)e.Kind]}###node");

            ImGui.SameLine();
            if (i == 0) ImGui.BeginDisabled();
            if (ImGui.ArrowButton("##up", ImGuiDir.Up)) up = i;
            if (i == 0) ImGui.EndDisabled();

            ImGui.SameLine();
            if (i == stack.Count - 1) ImGui.BeginDisabled();
            if (ImGui.ArrowButton("##down", ImGuiDir.Down)) down = i;
            if (i == stack.Count - 1) ImGui.EndDisabled();

            ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) remove = i;

            if (open)
            {
                DrawEffect(e);
                ImGui.TreePop();
            }

            ImGui.PopID();
        }

        if (remove is { } r) { stack.RemoveAt(r); Changed(); }
        if (up is { } u) { (stack[u - 1], stack[u]) = (stack[u], stack[u - 1]); Changed(); }
        if (down is { } d) { (stack[d + 1], stack[d]) = (stack[d], stack[d + 1]); Changed(); }

        ImGui.SetNextItemWidth(140f);
        ImGui.Combo("##addkind", ref addKind, KindNames);
        ImGui.SameLine();
        if (ImGui.Button("Add layer"))
        {
            stack.Add(CensorEffect.Create((EffectKind)addKind));
            Changed();
        }

        if (stack.Count == 0 || !stack.Exists(e => e.Enabled))
            ImGui.TextDisabled("No layers on: regions fall back to a plain blur, so nothing is left uncovered.");
    }

    private void DrawPreview(List<CensorEffect> stack, RegionShape shape)
    {
        const float Size = 110f;
        var at = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Size * 2f + 16f, Size));

        // A checker behind the right swatch shows what the layers let through.
        var dl = ImGui.GetWindowDrawList();
        var right = at + new Vector2(Size + 16f, 0f);
        const float Check = 11f;
        for (var y = 0; y < (int)(Size / Check); y++)
        for (var x = 0; x < (int)(Size / Check); x++)
        {
            var col = ((x + y) & 1) == 0 ? 0xFFD0D0D0u : 0xFF404040u;
            var p = right + new Vector2(x * Check, y * Check);
            dl.AddRectFilled(p, p + new Vector2(Check), col);
        }

        foreach (var origin in new[] { at, right })
        {
            var c = origin + new Vector2(Size * 0.5f);
            previewBlobs.Clear();
            previewBlobs.Add(Blob.Of(c, Size * 0.5f - 2f, shape));
            painter.Paint(dl, previewBlobs, new PaintTarget(c, Size * 0.5f - 2f, 0f, 7), stack);
        }
    }

    private void DrawEffect(CensorEffect e)
    {
        var kind = (int)e.Kind;
        if (ImGui.Combo("Kind", ref kind, KindNames))
        {
            e.Kind = (EffectKind)kind;
            Changed();
        }

        if (e.Kind is not (EffectKind.Sticker or EffectKind.Text) || e is { Kind: EffectKind.Text, Wall: true })
        {
            var shape = (int)e.Shape;
            if (ImGui.Combo("Layer shape", ref shape, "Same as the region\0Circle\0Rounded square\0Square\0"))
            {
                e.Shape = (LayerShape)shape;
                Changed();
            }

            if (ImGui.SliderFloat("Layer size", ref e.Size, 0.25f, 2.5f, "%.2fx")) Changed();
            ImGui.SameLine();
            Help("Grows or shrinks just this layer around the region's centre.");

            if (ImGui.SliderFloat("Feather", ref e.Feather, 0f, 1f, "%.2f")) Changed();
            ImGui.SameLine();
            Help("Softens the edge: the outer part of the layer fades out, as a share of its radius. " +
                 "0 = hard edge. The faded rim hides less, so grow the layer to make up for it. " +
                 "Blur and Mosaic fade in a few steps rather than smoothly.");
        }

        switch (e.Kind)
        {
            case EffectKind.Blur:
                if (ImGui.SliderFloat("Strength", ref e.BlurStrength, 0.5f, 16f)) Changed();
                if (ImGui.ColorEdit4("Tint", ref e.Tint)) Changed();
                if (ImGui.SliderFloat("Grain", ref e.Grain, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("Dalamud's built-in grain over the blur, hides banding. Its default is 0.17.");
                break;

            case EffectKind.Mosaic:
                if (ImGui.SliderFloat("Blur strength", ref e.BlurStrength, 4f, 16f)) Changed();
                if (ImGui.ColorEdit4("Tint", ref e.Tint)) Changed();
                if (ImGui.SliderFloat("Cell (px)", ref e.CellSize, 3f, 48f)) Changed();
                if (ImGui.SliderFloat("Grid alpha", ref e.GridAlpha, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("A blur with a pixel grid over it. For real blocks of the image underneath, use Pixelate.");
                break;

            case EffectKind.Pixelate:
                if (ImGui.SliderFloat("Cell (px)", ref e.CellSize, 2f, 48f)) Changed();
                Opacity(e);
                ImGui.SameLine();
                Help("Real pixelation of the game image: each cell is one colour taken from the frame. " +
                     "Big regions get bigger cells than asked for. Plugin windows aren't captured, so " +
                     "layers under this one don't show through it. Shows a blur until the first frame is captured.");
                break;

            case EffectKind.Box:
                if (ImGui.ColorEdit4("Colour", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Outline (px)", ref e.OutlineWidth, 0f, 12f)) Changed();
                if (e.OutlineWidth > 0f && ImGui.ColorEdit4("Outline colour", ref e.OutlineColor)) Changed();
                break;

            case EffectKind.Bars:
                if (ImGui.ColorEdit4("Colour", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderInt("Bars", ref e.Count, 1, 12)) Changed();
                if (ImGui.SliderFloat("Thickness", ref e.Fill, 0.05f, 1f)) Changed();
                ImGui.SameLine();
                Help("Share of each bar's slot that is filled. 1 = solid.");
                Angle(e);
                break;

            case EffectKind.Sticker:
                if (ImGui.InputText("Image or folder", ref e.Path, 260)) Changed();
                ImGui.SameLine();
                Help("A PNG or JPG, or a folder of them: each character then gets one picked from it, " +
                     "and keeps it. When nothing loads, the region is filled with the colour below.");
                if (e.Path.Length > 0 && !System.IO.File.Exists(e.Path) && !System.IO.Directory.Exists(e.Path))
                    ImGui.TextDisabled("Not found - falls back to the fill colour.");
                if (ImGui.ColorEdit4("Fill if missing", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Size", ref e.Scale, 0.2f, 2f)) Changed();
                if (ImGui.Checkbox("Keep proportions", ref e.KeepAspect)) Changed();
                Angle(e);
                if (System.IO.Directory.Exists(e.Path)) Cycle(e, "images in the folder");
                Sync(e);
                break;

            case EffectKind.Noise:
                if (ImGui.ColorEdit4("Tint", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Grain (px)", ref e.GrainSize, 1f, 12f)) Changed();
                if (ImGui.Checkbox("Monochrome", ref e.Monochrome)) Changed();
                if (ImGui.SliderFloat("Updates / s", ref e.Speed, 0f, 60f)) Changed();
                ImGui.SameLine();
                Help("0 = still. Large regions get coarser grain than asked for.");
                Sync(e);
                break;

            case EffectKind.Text:
                if (ImGui.InputTextMultiline("Text##lines", ref e.Text, 2048, new Vector2(-1f, 70f))) Changed();
                ImGui.TextDisabled("One option per line.");
                if (ImGui.Checkbox("Wall of text", ref e.Wall)) Changed();
                ImGui.SameLine();
                Help("Fills the whole layer with rows of the text, repeated edge to edge. With several " +
                     "lines, each row starts on the next one.");
                Cycle(e, e.Wall ? "line the rows start from" : "lines");
                Sync(e);
                if (ImGui.ColorEdit4("Colour", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Outline (px)", ref e.OutlineWidth, 0f, 6f)) Changed();
                if (e.OutlineWidth > 0f && ImGui.ColorEdit4("Outline colour", ref e.OutlineColor)) Changed();

                if (e.Wall)
                {
                    if (ImGui.SliderInt("Rows", ref e.Rows, 1, 20)) Changed();
                    ImGui.SameLine();
                    Help("Rows across the region's height; more rows means smaller text.");
                    if (ImGui.SliderFloat("Drift", ref e.Scroll, -1f, 1f, "%.2f")) Changed();
                    ImGui.SameLine();
                    Help("Rows slide sideways, every other row the opposite way. In region widths " +
                         "per second; 0 = still.");
                }
                else if (ImGui.SliderFloat("Width", ref e.Scale, 0.2f, 2f)) Changed();

                Angle(e);

                if (ImGui.Checkbox("Shadow", ref e.Shadow)) Changed();
                if (e.Shadow)
                {
                    if (ImGui.ColorEdit4("Shadow colour", ref e.ShadowColor)) Changed();
                    if (ImGui.SliderFloat2("Shadow offset", ref e.ShadowOffset, -0.3f, 0.3f, "%.2f")) Changed();
                    ImGui.SameLine();
                    Help("Right and down, as a share of the text's height. It keeps falling the same " +
                         "way on screen when the text turns.");
                    if (ImGui.SliderFloat("Shadow softness", ref e.ShadowSoftness, 0f, 1f, "%.2f")) Changed();
                }
                break;

            case EffectKind.Glitch:
                Opacity(e);
                if (ImGui.SliderInt("Bands", ref e.Count, 1, 24)) Changed();
                if (ImGui.SliderFloat("Shift", ref e.Intensity, 0f, 1f)) Changed();
                if (ImGui.SliderFloat("Updates / s", ref e.Speed, 0f, 60f)) Changed();
                ImGui.SameLine();
                Help("Colour-split bands that jump around. They don't move the real image, so put a " +
                     "blur under this layer.");
                Sync(e);
                break;
        }
    }

    private void Cycle(CensorEffect e, string what)
    {
        var mode = (int)e.Cycle;
        if (ImGui.Combo("Choose", ref mode,
                        "One pick, never changes\0In order, on a timer\0Random, on a timer\0" +
                        "Next each time it's shown\0Random each time it's shown\0"))
        {
            e.Cycle = (CycleMode)mode;
            Changed();
        }

        ImGui.SameLine();
        Help($"How the {what} are chosen. \"Shown\" means the region comes back into view: after being " +
             "hidden behind something, off screen, or out of range.");

        if (e.Cycle is CycleMode.InOrder or CycleMode.Random &&
            ImGui.SliderFloat("Every", ref e.CycleSeconds, 0.2f, 30f, "%.1f s")) Changed();
    }

    private void Sync(CensorEffect e)
    {
        if (ImGui.Checkbox("Same on every region", ref e.Sync)) Changed();
        ImGui.SameLine();
        Help("Every region using this layer shows the same pick and pattern at the same time, " +
             "e.g. both chest regions say the same thing. Off: each region and character chooses " +
             "on its own. The \"each time it's shown\" modes still count per region.");
    }

    private void Opacity(CensorEffect e)
    {
        if (ImGui.SliderFloat("Opacity", ref e.Opacity, 0f, 1f)) Changed();
    }

    private void Angle(CensorEffect e)
    {
        if (ImGui.SliderFloat("Angle", ref e.Angle, -180f, 180f, "%.0f deg")) Changed();
        if (ImGui.Checkbox("Follow the body", ref e.FollowBody)) Changed();
        ImGui.SameLine();
        Help("Measure the angle from the character's left-right axis instead of the screen, so it " +
             "turns with them.");
    }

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

    // ================= bodies =================

    private void DrawBodies()
    {
        foreach (RaceMask r in Enum.GetValues<RaceMask>())
        {
            if (r is RaceMask.None or RaceMask.All) continue;

            var on = (cfg.Races & r) != 0;
            if (!ImGui.Checkbox(r.ToString(), ref on)) continue;

            cfg.Races = on ? cfg.Races | r : cfg.Races & ~r;
            Changed();
        }

        ImGui.Separator();

        var g = (int)cfg.Gender;
        if (ImGui.Combo("Body type", ref g, "Any\0Masculine only\0Feminine only\0"))
        {
            cfg.Gender = (GenderFilter)g;
            Changed();
        }

        var mb = (int)cfg.MinBust;
        if (ImGui.SliderInt("Minimum bust slider", ref mb, 0, 100))
        {
            cfg.MinBust = (byte)mb;
            Changed();
        }

        if (ImGui.Checkbox("Skip characters whose appearance can't be read", ref cfg.SkipUnknownRace))
            Changed();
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
