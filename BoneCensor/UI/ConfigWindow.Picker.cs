using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;

namespace BoneCensor;

/// The bone picker: its own window, drawn by the settings window, whose
/// rules, locks and saving it shares.
internal sealed class BonePickerWindow : Window
{
    private readonly ConfigWindow host;

    public BonePickerWindow(ConfigWindow host) : base("Bone picker###bonecensor-picker")
    {
        this.host = host;
        Size = new Vector2(460, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(320, 380), MaximumSize = new Vector2(float.MaxValue) };
    }

    public override void PreDraw() => host.PickerPreDraw();
    public override void PostDraw() => ThemeStyle.Pop();
    public override void Draw() => host.DrawPicker();
    public override void OnClose() => host.PickerClosed();
}

internal sealed partial class ConfigWindow
{
    internal void PickerPreDraw() => ThemeStyle.Push(CurrentPalette());

    internal void PickerClosed()
    {
        if (dirty) Flush();
    }

    /// The picker's contents: which rule, the figure, and its bones.
    internal void DrawPicker()
    {
        ThemeStyle.PushContent();
        try
        {
            Ui.Fonts = themeFonts;
            DrawPickerContents();

            // Saved the same way as the settings window, which may be closed.
            if (dirty && !ImGui.IsAnyItemActive()) Flush();
        }
        finally
        {
            ThemeStyle.PopContent();
        }
    }

    private void DrawPickerContents()
    {
        if (cfg.Rules.Count == 0)
        {
            ImGui.TextDisabled("No rules yet: add one on the Regions tab.");
            return;
        }

        // The same rule the Regions tab has selected, both ways.
        var rule = cfg.Rules.Find(r => r.Id == selectedRule) ?? cfg.Rules[0];
        selectedRule = rule.Id;
        ImGui.SetNextItemWidth(-ImGui.GetFontSize() * 3f);
        if (ImGui.BeginCombo("Rule", RuleLabel(rule)))
        {
            foreach (var r in cfg.Rules)
            {
                ImGui.PushID(r.Id.ToString());
                if (ImGui.Selectable(RuleLabel(r), r.Id == rule.Id)) selectedRule = r.Id;
                ImGui.PopID();
            }

            ImGui.EndCombo();
        }

        // Players only: everyone this is for is one of the playable races.
        // Frozen, the pose taken when it was ticked stays until it's unticked.
        if (!pickerFrozen || pickerPose == null)
        {
            ICharacter? chr = Svc.Targets.Target as IPlayerCharacter ?? Svc.Objects.LocalPlayer;
            if (chr == null || !TakePose(chr))
            {
                pickerFrozen = false;
                ImGui.TextDisabled("No skeleton to show: target a player, or be logged in.");
                return;
            }
        }

        var pose = pickerPose!;
        var v = skeletonView;
        v.Highlight = labBone;
        v.DrawToolbar(pickerFrozen ? $"{pose.Name}'s pose, frozen" : $"{pose.Name}'s skeleton",
                      "Click a bone for the rule's Bone A, right-click one for Bone B. The shaded shape is " +
                      "where the rule's region sits from Bone A's offset and radius, without auto-fit or a " +
                      "surface anchor. With no player targeted, it shows you.",
                      true);
        // Beside the toolbar when it fits, under it otherwise.
        ImGui.SameLine();
        var need = ImGui.CalcTextSize("Freeze pose").X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X;
        if (ImGui.GetContentRegionAvail().X < need) ImGui.NewLine();
        ImGui.Checkbox("Freeze pose", ref pickerFrozen);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Holds the figure as it is now, so it stops moving with their animation and " +
                             "stays when you change target. The region still follows the rule's settings.");

        // The figure takes what's left above the bones line.
        var avail = ImGui.GetContentRegionAvail();
        var footer = ImGui.GetFrameHeightWithSpacing() * (rule.Blanket ? 4f : 3f) + 4f;
        var size = new Vector2(avail.X, MathF.Max(avail.Y - footer, 160f));
        var locked = Locked(ControlAreas.Regions);
        PlaceOnPose(rule, pose);
        if (v.Draw("##skeleton", pose.Bones, pose.Facing, pickerMarksA, pickerMarksB, pickerRegions, size, !locked)
            is { } pick)
            SetBone(rule, pick.Bone, pick.AsB);

