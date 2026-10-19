using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// A text layer's lines as captions: bubbles that turn on or off when
/// clicked, a box to add more, and the plain text box for bulk edits.
internal sealed partial class ConfigWindow
{
    private void DrawCaptions(CensorEffect e)
    {
        var lines = TextLines.Split(e.Text);
        var meta = TextLines.ReadMeta(e.TextMeta);
        var off = new HashSet<string>(TextLines.Split(e.TextOff), StringComparer.Ordinal);
        var onCount = lines.FindAll(l => !off.Contains(l)).Count;

        ImGui.TextUnformatted($"Captions - {onCount} of {lines.Count} on");
        ImGui.SameLine();
        Help("Click a caption to turn it on or off, x deletes it, right-click it to set its chance " +
             "and body parts. Only captions that are on are drawn; Choose below picks between them.");

        if (captionsAsText == e)
        {
            // Room to keep typing past an imported list, which can be long.
            if (ImGui.InputTextMultiline("##lines", ref e.Text, Math.Max(2048, e.Text.Length + 1024),
                                         new Vector2(-1f, 120f))) Changed();
            ImGui.TextDisabled("One caption per line. Captions turned off stay off.");
        }
        else
        {
            DrawCaptionBubbles(e, lines, off, meta);
            DrawCaptionInput(e, lines, off);
        }

        if (lines.Count > 0 && onCount == 0) ImGui.TextDisabled("All captions are off, so nothing is drawn.");

        if (ImGui.SmallButton("All on") && off.Count > 0)
        {
            e.TextOff = string.Empty;
            Changed();
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("All off") && lines.Count > 0)
        {
            e.TextOff = TextLines.Join(lines);
            Changed();
        }

        ImGui.SameLine();
        if (ImGui.SmallButton(captionsAsText == e ? "Show as bubbles" : "Edit as text"))
            captionsAsText = captionsAsText == e ? null : e;

        ImGui.SameLine();
        if (ImGui.SmallButton("Import captions (.json)...")) PickCaptions(e);
        ImGui.SameLine();
        Help("Replaces the captions with those in a caption collection .json, all turned on, each " +
             "with its chance and the body parts it's for (its content types). Tags aren't used.");

        if (captionEffect != e || captionNote.Length == 0) return;

        ImGui.TextDisabled(captionNote);
        if (captionUndo is not { } undo) return;

        ImGui.SameLine();
        if (!ImGui.SmallButton("Undo##captions")) return;

        (e.Text, e.TextOff, e.TextMeta) = undo;
        captionUndo = null;
        captionNote = string.Empty;
        Changed();
    }

    private void DrawCaptionBubbles(CensorEffect e, List<string> lines, HashSet<string> off,
                                    Dictionary<string, (float Chance, PartFit Fit)> meta)
    {
        var height = Math.Clamp(lines.Count, 1, 6) * ImGui.GetFrameHeightWithSpacing() + 8f;
        if (!ImGui.BeginChild("##captions", new Vector2(-1f, height), true))
        {
            ImGui.EndChild();
            return;
        }

        if (lines.Count == 0) ImGui.TextDisabled("No captions yet - add one below.");

        var style = ImGui.GetStyle();
        var right = ImGui.GetContentRegionAvail().X;
        var x = 0f;
        int? toggle = null, remove = null;

        for (var i = 0; i < lines.Count; i++)
        {
            var (chance, fit) = meta.TryGetValue(lines[i], out var m) ? m : TextLines.Plain;
            var label = chance == 1f ? lines[i] : $"{lines[i]}  {chance:P0}";
            var w = ImGui.CalcTextSize(label).X + ImGui.CalcTextSize("x").X + style.FramePadding.X * 4f +
                    style.ItemInnerSpacing.X;

            // Wrap like words: next to the last bubble while it fits.
            if (i > 0 && x + style.ItemSpacing.X + w <= right)
            {
                ImGui.SameLine();
                x += style.ItemSpacing.X + w;
            }
            else
            {
                x = w;
            }

            // On is a plain button in the current Dalamud style; off borrows
            // its input-box colours and disabled text.
            var on = !off.Contains(lines[i]);
            ImGui.PushID(i);
            if (!on)
            {
                var colors = style.Colors;
                ImGui.PushStyleColor(ImGuiCol.Button, colors[(int)ImGuiCol.FrameBg]);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, colors[(int)ImGuiCol.FrameBgHovered]);
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, colors[(int)ImGuiCol.FrameBgActive]);
                ImGui.PushStyleColor(ImGuiCol.Text, colors[(int)ImGuiCol.TextDisabled]);
            }

