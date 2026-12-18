using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace BoneCensor;

/// Numbers about censoring for the stats moodle (MoodleSettings.Stats*):
/// counted only while it's on, and only counts ever go into the moodle,
/// since sync plugins show it to other players.
///
/// Nothing about who was censored is written down. How many different
/// people (and person-region pairs, and pairs for each body part) is kept
/// as a DistinctCount: an estimate that can't be read back or checked
/// against a name. What goes into it is a keyed hash of Name@World, with a
/// random key made each day and thrown away with that day's counts, so not
/// even the key links them to anyone afterwards. Names are only held in
/// memory, to count each person once without hashing them every frame.
internal sealed class MoodleStats
{
    // People and regions: 4 KB each; within 1 of 10, 3 of 100, about 1.6%
    // past that. Body parts only pick the top one: 256 bytes, about 6%.
    private const int PeopleBits = 12;
    private const int PartBits = 8;

    /// What's kept for today and between sessions, in moodle-stats.json.
    /// The names differ from the first version's (lists of hashed names),
    /// so those are dropped when an old file is read, and gone at the next save.
    private sealed class Saved
    {
        public string Day = string.Empty;
        public string Key = string.Empty;
        public string PeopleCount = string.Empty;
        public string RegionCount = string.Empty;
        public Dictionary<RulePart, string> PartCounts = new();
        public double Seconds;
        public int Codes;
        public string LastActiveDay = string.Empty;
        public int Streak;
        public long LastIssuedSeen;
    }

    private readonly Configuration cfg;
    private readonly FrameCost cost;
    private readonly EffectPainter painter;
    private readonly string? file;

    private Saved today = new();
    private byte[] key = Array.Empty<byte>();
    private DistinctCount people = new(PeopleBits);
    private DistinctCount regions = new(PeopleBits);
    private readonly Dictionary<RulePart, DistinctCount> parts = new();

    // In memory only: who and which regions were already counted today,
    // and who since login.
    private readonly HashSet<(string, Guid)> countedToday = new();
    private readonly HashSet<string> peopleToday = new();
    private readonly HashSet<string> sessionPeople = new();
    private double sessionSeconds;
    private bool drewThisFrame;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private double lastFrame;
    private bool dirty;
    private long nextSave;

    public MoodleStats(Configuration cfg, FrameCost cost, EffectPainter painter, string? folder)
    {
        this.cfg = cfg;
        this.cost = cost;
        this.painter = painter;
        file = folder == null ? null : Path.Combine(folder, "moodle-stats.json");
        Load();
    }

    /// Counting: only while the stats moodle is turned on.
    public bool Active
    {
        get
        {
            var m = cfg.Moodles;
            return m.Enabled && m.ShowOnMe && m.StatsOnMe;
        }
    }

    /// The renderer painted `rule` on this player (key: Name@World).
    public void Region(string? key, CensorRule rule)
    {
        drewThisFrame = true;
        if (key == null) return;

        RollOver();
        sessionPeople.Add(key);
        if (!countedToday.Add((key, rule.Id))) return;

        dirty = true;
        if (peopleToday.Add(key)) people.Add(Hash(key));
        var pair = Hash(key + "|" + rule.Id);
        regions.Add(pair);
        if (rule.Part != RulePart.Any)
        {
            if (!parts.TryGetValue(rule.Part, out var part)) parts[rule.Part] = part = new DistinctCount(PartBits);
            part.Add(pair);
        }

        if (today.LastActiveDay != today.Day)
        {
            today.Streak = today.LastActiveDay == Yesterday() ? today.Streak + 1 : 1;
            today.LastActiveDay = today.Day;
        }
    }

    /// Once a censor frame, after the renderer: time spent censoring.
    public void FrameDone()
    {
        var now = clock.Elapsed.TotalSeconds;
        var dt = Math.Min(now - lastFrame, 0.5);
        lastFrame = now;
        if (!drewThisFrame) return;
        drewThisFrame = false;

        RollOver();
        today.Seconds += dt;
        sessionSeconds += dt;
        dirty = true;
    }

    /// A new session (logout): the counts since you logged in start over.
    public void NewSession()
    {
        sessionPeople.Clear();
        sessionSeconds = 0;
    }

    /// Once a frame from the draw thread: codes applied, and saving now and then.
    public void Update()
    {
        if (!Active) return;
        RollOver();

        var issued = cfg.Control.LastIssued;
        if (issued != today.LastIssuedSeen)
        {
            if (today.LastIssuedSeen != 0 && issued > today.LastIssuedSeen) today.Codes++;
            today.LastIssuedSeen = issued;
            dirty = true;
        }

        var ms = Environment.TickCount64;
        if (dirty && ms >= nextSave)
        {
            nextSave = ms + 60_000;
            Save();
        }
    }