        if (locked) ImGui.BeginDisabled();
        DrawBlanket(rule);
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 9f);
        DrawBodyType(rule);
        if (locked) ImGui.EndDisabled();

        ImGui.TextUnformatted($"Bone A: {(rule.BoneA.Length > 0 ? rule.BoneA : "-")}");
        ImGui.SameLine();
        ImGui.TextUnformatted($"   Bone B: {(rule.BoneB.Length > 0 ? rule.BoneB : "-")}");
        if (rule.BoneB.Length > 0 && !locked)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Clear B")) SetBone(rule, string.Empty, true);
        }

        if (locked)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(locked: someone controls your regions)");
        }
    }

    /// A character's bones and what placing a region on them needs, taken
    /// at one moment so the picker can hold it still.
    private sealed class PickerPose
    {
        public readonly List<BoneNode> Bones = new(512);
        public readonly Dictionary<string, BoneXf> ByName = new(512, StringComparer.Ordinal);
        public Vector3 Facing;
        public string Name = string.Empty;
        public CharacterTraits Traits;
        public string? Key;
    }

    private PickerPose? pickerPose;
    private bool pickerFrozen;

    /// Reads `chr`'s pose into pickerPose; false when there's no skeleton.
    private bool TakePose(ICharacter chr)
    {
        var pose = pickerPose ??= new PickerPose();
        if (!SkeletonReader.TryGetTree(chr.Address, pose.Bones)) return false;

        pose.ByName.Clear();
        foreach (var b in pose.Bones) pose.ByName.TryAdd(b.Name, b.Xf);
        pose.Facing = new Vector3(MathF.Sin(chr.Rotation), 0f, MathF.Cos(chr.Rotation));
        pose.Name = chr.Name.TextValue;
        pose.Traits = CharacterTraits.Read(chr);
        pose.Key = PlayerKey.For(chr);
        return true;
    }

    // What PlaceOnPose found: the bones marked A and B and the regions.
    private readonly List<string> pickerMarksA = new(4), pickerMarksB = new(4);
    private readonly List<SkeletonView.Region> pickerRegions = new(4);
    private readonly List<CensorRule> pickerCopies = new(4);

    /// The rule's regions on the pose, as the renderer draws them: a blanket
    /// rule as its copies, each kept only where the skeleton has its bone
    /// and no better one. Before auto-fit and surface anchors. A rule not
    /// for this body type still shows where it would go.
    private void PlaceOnPose(CensorRule rule, PickerPose pose)
    {
        pickerMarksA.Clear();
        pickerMarksB.Clear();
        pickerRegions.Clear();
        pickerCopies.Clear();
        if (rule.Blanket && RuleSides.HasCounterparts(rule.BoneA)) RuleSides.AddCopies(rule, pickerCopies);
        else pickerCopies.Add(rule);

        foreach (var c in pickerCopies)
        {
            if (RuleSides.Skip(c, pose.ByName)) continue;
            if (pose.ByName.ContainsKey(c.BoneA) || c == rule) pickerMarksA.Add(c.BoneA);
            if (c.BoneB.Length > 0 && c.Anchor == null) pickerMarksB.Add(c.BoneB);
            if (RegionOf(c, pose) is { } r) pickerRegions.Add(r);
        }
    }

    /// Where one rule's region lands on the pose.
    private static SkeletonView.Region? RegionOf(CensorRule rule, PickerPose pose)
    {
        var bones = pose.ByName;
        if (!bones.TryGetValue(rule.BoneA, out var a)) return null;

        var rr = RulePlacement.Resolve(rule, pose.Traits, pose.Key);
        var frame = BodyFrame.Build(bones, pose.Facing);
        var bust = RulePlacement.BustBoost(rule, pose.Traits);

        var pa = RulePlacement.Apply(rr.Space, a, RulePlacement.Mirror(rule, rule.BoneA, rr.Offset),
                                     RulePlacement.OffsetScale(rule, rr.Space, a, bust), frame);
        Vector3? pb = null;
        if (rule.Anchor == null && !string.IsNullOrEmpty(rule.BoneB) && bones.TryGetValue(rule.BoneB, out var b))
            pb = RulePlacement.Apply(rr.Space, b, RulePlacement.Mirror(rule, rule.BoneB, rr.Offset),
                                     RulePlacement.OffsetScale(rule, rr.Space, b, bust), frame);

        return new SkeletonView.Region(pa, pb, rr.Radius * RulePlacement.RadiusScale(rule, a, bust));
    }

    /// Sets a rule's Bone A or B. A bone can't be both: choosing A's bone for
    /// B, or B's again, clears B; choosing B's bone for A moves it to A.
    private void SetBone(CensorRule rule, string bone, bool asB)
    {
        if (asB)
        {
            rule.BoneB = bone == rule.BoneB || bone == rule.BoneA ? string.Empty : bone;
        }
        else
        {
            if (bone == rule.BoneA) return;
            rule.BoneA = bone;
            if (rule.BoneB == bone) rule.BoneB = string.Empty;
        }

        Changed();
    }
}
