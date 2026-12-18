using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using System.Numerics;
using Org.BouncyCastle.Crypto.Parameters;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Control tab: letting someone set parts of your settings, and making
/// codes to set someone else's.
internal sealed partial class ConfigWindow
{
    private const string KeyFile = "control-key.bin";
    /// The people this player controls and their pairing secrets.
    private const string PeopleFile = "control-people.json";

    private const int MaxPeople = 64;

    private static readonly (string Label, ControlAreas Area, string About)[] AreaOptions =
    {
        ("Scope", ControlAreas.Who,
         "Who is censored and when: the filter and name list, players only, races, body type and bust, " +
         "whole-body cover, cutscenes and group pose."),
        ("Regions", ControlAreas.Regions,
         "Which regions there are, whether each is on, and its body part. Placement, auto-fit and " +
         "overrides always stay yours, so regions keep fitting the bodies you see."),
        ("Looks", ControlAreas.Looks,
         "The default style, every style, and each region's shape and style."),
    };

    private string pairInput = string.Empty;
    private string controlNote = string.Empty;
    private string sendNote = string.Empty;
    private Ed25519PrivateKeyParameters? myKey;
    private List<ControlledPerson> people = new();
    private bool myKeyFailed;
    private string newPerson = string.Empty;

    /// A profile being edited is the player's own, whatever is locked;
    /// switching to it is what leaves locked parts alone.
    private bool Locked(ControlAreas area) => editing == null && ControlCodes.Locked(own, area);

    /// Greys out what follows while the controller owns `area`. Pair with
    /// EndLock(true) when it returned true.
    private bool BeginLock(ControlAreas area)
    {
        if (!Locked(area)) return false;
        ImGui.BeginDisabled();
        return true;
    }

    private static void EndLock(bool locked)
    {
        if (locked) ImGui.EndDisabled();
    }

    /// Says who owns this tab, at its top.
    private void LockBanner(ControlAreas area, string what)
    {
        if (!Locked(area)) return;
        Warning($"{what} set by {ControlCodes.Who(cfg)}.");
        Tip("You let them set these, under Control > Being controlled. Their control codes change them. " +
            "To take them back at any time, press Release there or type /censor release.");
        ImGui.Spacing();
    }

    // The Control sub-tab in use is opened first, once each time the window opens.
    private bool controlTabPicked;

    /// Control: three sub-tabs, one for each side of a pairing and one for
    /// the relay both sides use. The words stay the same throughout: a
    /// pairing key is given once, control codes are sent each time, and a
    /// fingerprint shows whose key it is.
    private void DrawControl()
    {
        if (!ImGui.BeginTabBar("##control")) return;

        string? open = null;
        if (!controlTabPicked)
        {
            controlTabPicked = true;
            if (ControlCodes.Paired(cfg)) open = "controlled";
            else if (MyKey(make: false) != null && people.Count > 0) open = "controller";
        }

        ControlTab("Being controlled###controlled", open == "controlled", DrawControlled);
        ControlTab("Controlling others###controller", open == "controller", DrawController);
        ControlTab("Relay###relay", false, DrawRelay);
        ImGui.EndTabBar();
    }

    private static void ControlTab(string label, bool select, Action draw)
    {
        if (!ImGui.BeginTabItem(label, select ? ImGuiTabItemFlags.SetSelected : PreviewFlags(label))) return;
        ImGui.Spacing();
        draw();
        ImGui.EndTabItem();
    }

    /// The Scope, Regions and Looks checkboxes, in a row. True when one changed.
    private static bool AreaChecks(string id, ref ControlAreas value, string tipAfter)
    {
        var changed = false;
        for (var i = 0; i < AreaOptions.Length; i++)
        {
            var (label, area, about) = AreaOptions[i];
            if (i > 0) ImGui.SameLine(0f, Px(16f));
            var on = (value & area) != 0;
            if (ImGui.Checkbox($"{label}##{id}", ref on))
            {
                value = on ? value | area : value & ~area;
                changed = true;
            }

            Tip(about + tipAfter);
        }

        return changed;
    }

    private static string AreaList(ControlAreas areas)
    {
        var names = new List<string>();
        foreach (var (label, area, _) in AreaOptions)
            if ((areas & area) != 0) names.Add(label);
        return names.Count == 0 ? "nothing" : string.Join(", ", names);
    }

