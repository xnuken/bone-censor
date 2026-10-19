using System;
using System.Collections.Generic;

namespace BoneCensor;

/// A saved copy of the parts of the settings control codes cover: who is
/// censored, the regions and the looks. Players switch between their own,
/// and a controller can send one instead of their own settings.
[Serializable]
public class Profile
{
    public Guid Id = Guid.NewGuid();
    public string Name = "Profile";

    public WhoSettings Who = new();
    public List<CensorRule> Rules = new();
    public List<CensorStyle> Styles = new();
    public List<CensorEffect> DefaultEffects = new();
}

internal static class Profiles
{
    public const int MaxProfiles = 32;

    /// The current settings as a new profile.
    public static Profile Capture(Configuration cfg, string name)
    {
        var p = new Profile { Name = StyleShare.Clip(name.Trim().Length > 0 ? name.Trim() : "Profile", 64) };
        Store(p, cfg);
        return p;
    }

    /// Overwrites `p` with the current settings, keeping its Id and name.
    public static void Store(Profile p, Configuration cfg)
    {
        p.Who = WhoSettings.From(cfg);
        p.Rules = cfg.Rules.ConvertAll(SetupShare.Copy);
        p.Styles = cfg.Styles.ConvertAll(SetupShare.Copy);
        p.DefaultEffects = cfg.DefaultEffects.ConvertAll(e => e.Clone());
    }

    /// Switches `cfg` to `p` for the parts in `areas`, which leaves out
    /// those a controller owns. With both regions and looks, the rules,
    /// styles and default become exactly the profile's. With only one, the
    /// other keeps what it has: rules keep their current look, or looks
    /// change on the rules there are.
    public static void Restore(Configuration cfg, Profile p, ControlAreas areas)
    {
        if ((areas & ControlAreas.Who) != 0) p.Who.ApplyTo(cfg);

        var regions = (areas & ControlAreas.Regions) != 0;
        var looks = (areas & ControlAreas.Looks) != 0;

        if (looks)
        {
            cfg.Styles = p.Styles.ConvertAll(SetupShare.Copy);
            cfg.DefaultEffects = p.DefaultEffects.ConvertAll(e => e.Clone());
        }

        if (regions)
        {
            var before = cfg.Rules;
            cfg.Rules = p.Rules.ConvertAll(SetupShare.Copy);
            if (!looks)
                foreach (var r in cfg.Rules)
                    if (before.Find(x => x.Id == r.Id) is { } was)
                        (r.Shape, r.Effects, r.StyleId) = (was.Shape, was.Effects, was.StyleId);
        }
        else if (looks)
        {
            foreach (var r in cfg.Rules)
                if (p.Rules.Find(x => x.Id == r.Id) is { } from)
                    (r.Shape, r.Effects, r.StyleId) = (from.Shape, from.Effects.ConvertAll(e => e.Clone()), from.StyleId);
        }
    }

    /// A copy of `cfg` with `p` in place of its own who, regions and looks:
    /// what the settings window edits while editing a profile, and what codes
    /// sent from a profile are made from.
    public static Configuration AsConfig(Configuration cfg, Profile p)
    {
        var copy = SetupShare.Copy(cfg);
        copy.Profiles.Clear();
        Restore(copy, p, ControlAreas.All);
        return copy;
    }

    public static Profile? Find(Configuration cfg, Guid id) => id == Guid.Empty ? null : cfg.Profiles.Find(p => p.Id == id);

    /// What codes are made from: the profile chosen to send, else the
    /// settings themselves.
    public static Configuration CodeSource(Configuration cfg)
        => Find(cfg, cfg.Control.SendProfile) is { } p ? AsConfig(cfg, p) : cfg;

    /// The parts switching profile may change: all but those a controller owns.
    public static ControlAreas Switchable(Configuration cfg)
    {
        var areas = ControlAreas.All;
        foreach (var a in new[] { ControlAreas.Who, ControlAreas.Regions, ControlAreas.Looks })
            if (ControlCodes.Locked(cfg, a)) areas &= ~a;
        return areas;
    }
}
