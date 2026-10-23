using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Types;

namespace BoneCensor;

/// Runs "Auto-fit from model" on every censored character by itself and
/// keeps the results in memory, one per character and rule. Nothing is
/// written to the settings: a fit only lasts while the character is around,
/// and is measured again when their outfit or the rule's placement changes.
/// Draw thread only; the measuring itself runs on a worker.
internal sealed class AutoFit
{
    /// Fits measuring at once. Each parses the character's models the first
    /// time they're seen, so a crowd is worked through a few at a time.
    private const int MaxRunning = 2;

    /// How often a character's model list is read again to notice an
    /// outfit change.
    private const long OutfitCheckMs = 2000;

    /// Characters not drawn for this long are forgotten.
    private const long ForgetMs = 60_000;

    /// A fit that didn't work is tried again after this long, in case the
    /// character was still loading.
    private const long RetryMs = 15_000;

    private sealed class Fit
    {
        public int Stamp;
        public long DoneAt;
        public Task<MeshExtents.FitResult>? Task;
        public bool Ok;
        public Vector3 Offset;
        public float Radius;
    }

    private sealed class Character
    {
        public string Outfit = string.Empty;
        public long CheckedAt = long.MinValue;
        public long SeenAt;
        public readonly Dictionary<Guid, Fit> Fits = new();
    }

    private readonly Configuration cfg;
    private readonly Dictionary<ulong, Character> characters = new();
    // Fits measuring right now, including ones whose result was dropped.
    private readonly List<Task> running = new(MaxRunning);
    private long now;

    public AutoFit(Configuration cfg) => this.cfg = cfg;

    /// Fits that have finished and worked, for Tools > Debug.
    public int Fitted
    {
        get
        {
            var n = 0;
            foreach (var c in characters.Values)
                foreach (var f in c.Fits.Values)
                    if (f.Ok) n++;
            return n;
        }
    }

    public int Running => running.Count;

    public void ForgetAll() => characters.Clear();

    /// Once per frame, before any TryGet.
    public void BeginFrame()
    {
        now = Environment.TickCount64;
        running.RemoveAll(t => t.IsCompleted);
        if (characters.Count == 0) return;

        List<ulong>? stale = null;
        foreach (var (id, c) in characters)
            if (now - c.SeenAt > ForgetMs) (stale ??= new()).Add(id);
        if (stale != null)
            foreach (var id in stale) characters.Remove(id);
    }

    /// Whether this rule, on this character, uses a fit: on, a single bone
    /// (the fit measures Bone A only, so a capsule keeps its own offset),
    /// and no player override of theirs, which always wins.
    public bool Applies(CensorRule rule, in RulePlacement.Resolved rr)
        => cfg.AutoFitEveryone && rule.AutoFit && !rr.FromPlayer && string.IsNullOrEmpty(rule.BoneB);

    /// This character's fit for the rule, or false while it's measuring or
    /// when it couldn't be measured; the rule's own placement applies then.
    /// Starts a fit when there's none yet.
    public bool TryGet(ICharacter chr, CensorRule rule, in RulePlacement.Resolved rr,
                       out Vector3 offset, out float radius)
    {
        offset = default;
        radius = 0f;

        if (!characters.TryGetValue(chr.GameObjectId, out var c))
            characters[chr.GameObjectId] = c = new Character();
        c.SeenAt = now;

        if (now - c.CheckedAt > OutfitCheckMs)
        {
            c.CheckedAt = now;
            var outfit = string.Join('|', MeshExtents.ModelPaths(chr, log: false));
            if (outfit != c.Outfit)
            {
                // Fits still measuring finish on their own and are dropped.
                c.Outfit = outfit;
                c.Fits.Clear();
            }
        }

        if (c.Outfit.Length == 0) return false;

        var stamp = Stamp(rule, rr);
        if (!c.Fits.TryGetValue(rule.Id, out var fit) || fit.Stamp != stamp ||
            (!fit.Ok && fit.Task == null && now - fit.DoneAt > RetryMs))
        {
            if (running.Count >= MaxRunning) return false;
            c.Fits[rule.Id] = fit = Start(chr, rule, stamp);
        }

        if (fit.Task is { } task)
        {
            if (!task.IsCompleted) return false;
            fit.Task = null;
            fit.DoneAt = now;

            if (task.IsCompletedSuccessfully && task.Result.Ok)
            {
                fit.Ok = true;
                fit.Offset = task.Result.LocalOffset;
                fit.Radius = task.Result.Radius;
            }
            else if (task.IsFaulted)
            {
                Svc.Log.Debug(task.Exception!, $"[BoneCensor] Automatic fit of '{rule.Name}' failed");
            }
        }

        offset = fit.Offset;
        radius = fit.Radius;
        return fit.Ok;
    }

    private Fit Start(ICharacter chr, CensorRule rule, int stamp)
    {
        var fit = new Fit { Stamp = stamp, DoneAt = now };
        try
        {
            fit.Task = MeshExtents.FitAsync(chr, rule, cfg, log: false);
            running.Add(fit.Task);
        }
        catch (Exception ex)
        {
            // Not measured: kept as failed until the outfit or rule changes.
            Svc.Log.Debug(ex, $"[BoneCensor] Automatic fit of '{rule.Name}' failed");
        }

        return fit;
    }

    /// What a fit was measured from. The fit measures along the rule's
    /// offset direction, so a change to any of it needs a new one.
    private int Stamp(CensorRule rule, in RulePlacement.Resolved rr)
        => HashCode.Combine(
            HashCode.Combine(rule.BoneA, rr.Space, rr.Offset, rule.MirrorRight, rule.ScaleWithBone, rule.BustSensitivity),
            HashCode.Combine(cfg.FitSource, cfg.FitPadding, cfg.FitBoxShrink, cfg.FitUseWeights, cfg.FitWeightThreshold),
            HashCode.Combine(cfg.FitSpatialFallback, cfg.FitGatherRadius, cfg.FitConeDegrees, cfg.FitPercentile,
                             cfg.FitMinSamples));
}