    // ================= being controlled =================

    private void DrawControlled()
    {
        var c = cfg.Control;

        if (!ControlCodes.Paired(cfg))
        {
            PageNote("Someone you trust can set parts of your settings. In their BoneCensor, under Control > " +
                     "Controlling others, they make a pairing key for you and send it. You pair with it here once; " +
                     "after that, the control codes they send change what you let them set. Turning censoring on " +
                     "or off always stays yours.");

            Heading("1. What they can set");
            if (AreaChecks("lock", ref c.Locked, "")) Changed();

            Heading("2. Pair with their key");
            ImGui.InputTextWithHint("##pair", "Paste their pairing key (" + ControlCodes.LiveKeyPrefix + "...)", ref pairInput, 512);
            ImGui.SameLine();
            var none = c.Locked == ControlAreas.None;
            if (none) ImGui.BeginDisabled();
            if (ImGui.Button("Pair"))
            {
                if (ControlCodes.TryReadKey(pairInput, out var key, out var secret, out var box, out var error))
                {
                    ControlCodes.Pair(cfg, key, secret, box, string.Empty);
                    pairInput = string.Empty;
                    controlNote = $"Paired. Check with them that their fingerprint is {ControlCodes.Fingerprint(key)}.";
                    Changed();
                }
                else
                {
                    controlNote = $"Couldn't pair: {error}.";
                }
            }

            if (none) ImGui.EndDisabled();
            Tip(none
                    ? "Tick at least one part they can set first."
                    : "Trusts this key from now on: only control codes made with it are applied, and only to the " +
                      "parts ticked above.");

            if (controlNote.Length > 0) ImGui.TextWrapped(controlNote);
        }
        else
        {
            DrawPaired();
        }

        DrawHistory();
    }

    private void DrawPaired()
    {
        var c = cfg.Control;

        Heading("Paired");
        ImGui.TextUnformatted($"With {ControlCodes.Who(cfg)}");
        ImGui.SameLine();
        ImGui.TextDisabled($"fingerprint {ControlCodes.Fingerprint(c.ControllerKey)}");
        Tip("Their key's fingerprint. It should match the one under Your key in their Control tab.");

        ImGui.TextDisabled($"They set: {AreaList(c.Locked)}.");
        Tip("Release, then pair again, to change what they can set.");

        if (c.Until > 0)
        {
            var left = DateTimeOffset.FromUnixTimeMilliseconds(c.Until) - DateTimeOffset.UtcNow;
            DisabledWrapped($"Their control ends at {DateTimeOffset.FromUnixTimeMilliseconds(c.Until).ToLocalTime():MMM d HH:mm}" +
                            (left > TimeSpan.Zero ? $" (in {Duration(left)})." : "."));
            Tip("The time their last code set. Then everything unlocks by itself, as if you'd pressed " +
                "Release. A later code from them sets it again.");
        }

        ImGui.Spacing();
        if (ImGui.Button("Apply control code from clipboard"))
        {
            if (ControlCodes.TryApply(cfg, ImGui.GetClipboardText(), out var note))
            {
                live.Applied();
                Changed();
            }

            controlNote = note;
        }

        Tip("Applies a control code they sent you (it starts with " + ControlCodes.Prefix + "), if they made it " +
            "and it's newer than the last one.");

        ImGui.SameLine();
        if (ImGui.Button("Release"))
        {
            ControlCodes.Release(cfg);
            controlNote = "Released: everything is yours again. What they set stays until you change it.";
            Changed();
        }

        Tip("Ends the pairing and unlocks everything at once. They aren't told, and their codes stop " +
            "working. /censor release does the same.");

        if (controlNote.Length > 0) ImGui.TextWrapped(controlNote);

        Heading("Live codes");
        DrawReceiveLive();
    }

    private void DrawHistory()
    {
        var c = cfg.Control;
        if (c.History.Count == 0) return;

        ImGui.Spacing();
        if (!ImGui.TreeNode($"What they've set ({c.History.Count})###history")) return;

        for (var i = c.History.Count - 1; i >= 0; i--)
        {
            var h = c.History[i];
            var at = DateTimeOffset.FromUnixTimeSeconds(h.At).ToLocalTime();
            ImGui.TextDisabled(at.ToString("yyyy-MM-dd HH:mm"));
            ImGui.SameLine();
            ImGui.TextWrapped(h.What);
        }

        if (ImGui.SmallButton("Clear history"))
        {
            c.History.Clear();
            Changed();
        }

        ImGui.TreePop();
    }

