using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;

namespace BoneCensor;

/// A whole setup as text: every rule with the styles it links to, so one
/// paste gives someone a working set of regions. Imports merge instead of
/// replacing: rules the player already has keep their own placement, and only
/// gain the race overrides they're missing. Player overrides are never
/// shared, since they name other players.
internal static class SetupShare
{
    public const string Prefix = "BCSETUP1:";

    internal const int MaxRules = 64;
    internal const int MaxStyles = 64;
    private const int MaxOverrides = 64;
    private const int MaxInput = 1024 * 1024;
    private const int MaxJson = 8 * 1024 * 1024;

    internal sealed class Shared
    {
        public List<CensorRule> Rules = new();
        public List<CensorStyle> Styles = new();
    }

    /// StylesKept counts shared styles that were already here and reused.
    public sealed record Result(int RulesAdded, int RulesMerged, int OverridesAdded, int StylesAdded, int StylesKept);

    public static string Export(Configuration cfg)
    {
        var shared = new Shared();
        var linked = new HashSet<Guid>();
        foreach (var r in cfg.Rules)
        {
            var copy = Copy(r);
            copy.Players.Clear();
            foreach (var e in copy.Effects) e.Path = StickerPaths.Store(e.Path);
            shared.Rules.Add(copy);
            if (r.Effects.Count == 0 && cfg.StyleById(r.StyleId) != null) linked.Add(r.StyleId);
        }

        foreach (var st in cfg.Styles)
        {
            if (!linked.Contains(st.Id)) continue;
            var copy = Copy(st);
            foreach (var e in copy.Effects) e.Path = StickerPaths.Store(e.Path);
            shared.Styles.Add(copy);
        }

        var json = JsonConvert.SerializeObject(shared, StyleShare.Settings);
        using var buffer = new MemoryStream();
        using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(json));
        return Prefix + Convert.ToBase64String(buffer.ToArray());
    }

    /// The setup in `text`, checked and clamped, or why it isn't one.
    public static bool TryRead(string? text, out Shared setup, out string error)
    {
        setup = new Shared();
        error = string.Empty;

        text = text?.Trim() ?? string.Empty;
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = text.StartsWith(StyleShare.Prefix, StringComparison.Ordinal)
                ? "that's a style, not a setup - import it in the Looks tab"
                : "that isn't a BoneCensor setup (it should start with " + Prefix + ")";
            return false;
        }

        if (text.Length > MaxInput)
        {
            error = "that text is too long to be a setup";
            return false;
        }

        Shared? read;
        try
        {
            var packed = Convert.FromBase64String(text[Prefix.Length..]);
            using var deflate = new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress);
            var json = StyleShare.ReadCapped(deflate, MaxJson);
            if (json == null)
            {
                error = "that setup is too large";
                return false;
            }

            read = JsonConvert.DeserializeObject<Shared>(json, StyleShare.Settings);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException)
        {
            error = "that text is damaged or incomplete - copy it again";
            return false;
        }

        if (read?.Rules is not { Count: > 0 })
        {
            error = "that setup has no regions";
            return false;
        }

        foreach (var r in read.Rules)
            if (r != null && setup.Rules.Count < MaxRules) setup.Rules.Add(Sanitise(r));
        foreach (var st in read.Styles ?? new List<CensorStyle>())
            if (st != null && setup.Styles.Count < MaxStyles) setup.Styles.Add(Sanitise(st));
        return true;
    }

    /// Adds `setup` to `cfg` without overwriting anything:
    /// - A rule the player already has (same Id, or same name and Bone A)
    ///   keeps its bones, offset, radius, space, anchor, style and overrides,
    ///   and only gains race overrides for races it has none for, and a body
    ///   part if it had none.
    /// - Other rules are added as they come.
    /// - A style the player already has by Id is left alone; if the shared one
    ///   differs it's added beside it as a copy for the new rules to use.
    public static Result Merge(Configuration cfg, Shared setup)
    {
        int rulesAdded = 0, rulesMerged = 0, overrides = 0, stylesAdded = 0, stylesKept = 0;

        // Shared style Id -> the style here the imported rules should use.
        var styleFor = new Dictionary<Guid, Guid>();
        foreach (var st in setup.Styles)
        {
            var sharedId = st.Id;

            // Already here with the same layers: use it. That's the same Id,
            // or a copy brought in by an earlier import of this setup.
            var have = cfg.Styles.Find(x => x.Id == sharedId && SameLayers(x, st)) ??
                       cfg.Styles.Find(x => (x.Name == st.Name || x.Name == Imported(st.Name)) && SameLayers(x, st));
            if (have != null)
            {
                styleFor[sharedId] = have.Id;
                stylesKept++;
                continue;
            }

            // Your style by that Id differs: it stays yours, and theirs comes
            // in beside it for the new rules.
            if (cfg.Styles.Exists(x => x.Id == sharedId))
            {
                st.Id = Guid.NewGuid();
                st.Name = Imported(st.Name);
            }

            cfg.Styles.Add(st);
            styleFor[sharedId] = st.Id;
            stylesAdded++;
        }

        foreach (var r in setup.Rules)
        {
            var mine = cfg.Rules.Find(x => x.Id == r.Id) ??
                       cfg.Rules.Find(x => string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase) &&
                                           string.Equals(x.BoneA, r.BoneA, StringComparison.Ordinal));
            if (mine != null)
            {
                rulesMerged++;
                foreach (var (race, offset) in r.Overrides)
                    if (mine.Overrides.TryAdd(race, offset)) overrides++;
                if (mine.Part == RulePart.Any) mine.Part = r.Part;
                if (mine.OnlyIf == GenitalFilter.Any) mine.OnlyIf = r.OnlyIf;
                if (mine.BodyType == GenderFilter.Any) mine.BodyType = r.BodyType;
                if (mine.MinSkinPercent == 0) mine.MinSkinPercent = Math.Clamp(r.MinSkinPercent, 0, 100);
                continue;
            }

            r.Players.Clear();
            if (r.Effects.Count == 0)
                r.StyleId = styleFor.TryGetValue(r.StyleId, out var to) ? to : Guid.Empty;
            cfg.Rules.Add(r);
            rulesAdded++;
        }

        return new Result(rulesAdded, rulesMerged, overrides, stylesAdded, stylesKept);
    }

    private static string Imported(string name) => StyleShare.Clip($"{name} (imported)", 64);

    private static bool SameLayers(CensorStyle a, CensorStyle b)
        => JsonConvert.SerializeObject(a.Effects) == JsonConvert.SerializeObject(b.Effects);

    internal static CensorRule Sanitise(CensorRule r)
    {
        StyleShare.SanitiseFields(r, new CensorRule());
        if (r.Id == Guid.Empty) r.Id = Guid.NewGuid();

        r.Name = StyleShare.Clip(r.Name, 64);
        r.BoneA = StyleShare.Clip(r.BoneA, 64);
        r.BoneB = StyleShare.Clip(r.BoneB, 64);
        r.StickerPath = string.Empty;
        r.Players.Clear();
        r.Radius = Math.Clamp(r.Radius, 0.005f, 2f);

        var overrides = new Dictionary<string, System.Numerics.Vector3>();
        foreach (var (k, v) in r.Overrides)
            if (overrides.Count < MaxOverrides && k is { Length: <= 16 } && StyleShare.Finite(v)) overrides[k] = v;
        r.Overrides = overrides;

        if (r.Anchor is { } a)
        {
            StyleShare.SanitiseFields(a, new SurfaceAnchor());
            a.Shader = StyleShare.Clip(a.Shader, 64);
        }

        var effects = new List<CensorEffect>();
        foreach (var e in r.Effects)
            if (e != null && effects.Count < StyleShare.MaxLayers) effects.Add(StyleShare.Sanitise(e));
        r.Effects = effects;
        return r;
    }

    internal static CensorStyle Sanitise(CensorStyle st)
    {
        if (st.Id == Guid.Empty) st.Id = Guid.NewGuid();
        st.Name = StyleShare.Clip(string.IsNullOrWhiteSpace(st.Name) ? "Imported style" : st.Name.Trim(), 64);

        var effects = new List<CensorEffect>();
        foreach (var e in st.Effects ?? new List<CensorEffect>())
            if (e != null && effects.Count < StyleShare.MaxLayers) effects.Add(StyleShare.Sanitise(e));
        st.Effects = effects;
        return st;
    }

    /// A deep copy, through the same JSON the config is saved as.
    internal static T Copy<T>(T o) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(o, StyleShare.Settings),
                                                                         StyleShare.Settings)!;
}
