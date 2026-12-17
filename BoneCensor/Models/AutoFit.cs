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

    /// A fit that failed because the character was still loading is tried
    /// again after this long.
    private const long RetryMs = 15_000;

    /// How far a fit may take the radius from the rule's own. The fit
    /// measures all the skin weighted to the bone, which on vanilla chests is
    /// most of the breast, while the rule's radius is the spot it was tuned
    /// to cover, and already follows the bone's scale and the bust slider.
    private const float MinRadius = 0.75f, MaxRadius = 1.25f;

    private sealed class Fit
    {
        public int Stamp;
        public long DoneAt;
        public bool Retry;
        public Task<MeshExtents.FitResult>? Task;
        public bool Ok;
        public Vector3 Offset;
        public float Radius;
        public FitPins? Pins;
    }

    private sealed class Character
    {
        public string Outfit = string.Empty;
        public long CheckedAt;
        public long SeenAt;
        public readonly Dictionary<Guid, Fit> Fits = new();
    }

    private readonly Configuration cfg;
    private readonly Dictionary<ulong, Character> characters = new();
    // Fits measuring right now, including ones whose result was dropped.
    private readonly List<Task> running = new(MaxRunning);
    private long now;

    public AutoFit(Configuration cfg) => this.cfg = cfg;

    /// Fits that have finished and worked, for Accuracy > Auto-fit.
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
    /// `pins`, when there are any, place the region on the skin it measured
    /// instead of at the offset (FitPins).
    public bool TryGet(ICharacter chr, CensorRule rule, in RulePlacement.Resolved rr,
                       out Vector3 offset, out float radius, out FitPins? pins)
    {
        offset = default;
        radius = 0f;
        pins = null;

        if (!characters.TryGetValue(chr.GameObjectId, out var c))
            characters[chr.GameObjectId] = c = new Character();
        c.SeenAt = now;

        // First sight (never checked) or due again.
        if (c.CheckedAt == 0 || now - c.CheckedAt > OutfitCheckMs)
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
            (fit.Retry && fit.Task == null && now - fit.DoneAt > RetryMs))
        {
            if (running.Count >= MaxRunning) return false;
            c.Fits[rule.Id] = fit = Start(chr, rule, stamp);
        }

        if (fit.Task is { } task)
        {
            if (!task.IsCompleted) return false;
            fit.Task = null;
            fit.DoneAt = now;

            if (task.IsCompletedSuccessfully)
            {
                var r = task.Result;
                fit.Ok = r.Ok;
                fit.Retry = !r.Ok && r.Loading;
                fit.Offset = r.LocalOffset;
                fit.Radius = r.Radius;
                fit.Pins = r.Ok ? r.Pins : null;
                Svc.Log.Debug($"[BoneCensor] Fitted '{rule.Name}' to {NameCache.Name(chr)}: " +
                              (r.Ok ? $"{r.Note}, local offset {r.LocalOffset:F3}" : $"not used: {r.Note}") +
                              (r.Detail.Length > 0 ? $" ({r.Detail})" : string.Empty));
            }
            else if (task.IsFaulted)
            {
                fit.Retry = true;
                Svc.Log.Debug(task.Exception!, $"[BoneCensor] Automatic fit of '{rule.Name}' failed");
            }
        }

        offset = fit.Offset;
        radius = Math.Clamp(fit.Radius, rr.Radius * MinRadius, rr.Radius * MaxRadius);
        pins = fit.Pins;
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
            HashCode.Combine(rule.BoneA, rr.Space, rr.Offset, rule.MirrorRight, rule.ScaleWithBone, rule.BustSensitivity,
                             rule.FlipX),
            HashCode.Combine(cfg.FitSource, cfg.FitPadding, cfg.FitBoxShrink, cfg.FitUseWeights, cfg.FitWeightThreshold),
            HashCode.Combine(cfg.FitSpatialFallback, cfg.FitGatherRadius, cfg.FitConeDegrees, cfg.FitPercentile,
                             cfg.FitMinSamples));
}
