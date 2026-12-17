using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;

namespace BoneCensor;

/// Why your target is or isn't censored, rule by rule: the same checks as
/// Draw, in its order, written out. Logged whenever the target changes and
/// shown in Accuracy > Mesh cover, since the checks themselves say nothing.
internal sealed partial class CensorRenderer
{
    private ulong reportedTarget = ulong.MaxValue;
    private long reportedAt;

    /// The last report on your target; empty with no target.
    public IReadOnlyList<string> TargetReport => targetReport;
    private List<string> targetReport = new();

    private readonly Dictionary<string, BoneXf> reportBones = new(256, StringComparer.Ordinal);


    // Your target's automatic fit per rule, as last drawn, for the report.
    private readonly Dictionary<Guid, string> targetFit = new();
    private ulong targetFitOf;

    /// Records how the target's fit for `rule` was used this frame.
    private void NoteFit(CensorRule rule, bool applies, bool fitted, FitPins? pins, bool posed, LiveBones bones)
    {
        if (targetFitOf != reportedTarget)
        {
            targetFit.Clear();
            targetFitOf = reportedTarget;
        }

        targetFit[rule.Id] =
            !applies ? "no automatic fit (off, on a capsule, or their player override)" :
            !fitted ? "automatic fit measuring, or not usable (see the Fitted lines)" :
            pins == null ? "fitted offset, not pinned to the skin (fit from a bone box)" :
            !posed ? $"pinned to {pins.Count} points, but their bones aren't on the skeleton now; offset used" :
            $"pinned to {pins.Count} points, follows {pins.Describe()}; " +
            (bones.AnyStale ? $"pose read out of date, {bones.Recomputed} bones rebuilt from physics" : "pose in sync");
    }

    /// The pinned points as small cyan dots, and the centre they give as a
    /// ring, so a screenshot shows whether they sit on the skin. On the
    /// foreground list: the region itself, painted later, would hide them.
    /// Under the UI there is no ImGui frame to get that list from, so they go
    /// into `censor`, where the region does hide them.
    private void DrawFitPoints(Dalamud.Bindings.ImGui.ImDrawListPtr censor, FitPins pins,
                               IReadOnlyDictionary<string, BoneXf> bones, Vector3 centre)
    {
        var dl = painter.HasUnder && painter.Under.Active ? censor : Dalamud.Bindings.ImGui.ImGui.GetForegroundDrawList();
        foreach (var p in pins.Points(bones))
            if (Projection.WorldToScreen(p, out var s, out _))
                dl.AddCircleFilled(s, 2.5f, 0xFFFFFF00u);
        if (Projection.WorldToScreen(centre, out var c, out _))
            dl.AddCircle(c, 7f, 0xFFFFFF00u, 16, 2f);
    }
    private readonly List<CensorRule> reportRules = new(16);

    /// Once a frame from Draw, after the frame's setup. Writes a report on
    /// the target when it changes, and refreshes it every few seconds.
    private void ReportTarget(ICharacter me)
    {
        var tgt = Svc.Targets.Target as ICharacter;
        var id = tgt?.GameObjectId ?? 0;
        var now = Environment.TickCount64;
        if (id == reportedTarget && now - reportedAt < 3000) return;

        var changed = id != reportedTarget;
        reportedTarget = id;
        reportedAt = now;
        if (tgt == null)
        {
            targetReport = new();
            return;
        }

        var report = Explain(tgt, me);
        var same = report.Count == targetReport.Count && report.TrueForAll(targetReport.Contains);
        targetReport = report;
        if (changed || !same)
            Svc.Log.Information($"[BoneCensor] Target {tgt.Name.TextValue}:{Environment.NewLine}  " +
                                string.Join($"{Environment.NewLine}  ", report));
    }

    private List<string> Explain(ICharacter chr, ICharacter me)
    {
        var lines = new List<string>();
        var traits = CharacterTraits.Read(chr);
        lines.Add(traits.Valid
            ? $"{chr.ObjectKind}, {traits.Mask} ({(traits.Gender == 1 ? "feminine" : "masculine")}, key {traits.Key}), " +
              $"bust {traits.Bust}, model race c{RaceDeformer.WearerOf(chr):D4}"
            : $"{chr.ObjectKind}, race unreadable");

        var why = WhyNotCensored(chr, me, traits);
        if (why != null)
        {
            lines.Add($"NOT CENSORED: {why}");
            return lines;
        }

        lines.Add("censored (passes Scope)");

        if (!SkeletonReader.TryGetBones(chr.Address, reportBones))
        {
            lines.Add("skeleton unreadable: no regions can be placed");
            return lines;
        }

        var player = copies.PlayerFor(chr);
        var who = NameCache.Key(player ?? chr);
        var has = genitals.For(chr, traits);
        RuleSides.Expand(cfg.Rules, reportRules);
        foreach (var rule in reportRules)
        {
            var name = RuleSides.SourceOf(rule.Id) != rule.Id ? $"{rule.Name} ({rule.BoneA})" : rule.Name;
            lines.Add($"rule '{name}': {RuleVerdict(rule, traits, who, has)}");
        }

        return lines;
    }