    /// Being controlled: getting codes from the relay by themselves.
    private void DrawReceiveLive()
    {
        var c = cfg.Control;
        if (c.ControllerSecret.Length == 0 || c.ControllerBox.Length == 0)
        {
            DisabledWrapped("Their pairing key is an older kind. Ask them to update BoneCensor and copy you a new " +
                            "pairing key (it starts with " + ControlCodes.LiveKeyPrefix + "), then Release and " +
                            "pair with it.");
            return;
        }

        if (ImGui.Checkbox("Get their codes live", ref c.Live))
        {
            if (c.Live) live.CheckNow();
            Changed();
        }

        Tip("Checks the relay for a new code from them every few seconds while you're logged in, and " +
            "applies it as if you'd pasted it. The relay can't read codes or tell who you are, but like " +
            "any server it sees your IP address when you check.");

        if (ImGui.Checkbox("Tell them when I've applied a code", ref c.Receipts)) Changed();
        Tip("Sends a receipt back through the relay each time you apply one of their codes, pasted or " +
            "live, so they know it worked. It tells them when you were online. Off by default.");
        if (c.Receipts)
        {
            if (ImGui.InputTextWithHint("Name on receipts", "None", ref c.ReceiptName, 32)) Changed();
            Tip("Shown to them with each receipt. Anything you like.");
        }

        if (!c.Live) return;

        if (Slider("Check every (seconds)", ref c.PollSeconds, LiveControl.MinPollSeconds, LiveControl.MaxPollSeconds, Defaults.Control.PollSeconds))
            Changed();
        Tip("How long a new code can take to reach you. Each check is one request to the relay: " +
            "checking every 5 seconds makes 720 an hour while you're logged in. Checking less often " +
            "is lighter on the relay.");

        if (!RelayLine()) return;

        var ago = live.PolledAt == 0 ? "not checked yet" : $"checked {(Environment.TickCount64 - live.PolledAt) / 1000}s ago";
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(live.PollStatus.Length > 0 ? $"{live.PollStatus} ({ago})" : ago);
        ImGui.SameLine();
        if (ImGui.SmallButton("Check now")) live.CheckNow();
    }

