using System;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Scope tab: who gets censored, when, and which bodies.
internal sealed partial class ConfigWindow
{
    // ================= targets =================

    private void DrawTargets()
    {
        Heading("Who");
        var locked = BeginLock(ControlAreas.Who);

        var idx = Array.FindIndex(FilterOptions, o => o.Value == cfg.Filter);
        if (idx < 0) idx = 0;

        if (ImGui.BeginCombo("Who", FilterOptions[idx].Label))
        {
            for (var i = 0; i < FilterOptions.Length; i++)
            {
                if (!ImGui.Selectable(FilterOptions[i].Label, i == idx)) continue;
                cfg.Filter = FilterOptions[i].Value;
                Changed();
            }

            ImGui.EndCombo();
        }

        Tip("Everyone: every character in range, you included. Everyone but me: the same without " +
             "you, or your copies in cutscenes and group pose. Whitelist: only the names listed " +
             "below. Blacklist: everyone except the names listed below, you included unless your " +
             "name is listed.");

        if (ImGui.Checkbox("Players only (skip NPCs)", ref cfg.PlayersOnly)) Changed();
        Tip("Leaves NPCs and enemies alone. The copies of players the game uses in cutscenes and " +
             "group pose still count as those players, matched by name and appearance. The filter " +
             "above still decides which players are censored.");

        if (cfg.Filter is TargetFilter.Whitelist or TargetFilter.Blacklist)
            DrawNameList();

        if (own.Moodles.Enabled) DrawMoodleScope();

        EndLock(locked);
        Heading("Range");

        if (Slider("Max distance (m)", ref own.MaxDistance, 2f, 60f, Defaults.MaxDistance)) Changed();
        Tip("Characters further than this from you aren't censored. Lower it to save frame time " +
             "in crowds.");

        if (Advanced)
        {
            if (Slider("Max regions per frame", ref own.MaxRegionsPerFrame, 4, 256, Defaults.MaxRegionsPerFrame)) Changed();
            Tip("Hard cap on the pieces drawn per frame, so crowds can't stall the game. The Debug tab " +
                 "shows how often it's reached.");

            if (ImGui.Checkbox("Cover characters past the cap", ref own.CoverPastCap)) Changed();
            Tip("When the cap is reached, characters it left out (or only partly drew) get one cover " +
                 "over their whole body instead of their regions, in the look of their first region. " +
                 "The nearest characters are drawn first, so it falls on the furthest. It doesn't count " +
                 "against the cap. Off: they're left uncensored until there's room.");
        }

        MoreInAdvanced();
        Heading("When");

        locked = BeginLock(ControlAreas.Who);
        if (ImGui.Checkbox("Cover whole body if the skeleton can't be read", ref cfg.FailSafeFullBody))
            Changed();
        Tip("While a character's skeleton can't be read, for example as they load in, their whole " +
             "body is covered in the look of their first region. Off: they're left uncensored until it can be read.");
        if (ImGui.Checkbox("Disable during cutscenes", ref cfg.DisableInCutscene)) Changed();
        Tip("Nothing is censored while a cutscene plays.");
        if (ImGui.Checkbox("Disable in group pose", ref cfg.DisableInGpose)) Changed();
        Tip("Nothing is censored while you're in group pose (/gpose).");
        EndLock(locked);

    }

