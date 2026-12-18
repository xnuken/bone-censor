using System;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Using the Moodles plugin: the switch and what it does (Settings tab), and
/// who is censored by their moodles (Scope tab, while it's on).
internal sealed partial class ConfigWindow
{
    private enum MoodleAsk { None, Enable, ShowOnMe }

    private MoodleAsk moodleAsk;
    private string moodleCensorInput = string.Empty;
    private string moodleSkipInput = string.Empty;

    // ================= settings =================

    private void DrawMoodleSettings()
    {
        Heading("Moodles");
        var m = own.Moodles;

        // Turned on before notices were remembered: they were accepted then.
        if ((m.Enabled && !m.SeenNotice) || (m.ShowOnMe && !m.SeenShowOnMeNotice))
        {
            m.SeenNotice |= m.Enabled;
            m.SeenShowOnMeNotice |= m.ShowOnMe;
            Changed();
        }

        var on = m.Enabled;
        if (ImGui.Checkbox("Use Moodles", ref on))
        {
            if (on && !m.SeenNotice) moodleAsk = MoodleAsk.Enable;
            else
            {
                m.Enabled = on;
                Changed();
            }
        }

        Tip("Moodles is a separate plugin for custom status effects. With this on, BoneCensor can censor " +
            "characters by the moodles they show, switch your profile when you get or lose a moodle, and, if " +
            "you also turn that on, put one of your moodles on you. Off: BoneCensor never calls Moodles.");
        if (m.SeenNotice) NoticeAgain("##aboutmoodles", MoodleAsk.Enable);

        if (!m.Enabled)
        {
            Dim("Off. BoneCensor doesn't call Moodles at all.");
            return;
        }

        if (!moodles.Active)
            Warning($"Not working right now: {Problem()}. Nothing below does anything until it is.");

        Dim("Who is censored by the moodles they show is set in the Scope tab, under Who.");
        DrawMoodleExamples();

        ImGui.Spacing();
        ImGui.TextUnformatted("Switch profile by moodle");
        Tip("When you get a moodle with this title, switch to a profile; when it goes, optionally to another. " +
            "Switching works as it does from the top of this window: what a controller sets stays as they set " +
            "it. Anyone who can put moodles on you, through a sync plugin for instance, can switch your profile " +
            "this way.");
        DrawMoodleTriggers();

        ImGui.Spacing();
        var show = m.ShowOnMe;
        if (ImGui.Checkbox("Show a moodle on me", ref show))
        {
            if (show && !m.SeenShowOnMeNotice) moodleAsk = MoodleAsk.ShowOnMe;
            else
            {
                m.ShowOnMe = show;
                Changed();
            }
        }

        Tip("Puts one of your own moodles on you while censoring is on, or while someone controls your " +
            "settings, and takes it off when that ends. If you take it off yourself, it isn't put back until " +
            "that starts again.");
        if (m.SeenShowOnMeNotice) NoticeAgain("##aboutshowonme", MoodleAsk.ShowOnMe);

        if (!m.ShowOnMe) return;

        if (ImGui.Checkbox("Keep my applied moodles on logout", ref m.KeepMyMoodles)) Changed();
        Tip("Works around a bug in Moodles (issue #116): once another plugin has changed the moodles applied to you, " +
            "Moodles takes off every moodle applied to you when you log out or change zone. The moodles and presets " +
            "you've made in Moodles are never lost, only which ones are on you. Each such change leaves a mark that " +
            "causes this; after each of BoneCensor's changes, this takes the mark off again. A mark another plugin " +
            "left stays.\n\n" +
            "It reaches into Moodles' own settings, which Moodles doesn't promise to keep as they are: if an update " +
            "moves them, it stops working and says so here.");

        var fix = moodles.Fix;
        if (!m.KeepMyMoodles)
            Warning("After BoneCensor changes your moodles, Moodles takes off every moodle applied to you when you " +
                    "log out or change zone (a bug in Moodles, issue #116). The moodles and presets you've made " +
                    "are kept.");
        else if (fix.Problem.Length > 0)
            Warning($"Not working with this Moodles: {fix.Problem}. After BoneCensor changes your moodles, Moodles " +
                    "takes off every moodle applied to you when you log out or change zone (issue #116). The moodles " +
                    "and presets you've made are kept.");

        Dim("Moodles' own setting that lets other plugins apply moodles has to be on, and sticky moodles " +
            "can't be taken off by another plugin. A moodle without a time limit works best.");

        if (MoodlePick("While censoring is on", ref m.WhileCensoring)) Changed();
        Tip("One of your moodles, from your Moodles list, to show while BoneCensor is censoring.");
        if (MoodlePick("While I'm controlled", ref m.WhileControlled)) Changed();
        Tip("One of your moodles to show while someone controls your settings (the Control tab).");

        DrawStatsMoodle();
    }