    /// One line on the relay live codes go through, for the two sides' tabs.
    /// False, saying so, while there's none.
    private bool RelayLine()
    {
        if (live.Relay.Length == 0)
        {
            Warning("No relay is set, so nothing goes live. Set one in the Relay tab.");
            return false;
        }

        live.WatchHealth();
        var p = ThemeStyle.P;
        var h = live.Health;
        var (colour, text) = h switch
        {
            null => (ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled], "checking..."),
            { State: HealthState.Ok } => (p.Live, "working"),
            { State: HealthState.Warning } => (p.Warn, h.Text),
            _ => (p.Bad, h.Text),
        };
        ImGui.TextDisabled($"Through {live.Relay}:");
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, colour);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
        return true;
    }

    // ================= controlling others =================

    private void DrawController()
    {
        // The key is only made once someone asks for it.
        var key = MyKey(make: false);
        var c = cfg.Control;

        PageNote("Set parts of someone else's settings. Give each person their own pairing key, once. After that, " +
                 "send them control codes, pasted or live, whenever their settings should change. They choose " +
                 "which parts you can set, and can release at any time.");

        Heading("People");
        ImGui.InputTextWithHint("##newperson", "Their name (only you see it)", ref newPerson, 32);
        ImGui.SameLine();
        var full = people.Count >= MaxPeople;
        if (full) ImGui.BeginDisabled();
        if (ImGui.Button("Add and copy their pairing key") && MyKey(make: true) is { } made)
        {
            key = made;
            var person = new ControlledPerson
            {
                Label = StyleShare.Clip(newPerson.Trim(), 32),
                Secret = Convert.ToBase64String(LiveControl.NewSecret()),
                Made = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            people.Add(person);
            if (SavePeople())
            {
                ImGui.SetClipboardText(ControlCodes.KeyCode(made, Convert.FromBase64String(person.Secret)));
                newPerson = string.Empty;
                sendNote = "Copied their pairing key. Send it to them: they paste it under Control > Being " +
                           "controlled and press Pair.";
            }
            else
            {
                people.Remove(person);
            }
        }

        if (full) ImGui.EndDisabled();
        Tip("Makes a pairing key for one more person and copies it. Each person gets their own, so the people " +
            "you control can't read or block each other's live codes. Give each key only to the person it's for.");

        if (myKeyFailed) DisabledWrapped("Your key couldn't be made or read; the log says why.");
        if (key == null)
        {
            if (sendNote.Length > 0) ImGui.TextWrapped(sendNote);
            else ImGui.TextDisabled("Nobody yet.");
            return;
        }

        DrawPeople(key);

        Heading("What your codes set");
        if (ImGui.InputTextWithHint("Your name", "What they see you as", ref c.MyName, 32)) Changed();
        Tip("Put in every code you make and shown to them. Anything you like; it doesn't have to be " +
            "your character's name.");

        DrawCodeSource();

        var row = ImGui.GetCursorPosX();
        if (AreaChecks("send", ref c.Send, " Only the parts they let you set are applied.")) Changed();
        SideLabel("Parts codes set", row);

        var lasts = Array.IndexOf(DurationMinutes, c.SendMinutes);
        if (lasts < 0) lasts = 0;
        if (ImGui.Combo("Control lasts", ref lasts, DurationNames))
        {
            c.SendMinutes = DurationMinutes[lasts];
            Changed();
        }

        Tip("How long control lasts from each code you send. When it's up, their settings unlock by " +
            "themselves, as if they'd released. Each code sets it again, so sending another extends " +
            "it. They can always release earlier.");

        if ((c.Send & ControlAreas.Who) != 0 && cfg.NameList.Count > 0 &&
            cfg.Filter is TargetFilter.Whitelist or TargetFilter.Blacklist)
            DisabledWrapped($"Codes include your name list ({cfg.NameList.Count} names).");

        Heading("Send");
        var nothing = c.Send == ControlAreas.None;
        var noCopy = nothing || people.Count == 0;
        if (noCopy) ImGui.BeginDisabled();
        if (ImGui.Button("Copy control code"))
        {
            var issued = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ImGui.SetClipboardText(live.MakeCode(key, issued, people));
            live.Sent(issued, people);
            sendNote = "Copied a control code. Send it to them: they apply it under Control > Being controlled.";
        }

        if (noCopy) ImGui.EndDisabled();
        Tip(!nothing && people.Count == 0
                ? "Add someone under People first: a code only works for the people it was made for."
                : "A code carries the settings chosen above for the parts ticked, never player overrides. It " +
                  "works only for the people under People now. Each code replaces the last one you sent; an " +
                  "older code can't be applied after a newer one.");

        var why = nothing ? "Tick at least one part above to make codes."
                : live.Relay.Length == 0 ? "Sending live needs a relay: set one in the Relay tab."
                : people.Count == 0 ? "Sending live needs someone under People."
                : string.Empty;
        ImGui.SameLine();
        if (why.Length > 0) ImGui.BeginDisabled();
        if (ImGui.Button("Send live")) live.SendNow(key, people);
        if (why.Length > 0) ImGui.EndDisabled();
        Tip(why.Length > 0 ? why : "Sends the same code through the relay to everyone under People. Those " +
                                   "who get their codes live apply it by themselves.");

        ImGui.SameLine();
        if (ImGui.Checkbox("Send when my settings change", ref c.AutoSend)) Changed();
        Tip("Sends a live code a few seconds after you change any of the parts ticked above, so " +
            "they follow along as you edit.");

        if (why.Length > 0 && !nothing) Dim(why);
        else if (!nothing) RelayLine();
        if (live.SendStatus.Length > 0) DisabledWrapped(live.SendStatus);
        if (sendNote.Length > 0) ImGui.TextWrapped(sendNote);

        Heading("Your key");
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"Fingerprint {ControlCodes.Fingerprint(key)}");
        Tip("The same for everyone you control. Their Control tab shows it once they've paired, so they can " +
            "check codes are yours.");
        ImGui.SameLine();
        var ctrl = ImGui.GetIO().KeyCtrl;
        if (!ctrl) ImGui.BeginDisabled();
        if (ImGui.Button("Make a new key")) NewKey();
        if (!ctrl) ImGui.EndDisabled();
        Tip("Hold Ctrl and click. Replaces your key and forgets everyone under People, so everyone paired " +
            "with you has to pair again with a new pairing key from you before your codes work for them.");
        ImGui.SameLine();
        ImGui.TextDisabled("hold Ctrl");
    }

    /// The people this player controls: each one's pairing key to copy
    /// again, the last receipt from them, and removing them.
    private void DrawPeople(Ed25519PrivateKeyParameters key)
    {
        if (people.Count == 0)
        {
            DisabledWrapped("Nobody yet.");
            return;
        }

        var ctrl = ImGui.GetIO().KeyCtrl;
        int? remove = null;
        if (ImGui.BeginTable("##people", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Heard from", ImGuiTableColumnFlags.WidthStretch, 2f);
            ImGui.TableSetupColumn("##actions", ImGuiTableColumnFlags.WidthFixed);

            for (var i = 0; i < people.Count; i++)
            {
                var p = people[i];
                ImGui.PushID(p.Secret);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(p.Label.Length > 0 ? p.Label : "(no name)");

                ImGui.TableNextColumn();
                var receipt = live.ReceiptStatus(p);
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(receipt.Length > 0 ? receipt : "-");
                if (receipt.Length == 0) Tip("They send receipts only if they turn them on.");

                ImGui.TableNextColumn();
                if (ImGui.SmallButton("Copy pairing key"))
                {
                    ImGui.SetClipboardText(ControlCodes.KeyCode(key, Convert.FromBase64String(p.Secret)));
                    sendNote = $"Copied the pairing key for {(p.Label.Length > 0 ? p.Label : "them")} again.";
                }

                ImGui.SameLine();
                if (!ctrl) ImGui.BeginDisabled();
                if (ImGui.SmallButton("Remove")) remove = i;
                if (!ctrl) ImGui.EndDisabled();
                Tip("Hold Ctrl and click. Codes you make from then on aren't for them, pasted or live, so " +
                    "they can't apply them. They stay paired, with nothing new to apply, until they release.");
                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        if (remove is not { } gone) return;
        people.RemoveAt(gone);
        SavePeople();
    }

    private static readonly int[] DurationMinutes = { 0, 30, 60, 120, 240, 480, 1440, 10080 };
    private static readonly string[] DurationNames =
        { "Until released", "30 minutes", "1 hour", "2 hours", "4 hours", "8 hours", "1 day", "1 week" };

    private static string Duration(TimeSpan t)
        => t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
         : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
         : $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))}m";

    /// Codes from these settings or from a profile, which can then be set
    /// up for them without changing your own.
    private void DrawCodeSource()
    {
        var c = own.Control;
        var from = Profiles.Find(own, c.SendProfile);
        if (ImGui.BeginCombo("Codes carry", from?.Name ?? "My settings"))
        {
            if (ImGui.Selectable("My settings", from == null))
            {
                c.SendProfile = Guid.Empty;
                Changed();
            }

            foreach (var p in own.Profiles)
            {
                ImGui.PushID(p.Id.ToString());
                if (ImGui.Selectable(p.Name, from == p))
                {
                    c.SendProfile = p.Id;
                    Changed();
                }

                ImGui.PopID();
            }

            ImGui.EndCombo();
        }

        Tip("What your codes set their settings to: your own, or one of your profiles. A profile lets you give " +
            "them a different setup from yours.");

        if (from == null) return;
        ImGui.SameLine();
        if (ImGui.Button("Edit##codeprofile")) StartEditing(from);
        Tip("Opens this profile in the Scope, Regions and Looks tabs, so you can set up theirs without " +
            "changing your own. With \"Send when my settings change\", edits go out as you make them.");
    }

    // ================= relay =================

    private void DrawRelay()
    {
        var c = cfg.Control;
        PageNote("Live control passes control codes through a relay server, so they arrive without anyone " +
                 "pasting them. Pasting works without one. Both sides of a pairing must use the same relay.");

        if (ImGui.InputTextWithHint("Relay", "https://your-relay.example", ref c.RelayUrl, 256)) Changed();
        Tip("The server live codes pass through. BoneCensor doesn't run one: the controller sets one " +
            "up on their own server (see the relay folder in the BoneCensor repository), and gives the " +
            "people they control its address. It only stores the latest code for each pairing, encrypted, " +
            "for up to a week.");

        if (c.RelayUrl.Length == 0)
            DisabledWrapped("No relay set, so live control is off.");
        else
            DrawRelayHealth();

        if (c.RelayUrl.Length > 0 && c.RelayUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            Warning("Without https, others on the network can see when you check, though not the codes.");
    }

    /// Whether the relay answers, its version, and whether live control
    /// works through it.
    private void DrawRelayHealth()
    {
        live.WatchHealth();
        var checking = live.CheckingHealth;
        if (checking) ImGui.BeginDisabled();
        if (ImGui.Button("Check relay")) live.CheckHealthNow();
        if (checking) ImGui.EndDisabled();
        Tip("Asks the relay how it's doing. It's asked again every minute while this tab is open.");
        ImGui.SameLine();

        var p = ThemeStyle.P;
        var h = live.Health;
        var (colour, text) = h switch
        {
            null => (ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled], "Checking the relay..."),
            { State: HealthState.Ok } => (p.Live, h.Text),
            { State: HealthState.Warning } => (p.Warn, h.Text),
            _ => (p.Bad, h.Text),
        };
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, colour);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    /// This player's signing key, kept in its own file beside the settings
    /// so it isn't in the settings file, and the people they control. Null
    /// while there's none yet, unless `make`.
    private Ed25519PrivateKeyParameters? MyKey(bool make)
    {
        if (myKey != null || myKeyFailed) return myKey;
        var file = Path.Combine(Svc.Pi.ConfigDirectory.FullName, KeyFile);
        if (!make && !File.Exists(file)) return null;
        try
        {
            if (File.Exists(file))
            {
                myKey = ControlCodes.LoadKey(File.ReadAllBytes(file));
            }
            else
            {
                var key = ControlCodes.NewKey();
                Svc.Pi.ConfigDirectory.Create();
                File.WriteAllBytes(file, ControlCodes.SaveKey(key));
                myKey = key;
            }

            var peopleFile = Path.Combine(Svc.Pi.ConfigDirectory.FullName, PeopleFile);
            people = File.Exists(peopleFile)
                ? JsonConvert.DeserializeObject<List<ControlledPerson>>(File.ReadAllText(peopleFile)) ?? new()
                : new();
            people.RemoveAll(p => p?.Secret is not { Length: > 0 } s || !IsSecret(s));
        }
        catch (Exception ex)
        {
            myKeyFailed = true;
            Svc.Log.Warning(ex, $"[BoneCensor] Can't read or make the control key {file}");
        }

        return myKey;
    }

    private static bool IsSecret(string base64)
    {
        try
        {
            return Convert.FromBase64String(base64).Length == LiveControl.SecretSize;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// False, and says so, when the list couldn't be saved.
    private bool SavePeople()
    {
        var file = Path.Combine(Svc.Pi.ConfigDirectory.FullName, PeopleFile);
        try
        {
            Svc.Pi.ConfigDirectory.Create();
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(people, Formatting.Indented));
            File.Move(tmp, file, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[BoneCensor] Can't write {file}");
            sendNote = "Couldn't save the people you control; the Dalamud log says why.";
            return false;
        }
    }

    private void NewKey()
    {
        var file = Path.Combine(Svc.Pi.ConfigDirectory.FullName, KeyFile);
        var before = people;
        try
        {
            var key = ControlCodes.NewKey();
            Svc.Pi.ConfigDirectory.Create();
            people = new List<ControlledPerson>();
            if (!SavePeople())
            {
                people = before;
                return;
            }

            File.WriteAllBytes(file, ControlCodes.SaveKey(key));
            myKey = key;
            myKeyFailed = false;
            sendNote = "Made a new key. Add the people you control again and send each their new key.";
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[BoneCensor] Can't write the control key {file}");
            sendNote = "Couldn't save a new key; the Dalamud log says why.";
        }
    }
}