    /// The placeholders and what each is now, in the order the settings list them.
    public List<(string Name, string Value, string About)> Values()
    {
        RollOver();
        var c = cfg.Control;
        var paired = ControlCodes.Paired(cfg);
        var last = cost.Last;

        return new List<(string, string, string)>
        {
            ("people",         people.Count().ToString(), "people censored today (an estimate, close)"),
            ("people_session", sessionPeople.Count.ToString(), "people censored since you logged in"),
            ("regions",        regions.Count().ToString(), "regions censored today, each region on each person once (an estimate, close)"),
            ("time",           Duration(today.Seconds), "time spent censoring today"),
            ("time_session",   Duration(sessionSeconds), "time spent censoring since you logged in"),
            ("nearby",         ((int)Math.Round(last.Characters)).ToString(), "characters being censored right now"),
            ("onscreen",       ((int)Math.Round(last.Regions)).ToString(), "regions on screen right now"),
            ("profile",        Profiles.Find(cfg, cfg.LastProfile)?.Name ?? "my own", "the profile last switched to"),
            ("controller",     paired ? ControlCodes.Who(cfg) : "nobody", "who controls your settings"),
            ("control_left",   !paired ? "-" : c.Until == 0 ? "until released"
                                   : Duration(Math.Max(0, (c.Until - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0)),
                               "how long control lasts"),
            ("codes",          today.Codes.ToString(), "control codes applied today"),
            ("caption",        painter.RecentCaption(5) ?? "", "a caption shown on a region right now"),
            ("part",           TopPart(), "the body part censored most today"),
            ("streak",         today.Streak.ToString(), "days in a row with something censored"),
        };
    }

    /// `text` with each {name} replaced by its value. Values can't open or
    /// close Moodles' [tags]; unknown names are left as they are.
    public string Fill(string text, List<(string Name, string Value, string About)> values)
    {
        var sb = new StringBuilder(text);
        foreach (var (name, value, _) in values)
            sb.Replace("{" + name + "}", value.Replace('[', '(').Replace(']', ')'));
        return sb.ToString();
    }

    private string TopPart()
    {
        var best = RulePart.Any;
        var most = 0;
        foreach (var (part, count) in parts)
            if (count.Count() is var n && n > most) (best, most) = (part, n);
        return most == 0 ? "nothing yet" : best.ToString().ToLowerInvariant();
    }

    internal static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m";
        return $"{t.Seconds}s";
    }

    private static string Today() => DateTime.Now.ToString("yyyy-MM-dd");
    private static string Yesterday() => DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd");

    /// A new day starts today's counts over; the streak and codes seen carry on.
    private void RollOver()
    {
        var day = Today();
        if (today.Day == day && key.Length > 0) return;
        if (today.Day != day)
        {
            today = new Saved
            {
                Day = day,
                LastActiveDay = today.LastActiveDay,
                Streak = today.LastActiveDay == Yesterday() || today.LastActiveDay == day ? today.Streak : 0,
                LastIssuedSeen = today.LastIssuedSeen,
            };
            people = new DistinctCount(PeopleBits);
            regions = new DistinctCount(PeopleBits);
            parts.Clear();
            countedToday.Clear();
            peopleToday.Clear();
        }

        // Each day its own key; yesterday's goes with yesterday's counts.
        key = RandomNumberGenerator.GetBytes(32);
        dirty = true;
    }

    /// A keyed hash of `text` with today's key, as DistinctCount takes it.
    private ulong Hash(string text)
        => BitConverter.ToUInt64(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)), 0);

    private void Load()
    {
        if (file == null || !File.Exists(file)) return;
        try
        {
            today = JsonConvert.DeserializeObject<Saved>(File.ReadAllText(file)) ?? new Saved();
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[BoneCensor] Couldn't read the moodle stats; starting them over");
            today = new Saved();
        }

        // A file from before the counts were kept this way has no key: its
        // counts are left behind (RollOver makes a key), the rest carries on.
        if (today.Key.Length == 0 || today.Day != Today()) return;
        try
        {
            key = Convert.FromBase64String(today.Key);
        }
        catch (FormatException)
        {
            key = Array.Empty<byte>();
            return;
        }

        people = DistinctCount.Load(today.PeopleCount, PeopleBits);
        regions = DistinctCount.Load(today.RegionCount, PeopleBits);
        foreach (var (part, saved) in today.PartCounts)
            if (Enum.IsDefined(part)) parts[part] = DistinctCount.Load(saved, PartBits);
    }

    public void Save()
    {
        if (file == null || !dirty) return;
        dirty = false;
        try
        {
            // A whole new file swapped in, so a crash mid-write leaves the
            // last one as it was rather than a cut-off one.
            today.Key = Convert.ToBase64String(key);
            today.PeopleCount = people.Save();
            today.RegionCount = regions.Save();
            today.PartCounts = new Dictionary<RulePart, string>();
            foreach (var (part, count) in parts) today.PartCounts[part] = count.Save();

            var temp = file + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(today));
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[BoneCensor] Couldn't save the moodle stats");
        }
    }
}
