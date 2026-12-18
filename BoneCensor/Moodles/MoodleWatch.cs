using System;
using System.Collections.Generic;

namespace BoneCensor;

/// What BoneCensor does with your own moodles: switches profile when you get
/// or lose one (MoodleSettings.Triggers), and puts one of yours on you while
/// censoring is on or someone controls your settings (ShowOnMe), and a copy
/// of one with numbers about censoring in it (StatsOnMe, MoodleStats).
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
    private readonly MoodleStats stats;

    // The stats moodle: the text last put on, when, and whether it was put
    // on at the last look, so the next look can tell if Moodles refused it.
    private string statsText = string.Empty;
    private long statsAt;
    private bool statsJustPut;

    /// Why the stats moodle isn't on you, or empty.
    public string StatsProblem { get; private set; } = string.Empty;

    /// Whether each trigger's moodle was on you at the last look; missing
    /// when not known yet.
    private readonly Dictionary<Guid, bool> had = new();
    private long next;

    public MoodleWatch(Configuration cfg, MoodlesIpc ipc, MoodleStats stats)
    {
        this.cfg = cfg;
        this.ipc = ipc;
        this.stats = stats;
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

        var triggers = cfg.Moodles.Triggers.Count > 0;
        var statsOn = cfg.Moodles.PutOn.Contains(cfg.Moodles.StatsId);
        if (!triggers) had.Clear();
        if (!statsOn) StatsProblem = string.Empty;
        if (!ipc.Active || (!triggers && !statsOn))
        {
            had.Clear();
            return;
        }

        if (ipc.Mine() is not { } mine) return;
        if (triggers)
        {
            var titles = new List<string>(mine.Count);
            foreach (var (_, title) in mine) titles.Add(title);
            Triggers(titles);
        }

        if (statsOn) KeepStats(mine, now);
    }

    /// The stats moodle's title and description now; null without a template.
    public (string Title, string Description)? StatsText()
    {
        if (ipc.Template(cfg.Moodles.StatsTemplate) is not { } t) return null;
        var values = stats.Values();
        return (stats.Fill(t.Title, values), stats.Fill(t.Description, values));
    }

    private bool PutStats()
    {
        statsJustPut = false;
        if (StatsText() is not { } text)
        {
            StatsProblem = "its template isn't in your Moodles list any more";
            return false;
        }

        if (!ipc.PutOnMeCopy(cfg.Moodles.StatsTemplate, cfg.Moodles.StatsId, text.Title, text.Description))
            return false;

        statsText = text.Title + "\n" + text.Description;
        statsAt = Environment.TickCount64;
        statsJustPut = true;
        return true;
    }

    /// Notices a stats moodle Moodles refused, and updates the one on you
    /// when its numbers change, at most every StatsMinutes. One you took off
    /// yourself isn't put back.
    private void KeepStats(List<(Guid Id, string Title)> mine, long now)
    {
        var id = cfg.Moodles.StatsId;
        var on = mine.Exists(x => x.Id == id);
        if (!on)
        {
            if (statsJustPut)
                StatsProblem = "Moodles didn't put it on. In Moodles' settings, \"Allow other plugins apply Moodles.\" " +
                               "and \"Allow applying moodles from everyone.\" have to be on, and the template has to be " +
                               "a moodle Moodles itself would apply (an icon and a title)";
            statsJustPut = false;
            return;
        }

        statsJustPut = false;
        StatsProblem = string.Empty;
        if (now - statsAt < Math.Clamp(cfg.Moodles.StatsMinutes, 1, 60) * 60_000L) return;
        if (StatsText() is not { } text || text.Title + "\n" + text.Description == statsText) return;
        PutStats();
    }

    /// Your moodles BoneCensor should have on you now.
    private HashSet<Guid> Wanted()
    {
        var want = new HashSet<Guid>();
        var m = cfg.Moodles;
        if (!m.Enabled || !m.ShowOnMe) return want;
        if (cfg.Enabled && m.WhileCensoring != Guid.Empty) want.Add(m.WhileCensoring);
        if (ControlCodes.Paired(cfg) && m.WhileControlled != Guid.Empty) want.Add(m.WhileControlled);
        if (m.StatsOnMe && m.StatsTemplate != Guid.Empty && (m.StatsAlways || cfg.Enabled)) want.Add(m.StatsId);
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
            if (putOn.Contains(id) || !(id == cfg.Moodles.StatsId ? PutStats() : ipc.PutOnMe(id))) continue;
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
        cfg.LastProfile = p.Id;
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
