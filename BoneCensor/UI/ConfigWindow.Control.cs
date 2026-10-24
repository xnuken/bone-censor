using System;
using System.IO;
using System.Numerics;
using Org.BouncyCastle.Crypto.Parameters;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Control tab: letting someone set parts of your settings, and making
/// codes to set someone else's.
internal sealed partial class ConfigWindow
{
    private const string KeyFile = "control-key.bin";
    private const string SecretFile = "control-relay.bin";

    private static readonly (string Label, ControlAreas Area, string About)[] AreaOptions =
    {
        ("Who", ControlAreas.Who,
         "Who is censored and when: the filter and name list, players only, races, body type and bust, " +
         "whole-body cover, cutscenes and group pose."),
        ("Regions", ControlAreas.Regions,
         "Which regions there are, whether each is on, and its body part. Placement, auto-fit and " +
         "overrides always stay yours, so regions keep fitting the bodies you see."),
        ("Presets", ControlAreas.Looks,
         "The default style, every style, and each region's shape and style."),
    };

    private string pairInput = string.Empty;
    private string controlNote = string.Empty;
    private string sendNote = string.Empty;
    private Ed25519PrivateKeyParameters? myKey;
    private byte[]? mySecret;
    private bool myKeyFailed;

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
        ImGui.TextColored(new Vector4(1f, 0.8f, 0.35f, 1f), $"{what} set by {ControlCodes.Who(cfg)}.");
        ImGui.SameLine();
        Help("You let your controller set these, in the Control tab. Their control codes change them. " +
             "To take them back at any time, use Release there or type /censor release.");
        ImGui.Spacing();
    }

    private void DrawControl()
    {
        DrawControlled();
        Heading("Control someone else");
        DrawController();
        Heading("Live control");
        DrawRelay();
    }

    private void DrawControlled()
    {
        ImGui.TextUnformatted("Let someone control your settings");
        ImGui.SameLine();
        Help("Your controller sends you control codes as text, any way you like, or live through a " +
             "relay. Only codes made with the key you paired with are applied, and only to the parts you " +
             "chose. Codes hold settings, never who either of you is. Turning censoring on or off is " +
             "always yours, and Release, or /censor release, ends it at any time.");
        ImGui.Separator();
        ImGui.Spacing();

        var c = cfg.Control;
        var paired = ControlCodes.Paired(cfg);

        ImGui.TextUnformatted(paired ? "They set:" : "They can set:");
        foreach (var (label, area, about) in AreaOptions)
        {
            ImGui.SameLine();
            var on = (c.Locked & area) != 0;
            if (paired) ImGui.BeginDisabled();
            if (ImGui.Checkbox($"{label}##lock", ref on))
            {
                c.Locked = on ? c.Locked | area : c.Locked & ~area;
                Changed();
            }

            if (paired) ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                WrappedTooltip(about + (paired ? "\n\nRelease, then pair again, to change this." : ""));
        }

        if (!paired)
        {
            ImGui.InputTextWithHint("##pair", "Paste their key (" + ControlCodes.LiveKeyPrefix + "...)", ref pairInput, 512);
            ImGui.SameLine();
            if (ImGui.Button("Pair"))
            {
                if (c.Locked == ControlAreas.None)
                {
                    controlNote = "Tick at least one part they can set first.";
                }
                else if (ControlCodes.TryReadKey(pairInput, out var key, out var secret, out var error))
                {
                    ControlCodes.Pair(cfg, key, secret, string.Empty);
                    pairInput = string.Empty;
                    controlNote = $"Paired. Check with them that their key shows {ControlCodes.Fingerprint(key)}.";
                    Changed();
                }
                else
                {
                    controlNote = $"Couldn't pair: {error}.";
                }
            }

            Tip("Trusts this key from now on. They copy it with \"Copy my key\" below, in their own BoneCensor.");
        }
        else
        {
            ImGui.TextUnformatted($"Paired with {ControlCodes.Who(cfg)}");
            ImGui.SameLine();
            ImGui.TextDisabled($"key {ControlCodes.Fingerprint(c.ControllerKey)}");
            ImGui.SameLine();
            Help("Their key's fingerprint. It should match the one their Control tab shows for their key.");

            if (c.Until > 0)
            {
                var left = DateTimeOffset.FromUnixTimeMilliseconds(c.Until) - DateTimeOffset.UtcNow;
                ImGui.TextDisabled($"Their control ends at {DateTimeOffset.FromUnixTimeMilliseconds(c.Until).ToLocalTime():MMM d HH:mm}" +
                                   (left > TimeSpan.Zero ? $" (in {Duration(left)})." : "."));
                ImGui.SameLine();
                Help("The time their last code set. Then everything unlocks by itself, as if you'd pressed " +
                     "Release. A later code from them sets it again.");
            }

            if (ImGui.Button("Apply code from clipboard"))
            {
                if (ControlCodes.TryApply(cfg, ImGui.GetClipboardText(), out var note))
                {
                    live.Applied();
                    Changed();
                }

                controlNote = note;
            }

            Tip("Applies a control code they sent you, if they made it and it's newer than the last one.");

            ImGui.SameLine();
            if (ImGui.Button("Release"))
            {
                ControlCodes.Release(cfg);
                controlNote = "Released: everything is yours again. What they set stays until you change it.";
                Changed();
            }

            Tip("Ends the pairing and unlocks everything at once. They aren't told, and their codes stop " +
                "working. /censor release does the same.");

            DrawReceiveLive();
        }

        if (controlNote.Length > 0) ImGui.TextWrapped(controlNote);

        if (c.History.Count == 0) return;
        if (!ImGui.TreeNode($"History ({c.History.Count})###history")) return;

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

    private void DrawController()
    {
        // The key is only made once someone asks for it.
        var key = MyKey(make: false);
        var c = cfg.Control;
        if (ImGui.Button("Copy my key") && MyKey(make: true) is { } made)
        {
            key = made;
            ImGui.SetClipboardText(ControlCodes.KeyCode(made, mySecret));
            sendNote = "Copied your key. They paste it under \"Let someone control your settings\" and press Pair.";
        }

        Tip("The public half of your key, which only lets them check that codes are yours, never make " +
            "them, and the secret your live codes are locked with. Give it only to people you control.");
        if (key != null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"key {ControlCodes.Fingerprint(key)}");
        }

        if (myKeyFailed) ImGui.TextDisabled("Your key couldn't be made or read; the Dalamud log says why.");
        if (key == null)
        {
            if (sendNote.Length > 0) ImGui.TextWrapped(sendNote);
            return;
        }

        if (ImGui.InputTextWithHint("Your name", "What they see you as", ref c.MyName, 32)) Changed();
        ImGui.SameLine();
        Help("Put in every code you make and shown to them. Anything you like; it doesn't have to be " +
             "your character's name.");

        DrawCodeSource();

        ImGui.TextUnformatted("Codes set:");
        foreach (var (label, area, about) in AreaOptions)
        {
            ImGui.SameLine();
            var on = (c.Send & area) != 0;
            if (ImGui.Checkbox($"{label}##send", ref on))
            {
                c.Send = on ? c.Send | area : c.Send & ~area;
                Changed();
            }

            Tip(about + " Only the parts they let you set are applied.");
        }

        var lasts = Array.IndexOf(DurationMinutes, c.SendMinutes);
        if (lasts < 0) lasts = 0;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.Combo("Control lasts", ref lasts, DurationNames))
        {
            c.SendMinutes = DurationMinutes[lasts];
            Changed();
        }

        ImGui.SameLine();
        Help("How long control lasts from each code you send. When it's up, their settings unlock by " +
             "themselves, as if they'd released. Each code sets it again, so sending another extends " +
             "it. They can always release earlier.");

        if (c.Send == ControlAreas.None) ImGui.BeginDisabled();
        if (ImGui.Button("Copy control code"))
        {
            var issued = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ImGui.SetClipboardText(live.MakeCode(key, issued));
            if (mySecret != null) live.Sent(issued, mySecret);
            sendNote = "Copied a control code. Send it to them; they apply it in their Control tab.";
        }

        if (c.Send == ControlAreas.None) ImGui.EndDisabled();
        ImGui.SameLine();
        Help("Codes carry the settings chosen above for the parts ticked. Player overrides are never " +
             "included. Each code replaces the last one you sent; an older code can't be applied after " +
             "a newer one.");

        if ((c.Send & ControlAreas.Who) != 0 && cfg.NameList.Count > 0 &&
            cfg.Filter is TargetFilter.Whitelist or TargetFilter.Blacklist)
            ImGui.TextDisabled($"Codes include your name list ({cfg.NameList.Count} names).");

        var canSend = c.Send != ControlAreas.None && live.Relay.Length > 0 && mySecret != null;
        if (!canSend) ImGui.BeginDisabled();
        if (ImGui.Button("Send live")) live.SendNow(key, mySecret!);
        if (!canSend) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            WrappedTooltip(live.Relay.Length == 0
                               ? "Set a relay under Live control first."
                               : "Sends the same code through the relay. Players paired with your key " +
                                 "who have live control on get it by themselves.");

        ImGui.SameLine();
        if (ImGui.Checkbox("Send when my settings change", ref c.AutoSend)) Changed();
        Tip("Sends a live code a few seconds after you change any of the parts ticked above, so " +
            "they follow along as you edit.");

        if (live.SendStatus.Length > 0) ImGui.TextDisabled(live.SendStatus);
        if (live.ReceiptStatus.Length > 0) ImGui.TextDisabled(live.ReceiptStatus);
        if (sendNote.Length > 0) ImGui.TextWrapped(sendNote);

        ImGui.Spacing();
        var ctrl = ImGui.GetIO().KeyCtrl;
        if (!ctrl) ImGui.BeginDisabled();
        if (ImGui.SmallButton("Make a new key")) NewKey();
        if (!ctrl) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            WrappedTooltip("Hold Ctrl and click. Replaces your key and live secret, so everyone paired " +
                           "with you has to pair again before your codes work for them.");
    }

    /// Being controlled: getting codes from the relay by themselves.
    private void DrawReceiveLive()
    {
        var c = cfg.Control;
        if (c.ControllerSecret.Length == 0)
        {
            ImGui.TextDisabled("For live codes, they copy their key again (it now starts with " +
                               ControlCodes.LiveKeyPrefix + "), and you release and pair with it.");
            return;
        }

        if (ImGui.Checkbox("Get their codes live", ref c.Live))
        {
            if (c.Live) live.CheckNow();
            Changed();
        }

        ImGui.SameLine();
        Help("Checks the relay for a new code from them every few seconds while you're logged in, and " +
             "applies it as if you'd pasted it. The relay can't read codes or tell who you are, but like " +
             "any server it sees your IP address when you check.");

        if (ImGui.Checkbox("Tell them when I've applied a code", ref c.Receipts)) Changed();
        ImGui.SameLine();
        Help("Sends a receipt back through the relay each time you apply one of their codes, pasted or " +
             "live, so they know it worked. It tells them when you were online. Off by default.");
        if (c.Receipts)
        {
            ImGui.SetNextItemWidth(200f);
            if (ImGui.InputTextWithHint("Name on receipts", "None", ref c.ReceiptName, 32)) Changed();
            Tip("Shown to them with each receipt, so they can tell who it's from if they control " +
                "several people. Anything you like.");
        }

        if (!c.Live) return;

        if (ImGui.SliderInt("Check every (seconds)", ref c.PollSeconds, LiveControl.MinPollSeconds, LiveControl.MaxPollSeconds))
            Changed();
        ImGui.SameLine();
        Help("How long a new code can take to reach you. Each check is one request to the relay: a " +
             "Cloudflare relay on the free plan allows 100,000 a day for everyone using it, and checking " +
             "every 5 seconds makes 720 an hour while you're logged in.");

        if (live.Relay.Length == 0)
        {
            ImGui.TextDisabled("Set a relay under Live control below.");
            return;
        }

        var ago = live.PolledAt == 0 ? "not checked yet" : $"checked {(Environment.TickCount64 - live.PolledAt) / 1000}s ago";
        ImGui.TextDisabled(live.PollStatus.Length > 0 ? $"{live.PollStatus} ({ago})" : ago);
        ImGui.SameLine();
        if (ImGui.SmallButton("Check now")) live.CheckNow();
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
        ImGui.SetNextItemWidth(220f);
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

        ImGui.SameLine();
        if (from != null)
        {
            if (ImGui.Button("Edit##codeprofile")) StartEditing(from);
            Tip("Opens this profile in the Who, Regions and Presets tabs, so you can set up theirs without " +
                "changing your own. With \"Send when my settings change\", edits go out as you make them.");
            ImGui.SameLine();
        }

        Help("What your codes set their settings to: your own, or a profile from Tools > Profiles. " +
             "A profile lets you give them a different setup from yours.");
    }

    private void DrawRelay()
    {
        var c = cfg.Control;
        if (ImGui.InputTextWithHint("Relay", "https://your-relay.example", ref c.RelayUrl, 256)) Changed();
        ImGui.SameLine();
        Help("The server live codes pass through. BoneCensor doesn't run one: the controller sets one " +
             "up, free on Cloudflare or on their own server (see the relay folder in the BoneCensor " +
             "repository), and gives the people they control its address. Everyone in a pairing must " +
             "use the same one. It only stores the latest code for each pairing, encrypted, for up to " +
             "a week.");

        if (c.RelayUrl.Length == 0)
            ImGui.TextDisabled("No relay set, so live control is off. Pasting codes works without one.");

        if (c.RelayUrl.Length > 0 && c.RelayUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ImGui.TextDisabled("Without https, others on the network can see when you check, though not the codes.");
    }

    /// This player's signing key, kept in its own file beside the settings
    /// so it isn't in the settings file. Null while there's none yet,
    /// unless `make`.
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

            // Keys made before live control have no secret yet.
            var secretFile = Path.Combine(Svc.Pi.ConfigDirectory.FullName, SecretFile);
            if (File.Exists(secretFile) && File.ReadAllBytes(secretFile) is { Length: LiveControl.SecretSize } saved)
            {
                mySecret = saved;
            }
            else
            {
                mySecret = LiveControl.NewSecret();
                File.WriteAllBytes(secretFile, mySecret);
            }
        }
        catch (Exception ex)
        {
            myKeyFailed = true;
            Svc.Log.Warning(ex, $"[BoneCensor] Can't read or make the control key {file}");
        }

        return myKey;
    }

    private void NewKey()
    {
        var file = Path.Combine(Svc.Pi.ConfigDirectory.FullName, KeyFile);
        try
        {
            var key = ControlCodes.NewKey();
            var secret = LiveControl.NewSecret();
            Svc.Pi.ConfigDirectory.Create();
            File.WriteAllBytes(file, ControlCodes.SaveKey(key));
            File.WriteAllBytes(Path.Combine(Svc.Pi.ConfigDirectory.FullName, SecretFile), secret);
            myKey = key;
            mySecret = secret;
            myKeyFailed = false;
            sendNote = "Made a new key. Send it to anyone you control so they can pair again.";
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[BoneCensor] Can't write the control key {file}");
            sendNote = "Couldn't save a new key; the Dalamud log says why.";
        }
    }
}