    /// Settings > Drawing: where the censor goes among the game's own
    /// layers, and the server info bar entry.
    private void DrawDrawingSettings()
    {
        Heading("Drawing");

        if (ImGui.Checkbox("Draw under the game's UI", ref own.DrawUnderGameUi)) Changed();
        Tip("Draws the censor into the game's own frame before its UI, so hotbars, chat, " +
             "nameplates and the target bar stay on top of it, and Pixelate doesn't pixelate them. " +
             "It's drawn from the frame's own camera and poses, so it doesn't trail behind moving " +
             "characters. Silhouette shapes need this on. " +
             "Off: the censor is an overlay over everything, plugin windows excepted.\n\n" +
             "This hooks the game's renderer (as Hearthlight does). If that isn't possible, for " +
             "example right after a game update, the censor stays an overlay and the reason shows here.");
        if (own.DrawUnderGameUi)
        {
            ImGui.Indent();
            if (ImGui.Checkbox("Under nameplates too", ref own.UnderNameplates)) Changed();
            Tip("Draws before the game's nameplates as well, so names, titles and markers over " +
                 "characters stay readable. Off: only the rest of the UI is on top. Turn it off if " +
                 "nameplates ever look wrong with it on.");
            ImGui.Unindent();
        }

        if (own.DrawUnderGameUi && painter.HasUnder && !painter.Under.Available)
            Warning($"Staying an overlay: {painter.Under.Status}.");

        Heading("Server info bar");

        if (ImGui.Checkbox("Show on/off in the server info bar", ref own.ShowInStatusBar)) Changed();
        Tip("Adds \"Censor: on\" to the bar at the top right of the screen. Left-click it to turn " +
             "censoring on or off, right-click it for these settings. Its tooltip shows what " +
             "censoring costs. Dalamud's own settings can also hide or move it.");
    }

    private void DrawNameList()
    {
        ImGui.Spacing();
        ImGui.TextDisabled($"{cfg.NameList.Count} name(s) - matching is case sensitive");
        Tip("Character names exactly as the game shows them, without the home world.");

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

        ImGui.SetNextItemWidth(Px(240f));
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

    // ================= bodies =================

    private void DrawBodies()
    {
        ImGui.TextUnformatted("Races to censor");
        Tip("Characters of an unticked race aren't censored.");

        // Four to a row, lined up in columns.
        var width = MathF.Min(ImGui.GetContentRegionAvail().X, ImGui.CalcItemWidth() + Px(180f));
        if (ImGui.BeginTable("##races", 4, ImGuiTableFlags.SizingStretchSame, new System.Numerics.Vector2(width, 0f)))
        {
            foreach (RaceMask r in Enum.GetValues<RaceMask>())
            {
                if (r is RaceMask.None or RaceMask.All) continue;

                ImGui.TableNextColumn();
                var on = (cfg.Races & r) != 0;
                if (!ImGui.Checkbox(r == RaceMask.AuRa ? "Au Ra" : r == RaceMask.Miqote ? "Miqo'te" : r.ToString(), ref on))
                    continue;

                cfg.Races = on ? cfg.Races | r : cfg.Races & ~r;
                Changed();
            }

            ImGui.EndTable();
        }

        ImGui.Spacing();

        var g = (int)cfg.Gender;
        if (ImGui.Combo("Body type", ref g, "Any\0Masculine only\0Feminine only\0"))
        {
            cfg.Gender = (GenderFilter)g;
            Changed();
        }

        Tip("Censor only characters with this body type, as set in their appearance.");

        var gen = (int)cfg.Genitals;
        if (ImGui.Combo("Only if they have", ref gen, GenitalFilterNames))
        {
            cfg.Genitals = (GenitalFilter)gen;
            Changed();
        }

        Tip("Censor only characters who have a penis, or a vagina. It's read from the genital mods in their " +
             "models, whatever their body type, so a feminine body with Yet Another Hotdog has a penis. " +
             "Without any, as on a vanilla body, it goes by body type. Each region can also have its own " +
             "condition, in the Regions tab.");

        var mb = (int)cfg.MinBust;
        if (Slider("Minimum bust slider", ref mb, 0, 100, Defaults.MinBust))
        {
            cfg.MinBust = (byte)mb;
            Changed();
        }

        Tip("Characters whose bust size (the appearance slider, 0 to 100) is below this aren't " +
             "censored. 0 = everyone.");

        if (ImGui.Checkbox("Skip characters whose appearance can't be read", ref cfg.SkipUnknownRace))
            Changed();
        Tip("Without their appearance, the race, body type and bust filters can't be checked. " +
             "Off (safer): such characters are censored anyway. On: they're skipped.");
    }
}
