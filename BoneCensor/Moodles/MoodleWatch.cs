using System;
using System.Collections.Generic;

namespace BoneCensor;

/// What BoneCensor does with your own moodles: switches profile when you get
/// or lose one (MoodleSettings.Triggers), and puts one of yours on you while
/// censoring is on or someone controls your settings (ShowOnMe).
///
/// Putting a moodle on yourself through Moodles' calls has a cost: Moodles
/// then treats the moodles applied to you as another plugin's to manage,
/// and takes all of them off when your character leaves the screen, at
/// logout for one (kawaii/Moodles#116, open as of December 2026); the
/// moodles and presets you made are kept. MoodlesFlagFix works around it.
internal sealed class MoodleWatch : IDisposable
{
    private const long EveryMs = 1000;

    private readonly Configuration cfg;
    private readonly MoodlesIpc ipc;

    /// Whether each trigger's moodle was on you at the last look; missing
    /// when not known yet.
    private readonly Dictionary<Guid, bool> had = new();
    private long next;

    public MoodleWatch(Configuration cfg, MoodlesIpc ipc)
    {
        this.cfg = cfg;
        this.ipc = ipc;
    }

    /// Once a frame, from the draw thread, before MoodlesIpc.Update.
    public void Update()
    {
        var now = Environment.TickCount64;
        if (now < next) return;
        next = now + EveryMs;

        if (!Svc.ClientState.IsLoggedIn || Svc.Objects.LocalPlayer == null)
        {
            had.Clear();
            return;
        }

        if (Reconcile(Wanted())) cfg.Save();

        if (!ipc.Active || cfg.Moodles.Triggers.Count == 0)
        {
            had.Clear();
            return;
        }

        if (ipc.Mine() is { } mine) Triggers(mine);
    }

    /// Your moodles BoneCensor should have on you now.
    private HashSet<Guid> Wanted()
    {
        var want = new HashSet<Guid>();
        var m = cfg.Moodles;
        if (!m.Enabled || !m.ShowOnMe) return want;
        if (cfg.Enabled && m.WhileCensoring != Guid.Empty) want.Add(m.WhileCensoring);
        if (ControlCodes.Paired(cfg) && m.WhileControlled != Guid.Empty) want.Add(m.WhileControlled);
        return want;
    }

    /// Puts on what's wanted and not on, takes off what's on and not wanted.
    /// One you took off yourself isn't put back until it's wanted again.
    /// True when PutOn changed.
    private bool Reconcile(HashSet<Guid> want)
    {
        var putOn = cfg.Moodles.PutOn;
        if (want.Count == 0 && putOn.Count == 0) return false;
        if (!ipc.Ready) return false;

        var changed = false;
        for (var i = putOn.Count - 1; i >= 0; i--)
        {
            if (want.Contains(putOn[i]) || !ipc.TakeOffMe(putOn[i])) continue;
            putOn.RemoveAt(i);
            changed = true;
        }

        foreach (var id in want)
        {
            if (putOn.Contains(id) || !ipc.PutOnMe(id)) continue;
            putOn.Add(id);
            changed = true;
        }

        return changed;
    }

    private void Triggers(IReadOnlyList<string> mine)
    {
        foreach (var t in cfg.Moodles.Triggers.ToArray())
        {
            if (MoodleMatch.Plain(t.Title).Length == 0) continue;

            var on = false;
            foreach (var s in mine) on |= MoodleMatch.Same(s, t.Title);

            var known = had.TryGetValue(t.Id, out var was);
            had[t.Id] = on;

            // Already on when first seen counts as getting it; already off
            // doesn't count as losing it.
            if (on && (!known || !was)) Switch(t.OnProfile, t.Title, got: true);
            else if (!on && known && was) Switch(t.OffProfile, t.Title, got: false);
        }
    }

    private void Switch(Guid profile, string title, bool got)
    {
        if (Profiles.Find(cfg, profile) is not { } p) return;

        var areas = Profiles.Switchable(cfg);
        Profiles.Restore(cfg, p, areas);
        cfg.Save();

        var why = got ? $"you got the moodle \"{title}\"" : $"the moodle \"{title}\" went";
        var kept = areas == ControlAreas.All ? "" : $" What {ControlCodes.Who(cfg)} sets stayed as they set it.";
        Svc.Chat.Print($"BoneCensor: switched to profile \"{p.Name}\": {why}.{kept}");
        Svc.Log.Information($"[BoneCensor] Moodle trigger: switched to profile \"{p.Name}\" ({why})");
    }

    /// Takes off what BoneCensor put on you, as the plugin stops.
    public void Dispose()
    {
        if (cfg.Moodles.PutOn.Count > 0 && Svc.Objects.LocalPlayer != null && Reconcile(new HashSet<Guid>()))
            cfg.Save();
    }
}