            if (ImGui.Button($"{label}###cap")) toggle = i;
            Tip($"{(on ? "On - click to turn off" : "Off - click to turn on")}\n" +
                $"Chance {chance:0.###}, for {BodyPartMap.Describe(fit)}. Right-click to change.");
            if (ImGui.BeginPopupContextItem("##capmeta"))
            {
                if (DrawChoiceMeta("caption", ref chance, ref fit))
                {
                    meta[lines[i]] = (chance, fit);
                    e.TextMeta = TextLines.WriteMeta(lines, meta);
                    Changed();
                }

                ImGui.EndPopup();
            }

            ImGui.SameLine(0f, style.ItemInnerSpacing.X);
            if (ImGui.Button("x")) remove = i;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Delete");

            if (!on) ImGui.PopStyleColor(4);
            ImGui.PopID();
        }

        ImGui.EndChild();

        if (toggle is { } t)
        {
            if (!off.Remove(lines[t])) off.Add(lines[t]);
            e.TextOff = TextLines.Join(lines.FindAll(off.Contains));
            Changed();
        }

        if (remove is { } r)
        {
            var gone = lines[r];
            lines.RemoveAt(r);
            if (!lines.Contains(gone)) off.Remove(gone);
            e.Text = TextLines.Join(lines);
            e.TextOff = TextLines.Join(lines.FindAll(off.Contains));
            e.TextMeta = TextLines.WriteMeta(lines, meta);
            Changed();
        }
    }

    /// One caption's or sticker's chance and parts, in its right-click menu.
    /// True on a change.
    private static bool DrawChoiceMeta(string what, ref float chance, ref PartFit fit)
    {
        var changed = false;
        ImGui.SetNextItemWidth(160f);
        changed |= ImGui.SliderFloat("Chance", ref chance, 0f, 1f, "%.2f");
        ImGui.SameLine();
        Help($"How likely this {what} is next to the others when picked at random. 0 = never; " +
             "the in-order modes skip it too.");

        ImGui.TextUnformatted("Meant for");
        ImGui.SameLine();
        Help($"Rules set to one of these body parts prefer this {what}. Bare and Clothed say whether " +
             "it suits the part when mesh cover finds skin there or only cloth; while that isn't " +
             "known, either counts. Nothing ticked = any part.");

        if (ImGui.BeginTable("##fit", 3, ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("Part");
            ImGui.TableSetupColumn("Bare");
            ImGui.TableSetupColumn("Clothed");
            ImGui.TableHeadersRow();

            var bare = fit.Bare;
            var clothed = fit.Clothed;
            foreach (BodyParts p in Enum.GetValues<BodyParts>())
            {
                if (p == BodyParts.None) continue;
                ImGui.PushID((int)p);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(BodyPartMap.Label(p));
                ImGui.TableNextColumn();
                changed |= Flag("##bare", ref bare, p);
                ImGui.TableNextColumn();
                changed |= Flag("##clothed", ref clothed, p);
                ImGui.PopID();
            }

            fit = new PartFit(bare, clothed);
            ImGui.EndTable();
        }

        if (ImGui.SmallButton("Reset"))
        {
            (chance, fit) = TextLines.Plain;
            changed = true;
        }

        return changed;

        static bool Flag(string id, ref BodyParts set, BodyParts p)
        {
            var on = (set & p) != 0;
            if (!ImGui.Checkbox(id, ref on)) return false;
            set = on ? set | p : set & ~p;
            return true;
        }
    }

    private void DrawCaptionInput(CensorEffect e, List<string> lines, HashSet<string> off)
    {
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize("Add").X - ImGui.GetStyle().FramePadding.X * 2f -
                               ImGui.GetStyle().ItemSpacing.X);
        var entered = ImGui.InputTextWithHint("##newcaption", "New caption", ref captionInput, 256,
                                              ImGuiInputTextFlags.EnterReturnsTrue);
        if (entered) ImGui.SetKeyboardFocusHere(-1);    // keep typing the next one
        ImGui.SameLine();
        if (!(ImGui.Button("Add") | entered)) return;

        var add = captionInput.ReplaceLineEndings(" ").Trim();
        captionInput = string.Empty;
        if (add.Length == 0) return;

        // Adding one that's already there turns it on instead of repeating it.
        if (!lines.Contains(add)) lines.Add(add);
        off.Remove(add);
        e.Text = TextLines.Join(lines);
        e.TextOff = TextLines.Join(lines.FindAll(off.Contains));
        Changed();
    }
}