    // The stats moodle's text as it would be now, read once a second.
    private (string Title, string Description)? statsPreview;
    private long statsPreviewAt;

    private void DrawStatsMoodle()
    {
        var m = own.Moodles;
        ImGui.Spacing();
        if (ImGui.Checkbox("Show a moodle with stats", ref m.StatsOnMe)) Changed();
        Tip("Shows a copy of one of your moodles with numbers about censoring written into it: write " +
            "placeholders like {people} or {time} in its title or description in Moodles, and BoneCensor fills " +
            "them in. Only numbers go in it, never anyone's name. Sync plugins show it to the people you're " +
            "paired with, like any moodle.");
        if (!m.StatsOnMe) return;

        ImGui.Indent();
        Warning("Moodles only takes this one when \"Allow applying moodles from everyone.\" is on in its settings " +
                "(or from party members, while you're in a party). That also lets other players apply moodles to you.");
        if (moodleWatch.StatsProblem.Length > 0) Warning($"Not on you: {moodleWatch.StatsProblem}.");

        if (MoodlePick("Template", ref m.StatsTemplate)) Changed();
        Tip("One of your moodles: its icon, title and description, with the placeholders filled in. It's shown " +
            "as a copy without a time limit, so the moodle itself can still be used as it is.");

        if (ImGui.Checkbox("Show it even while censoring is off", ref m.StatsAlways)) Changed();
        Tip("Off: it's shown while censoring is on, and taken off while it's off.");

        if (Slider("Update at most every (min)", ref m.StatsMinutes, 1, 15, new MoodleSettings().StatsMinutes)) Changed();
        Tip("How often it's updated when its numbers change. Each update goes out to whoever a sync plugin " +
            "shares your moodles with, so not too often.");

        var now = Environment.TickCount64;
        if (now - statsPreviewAt > 1000)
        {
            statsPreviewAt = now;
            statsPreview = moodleWatch.StatsText();
        }

        if (statsPreview is { } p)
        {
            ImGui.Spacing();
            ImGui.TextUnformatted("Now it would say:");
            ImGui.Indent();
            MoodleText.Draw(p.Title);
            if (p.Description.Length > 0)
            {
                ImGui.Spacing();
                MoodleText.Draw(p.Description);
            }
            ImGui.Unindent();
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Placeholders");
        Tip("Write these, braces and all, in the template's title or description.");
        if (ImGui.BeginTable("##statsph", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg))
        {
            foreach (var (name, value, about) in moodleStats.Values())
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted("{" + name + "}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(value.Length > 0 ? value : "-");
                ImGui.TableNextColumn();
                ImGui.TextDisabled(about);
            }

            ImGui.EndTable();
        }

        ImGui.Unindent();
    }

    private string exampleNote = string.Empty;

    /// Ready-made moodles, each copied to the clipboard for Moodles to import.
    private void DrawMoodleExamples()
    {
        if (PreviewSeen != null) ImGui.SetNextItemOpen(true);   // the UI preview tool shows it open
        if (!ImGui.TreeNode("Ready-made moodles")) return;

        Dim("Copy one, then in Moodles press the import button (the file icon) above its moodle list and give it " +
            "a name. Change anything you like there; BoneCensor goes by the title, or by the moodle you pick.");

        var icon = new System.Numerics.Vector2(Px(24f), Px(32f));
        if (ImGui.BeginTable("##moodleexamples", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg))
        {
            foreach (var e in MoodleExamples.All)
            {
                ImGui.PushID(e.Name);
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                if (Svc.Textures?.GetFromGameIcon(new Dalamud.Interface.Textures.GameIconLookup(e.Icon))
                        ?.GetWrapOrDefault() is { } wrap)
                    ImGui.Image(wrap.Handle, icon);
                else
                    ImGui.Dummy(icon);

                ImGui.TableNextColumn();
                ImGui.BeginGroup();
                MoodleText.Draw(e.Title);
                ImGui.TextDisabled(e.For);
                ImGui.EndGroup();
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    MoodleText.Draw(e.Title);
                    ImGui.Spacing();
                    MoodleText.Draw(e.Description);
                    ImGui.EndTooltip();
                }

                ImGui.TableNextColumn();
                if (ImGui.Button("Copy"))
                {
                    ImGui.SetClipboardText(MoodleExamples.Json(e));
                    exampleNote = $"Copied \"{e.Name}\". In Moodles, press the import button above its moodle list.";
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        if (exampleNote.Length > 0) Dim(exampleNote);
        ImGui.TreePop();
    }

    private string Problem() => moodles.Problem.Length > 0 ? moodles.Problem : "Moodles isn't ready yet";

    private void DrawMoodleTriggers()
    {
        var list = own.Moodles.Triggers;
        if (own.Profiles.Count == 0)
        {
            Dim("Save a profile in the Profiles tab first.");
            if (list.Count == 0) return;
        }

        MoodleTrigger? remove = null;
        if (list.Count > 0 && ImGui.BeginTable("##moodletriggers", 4, ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("Moodle", ImGuiTableColumnFlags.WidthFixed, Px(190f));
            ImGui.TableSetupColumn("When I get it", ImGuiTableColumnFlags.WidthFixed, Px(150f));
            ImGui.TableSetupColumn("When it goes", ImGuiTableColumnFlags.WidthFixed, Px(150f));
            ImGui.TableSetupColumn("##x");
            ImGui.TableHeadersRow();

            foreach (var t in list)
            {
                ImGui.PushID(t.Id.ToString());
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(Px(190f) - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemInnerSpacing.X);
                if (ImGui.InputTextWithHint("##title", "Moodle title", ref t.Title, MoodleMatch.MaxTitleLength))
                    Changed();
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                if (MyMoodleMenu("##pick") is { } picked)
                {
                    t.Title = picked;
                    Changed();
                }

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(Px(150f));
                if (ProfilePick("##on", ref t.OnProfile, "Nothing")) Changed();

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(Px(150f));
                if (ProfilePick("##off", ref t.OffProfile, "Nothing")) Changed();

                ImGui.TableNextColumn();
                if (ImGui.SmallButton("x")) remove = t;

                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        if (remove != null)
        {
            list.Remove(remove);
            Changed();
        }

        if (own.Profiles.Count > 0 && list.Count < MoodleMatch.MaxTitles && ImGui.Button("Add a moodle to switch by"))
        {
            list.Add(new MoodleTrigger());
            Changed();
        }
    }

    /// A profile, or `none` for no profile.
    private bool ProfilePick(string id, ref Guid value, string none)
    {
        var current = Profiles.Find(own, value);
        var changed = false;
        if (!ImGui.BeginCombo(id, current?.Name ?? none)) return false;

        if (ImGui.Selectable(none, current == null))
        {
            value = Guid.Empty;
            changed = true;
        }

        foreach (var p in own.Profiles)
        {
            ImGui.PushID(p.Id.ToString());
            if (ImGui.Selectable(p.Name, p.Id == value))
            {
                value = p.Id;
                changed = true;
            }

            ImGui.PopID();
        }

        ImGui.EndCombo();
        return changed;
    }

    /// One of your own moodles, by Id, or none.
    private bool MoodlePick(string label, ref Guid value)
    {
        var saved = moodles.Saved();
        var id = value;
        var shown = value == Guid.Empty ? "None" : "(not in your Moodles list)";
        foreach (var s in saved)
            if (s.Id == id) shown = s.Title;

        var changed = false;
        if (!ImGui.BeginCombo(label, shown)) return false;

        if (ImGui.Selectable("None", value == Guid.Empty))
        {
            value = Guid.Empty;
            changed = true;
        }

        if (saved.Count == 0) ImGui.TextDisabled("No moodles found in your Moodles list.");
        foreach (var s in saved)
        {
            ImGui.PushID(s.Id.ToString());
            if (ImGui.Selectable(s.Title, s.Id == value))
            {
                value = s.Id;
                changed = true;
            }

            ImGui.PopID();
        }

        ImGui.EndCombo();
        return changed;
    }

    /// A small menu of your own moodles' titles; the one chosen, or null.
    private string? MyMoodleMenu(string id)
    {
        if (!ImGui.BeginCombo(id, string.Empty, ImGuiComboFlags.NoPreview))
        {
            Tip("Pick from your own moodles.");
            return null;
        }

        string? picked = null;
        var saved = moodles.Saved();
        if (saved.Count == 0) ImGui.TextDisabled(moodles.Active ? "No moodles in your Moodles list." : "Moodles isn't available.");
        foreach (var s in saved)
        {
            ImGui.PushID(s.Id.ToString());
            if (ImGui.Selectable(s.Title)) picked = s.Title;
            ImGui.PopID();
        }

        ImGui.EndCombo();
        return picked;
    }

    // ================= scope =================

    /// Scope > Who, while Moodles is on: titles that censor, or leave out,
    /// whoever shows them. Part of who is censored, so it's in profiles and
    /// codes, and locked with the rest while a controller owns it.
    private void DrawMoodleScope()
    {
        ImGui.Spacing();
        ImGui.TextUnformatted("By moodle");
        Tip("Uses the moodles players show, through the Moodles plugin. Titles are matched without their " +
            "colours, case ignored. Anyone can make a moodle with any title, so these say what someone chose " +
            "to show, not who they are. Race, body type and the other body filters still apply.");

        if (!moodles.Active) Warning($"Not working right now: {Problem()}.");

        if (MoodleTitles("Also censor anyone showing", "censor", cfg.MoodlesCensor, ref moodleCensorInput,
                         "Characters showing one of these moodles are censored, whatever the filter above says, " +
                         "you included."))
            Changed();

        if (MoodleTitles("Don't censor anyone showing", "skip", cfg.MoodlesSkip, ref moodleSkipInput,
                         "Characters showing one of these moodles aren't censored, unless they also show one from " +
                         "the list above. Until their moodles have been read, the filter above decides."))
            Changed();
    }

    /// A list of moodle titles with a box to add one and a menu of yours.
    private bool MoodleTitles(string label, string id, List<string> list, ref string input, string tip)
    {
        var changed = false;
        ImGui.PushID(id);

        var rowStart = ImGui.GetCursorPosX();
        ImGui.SetNextItemWidth(Px(200f));
        var enter = ImGui.InputTextWithHint("##input", "Moodle title", ref input, MoodleMatch.MaxTitleLength,
                                            ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        var picked = MyMoodleMenu("##pick");
        ImGui.SameLine();
        var add = ImGui.Button("Add");
        SideLabel(label, rowStart);
        Tip(tip);

        var title = picked ?? ((enter || add) ? input : null);
        if (title != null && MoodleMatch.Plain(title).Length > 0)
        {
            var cleaned = MoodleMatch.Clean(new List<string>(list) { title });
            if (cleaned.Count != list.Count)
            {
                list.Clear();
                list.AddRange(cleaned);
                changed = true;
            }

            if (picked == null) input = string.Empty;
        }

        string? remove = null;
        foreach (var t in list)
        {
            ImGui.Bullet();
            ImGui.TextUnformatted(t);
            ImGui.SameLine();
            if (ImGui.SmallButton($"x##{t}")) remove = t;
        }

        if (remove != null)
        {
            list.Remove(remove);
            changed = true;
        }

        ImGui.PopID();
        return changed;
    }

    // ================= notices =================

    /// A small button after the item before it that shows its notice
    /// again, once it's been accepted.
    private void NoticeAgain(string id, MoodleAsk which)
    {
        ImGui.SameLine();
        if (ImGui.SmallButton("Read the notice again" + id)) moodleAsk = which;
    }

    /// The buttons under a notice: turn the setting on, or only close it
    /// when it's already on. Accepting it is remembered.
    private void NoticeButtons(string accept, ref bool setting, ref bool seen)
    {
        if (setting)
        {
            if (ImGui.Button("Close")) moodleAsk = MoodleAsk.None;
            return;
        }

        if (ImGui.Button(accept))
        {
            setting = true;
            seen = true;
            Changed();
            moodleAsk = MoodleAsk.None;
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel")) moodleAsk = MoodleAsk.None;
        ImGui.SameLine();
        ImGui.TextDisabled("Shown once; it stays under \"Read the notice again\".");
    }

    /// The notice before Moodles is turned on, and the one before a moodle
    /// is put on you. Drawn by the window itself, outside any tab.
    private void DrawMoodleNotices()
    {
        const string Id = "Moodles###moodleask";
        if (moodleAsk != MoodleAsk.None && !ImGui.IsPopupOpen(Id)) ImGui.OpenPopup(Id);
        if (!ImGui.BeginPopupModal(Id, ImGuiWindowFlags.AlwaysAutoResize)) return;

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 34f);
        if (moodleAsk == MoodleAsk.Enable) EnableNotice();
        else if (moodleAsk == MoodleAsk.ShowOnMe) ShowOnMeNotice();
        ImGui.PopTextWrapPos();

        if (moodleAsk == MoodleAsk.None) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// A bullet point that wraps, which ImGui's BulletText doesn't.
    private static void Point(string text)
    {
        ImGui.Bullet();
        ImGui.TextWrapped(text);
    }

    private void EnableNotice()
    {
        ImGui.TextWrapped("Moodles is a separate plugin, not made by BoneCensor's authors. BoneCensor only uses " +
                          "the calls Moodles offers other plugins, which an update to either one can change or " +
                          "break.");
        ImGui.Spacing();
        ImGui.TextWrapped("With this on, BoneCensor can:");
        Point("censor characters, or leave them out, by the moodles they show (Scope tab);");
        Point("switch your profile when you get or lose a moodle;");
        Point("put one of your moodles on you, only if you turn that on too.");
        ImGui.Spacing();
        ImGui.TextWrapped("Keep in mind:");
        Point("Anyone can make a moodle with any title, and sync plugins show you other players' " +
                         "moodles. A moodle says what someone chose to show, not who they are or what they " +
                         "agreed to.");
        Point("Anyone who can put moodles on you can trigger what you set here.");
        Point("Moodles may keep an empty entry in its own settings for each character whose moodles " +
                         "are read.");
        Point("BoneCensor sends nothing anywhere for this: it stays between the two plugins.");
        ImGui.Spacing();
        ImGui.TextWrapped("Turn it off at any time and BoneCensor stops calling Moodles.");
        ImGui.Spacing();

        NoticeButtons("Turn it on", ref own.Moodles.Enabled, ref own.Moodles.SeenNotice);
    }

    private void ShowOnMeNotice()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ThemeStyle.P.Warn);
        ImGui.TextWrapped("Moodles has a bug with this: once another plugin has put a moodle on you, or taken " +
                          "one off, Moodles takes off every moodle applied to you the next time your character " +
                          "leaves the screen, when you log out or change zone. Not only BoneCensor's: every one " +
                          "you have on.");
        ImGui.PopStyleColor();
        ImGui.TextWrapped("The moodles and presets you've made in Moodles are never lost: only which ones are on " +
                          "you. You can apply them again from Moodles.");
        ImGui.TextDisabled("Reported to Moodles as issue #116, not fixed as of this version.");
        ImGui.Spacing();
        ImGui.TextWrapped("BoneCensor works around it: after each change it makes, it takes off the mark that " +
                          "makes Moodles do this (\"Keep my applied moodles on logout\", on unless you turn " +
                          "it off). That reaches into Moodles' own settings, so a Moodles update can stop it " +
                          "working; the settings say so when it does, and the bug is back until it's fixed.");
        ImGui.Spacing();
        ImGui.TextWrapped("Also:");
        Point("Moodles only lets other plugins apply moodles while its setting for that is on.");
        Point("A sticky moodle can't be taken off by another plugin.");
        Point("Sync plugins show the moodle to the people you're paired with.");
        ImGui.Spacing();

        NoticeButtons("Turn it on anyway", ref own.Moodles.ShowOnMe, ref own.Moodles.SeenShowOnMeNotice);
    }
}