    /// Why Draw skips the character as a whole, or null when it doesn't.
    private string? WhyNotCensored(ICharacter chr, ICharacter me, in CharacterTraits traits)
    {
        if (chr.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Cutscene))
            return $"{chr.ObjectKind} characters are never censored";

        var byMoodle = moodles.Active && (cfg.MoodlesCensor.Count > 0 || cfg.MoodlesSkip.Count > 0);
        var player = cfg.PlayersOnly || byMoodle || cfg.Rules.Exists(r => r.Players.Count > 0) ? copies.PlayerFor(chr) : null;
        if (cfg.PlayersOnly && player == null) return "Scope: players only, and this isn't one (or a copy of one)";

        if (byMoodle && !ShouldCensor(chr, player, me.GameObjectId, true) &&
            ShouldCensor(chr, player, me.GameObjectId, false))
            return "Scope: they show a moodle from \"Don't censor anyone showing\"";

        if (!ShouldCensor(chr, player, me.GameObjectId, byMoodle))
            return cfg.Filter switch
            {
                TargetFilter.EveryoneButMe => "Scope: everyone but me, and this is you",
                TargetFilter.Whitelist     => $"Scope: whitelist, and '{NameCache.Name(chr)}' isn't on it",
                TargetFilter.Blacklist     => $"Scope: blacklist, and '{NameCache.Name(chr)}' is on it",
                _                          => $"Scope: who is censored is {cfg.Filter}",
            };

        if (!traits.Valid)
        {
            if (cfg.SkipUnknownRace) return "Scope: race unreadable, and characters of unknown race are skipped";
        }
        else
        {
            if ((cfg.Races & traits.Mask) == 0) return $"Scope: {traits.Mask} is turned off";
            if (cfg.Gender == GenderFilter.MasculineOnly && traits.Gender != 0) return "Scope: masculine bodies only";
            if (cfg.Gender == GenderFilter.FeminineOnly && traits.Gender != 1) return "Scope: feminine bodies only";
            if (traits.Bust < cfg.MinBust) return $"Scope: bust slider {traits.Bust} is under the minimum {cfg.MinBust}";
        }

        if (cfg.Genitals != GenitalFilter.Any && !Genitals.Matches(cfg.Genitals, genitals.For(chr, traits)))
            return $"Scope: only those with {cfg.Genitals}, and they have {genitals.For(chr, traits)}";

        var dist = Vector3.Distance(chr.Position, me.Position);
        if (dist > cfg.MaxDistance) return $"Scope: {dist:0.#} m away, past the {cfg.MaxDistance:0.#} m limit";

        return null;
    }

    /// Why Draw skips one rule on this character, or where it would place it.
    private string RuleVerdict(CensorRule rule, in CharacterTraits traits, string? who, Genitalia has)
    {
        if (!rule.Enabled) return "turned off";
        if (!reportBones.ContainsKey(rule.BoneA)) return $"bone '{rule.BoneA}' isn't on this skeleton";
        if (!rule.ForBodyType(traits)) return $"body type is {rule.BodyType}";
        if (RuleSides.Skip(rule, reportBones)) return "skipped: a better bone for this side is on the skeleton";
        if (rule.OnlyIf != GenitalFilter.Any && !Genitals.Matches(rule.OnlyIf, has))
            return $"only if they have {rule.OnlyIf}, and they have {has}";

        var rr = RulePlacement.Resolve(rule, traits, who);
        if (!rr.Enabled) return "turned off for them by their player override";
        return "placed" + (rr.FromPlayer ? " (their player override)" : string.Empty) +
               (targetFitOf == reportedTarget && targetFit.TryGetValue(rule.Id, out var fit) ? $"; {fit}" : string.Empty) +
               (rule.MinSkinPercent > 0 ? $"; drawn only with {rule.MinSkinPercent}% skin under it" : string.Empty) +
               (cfg.SkipClothedRegions ? "; skipped where mesh cover finds clothing" : string.Empty);
    }
}
