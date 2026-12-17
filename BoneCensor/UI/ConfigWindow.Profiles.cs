using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Profiles: saving, switching to and editing copies of who is censored,
/// the regions and the looks.
internal sealed partial class ConfigWindow
{
    private string profileName = string.Empty;
    private string profileNote = string.Empty;
    private Profile? deleteProfile;

    /// Quick switching, in the top bar, once there are profiles.
    private void DrawProfileSwitch()
    {
        if (own.Profiles.Count == 0 || editing != null) return;

        ImGui.SameLine(0f, ImGui.GetStyle().ItemSpacing.X * 3f);
        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X * 0.3f, 180f));
        if (!ImGui.BeginCombo("##profile", "Switch profile...")) return;

        foreach (var p in own.Profiles)
        {
            ImGui.PushID(p.Id.ToString());
            if (ImGui.Selectable(p.Name)) SwitchTo(p);
            ImGui.PopID();
        }

        ImGui.EndCombo();
    }

    private void SwitchTo(Profile p)
    {
        var areas = Profiles.Switchable(own);
        Profiles.Restore(own, p, areas);
        profileNote = areas == ControlAreas.All
            ? $"Switched to \"{p.Name}\"."
            : $"Switched to \"{p.Name}\". What {ControlCodes.Who(own)} sets stayed as they set it.";
        Changed();
    }

    /// Says a profile is being edited, above the tabs.
    private void DrawEditingBar()
    {
        ImGui.TextColored(new Vector4(0.45f, 0.75f, 1f, 1f), $"Editing profile \"{editing!.Name}\"");
        Tip("The tabs below show this profile, not your own settings, and changes go into it as you " +
             "make them. What's censored right now doesn't change. Range, the server info bar and the " +
             "other tabs' settings aren't part of profiles.");
        ImGui.SameLine();
        if (ImGui.Button("Done editing")) StopEditing();
        ImGui.Spacing();
    }

    private void StartEditing(Profile p)
    {
        StopEditing();
        editing = p;
        cfg = Profiles.AsConfig(own, p);
        selectedRule = Guid.Empty;
        selectedStyle = Guid.Empty;
    }

    private void StopEditing()
    {
        if (editing == null) return;
        Flush();
        editing = null;
        cfg = own;
        selectedRule = Guid.Empty;
        selectedStyle = Guid.Empty;
    }

    private void DrawProfiles()
    {
        PageNote("Range, drawing and the other tabs aren't part of profiles. Switching never changes what a " +
                 "controller sets for you. The box at the top of the window switches too.");

        Heading("New profile");
        if (own.Profiles.Count < Profiles.MaxProfiles)
        {
            ImGui.InputTextWithHint("##newprofile", $"Profile {own.Profiles.Count + 1}", ref profileName, 64);
            ImGui.SameLine();
            if (ImGui.Button("Save current settings as a profile"))
            {
                var p = Profiles.Capture(own, profileName.Length > 0 ? profileName : $"Profile {own.Profiles.Count + 1}");
                own.Profiles.Add(p);
                profileName = string.Empty;
                profileNote = $"Saved \"{p.Name}\".";
                Changed();
            }
        }

        if (profileNote.Length > 0) ImGui.TextDisabled(profileNote);

        Heading("Your profiles");
        if (own.Profiles.Count == 0)
        {
            ImGui.TextDisabled("None yet. Set things up the way you want, then save them above.");
            return;
        }

        if (ImGui.BeginTable("##profiles", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed);

            foreach (var p in own.Profiles)
            {
                ImGui.PushID(p.Id.ToString());
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.InputText("##name", ref p.Name, 64)) Changed();
                ImGui.TextDisabled($"{p.Rules.Count} regions, {p.Styles.Count} styles" +
                                   (own.Control.SendProfile == p.Id ? " - your control codes use it" : ""));

                ImGui.TableNextColumn();
                if (ImGui.SmallButton("Switch to")) SwitchTo(p);
                Tip("Makes your settings this profile's. Parts a controller sets stay as they are.");
                ImGui.SameLine();
                if (ImGui.SmallButton("Edit")) StartEditing(p);
                Tip("Opens this profile in the Scope, Regions and Looks tabs without changing what's censored now.");
                ImGui.SameLine();
                if (ImGui.SmallButton("Update"))
                {
                    Profiles.Store(p, own);
                    profileNote = $"\"{p.Name}\" now holds your current settings.";
                    Changed();
                }

                Tip("Replaces this profile with your current settings.");
                ImGui.SameLine();
                if (ImGui.SmallButton("Delete")) deleteProfile = p;
                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        if (deleteProfile is not { } gone) return;
        own.Profiles.Remove(gone);
        if (own.Control.SendProfile == gone.Id) own.Control.SendProfile = Guid.Empty;
        profileNote = $"Deleted \"{gone.Name}\".";
        deleteProfile = null;
        Changed();
    }
}
