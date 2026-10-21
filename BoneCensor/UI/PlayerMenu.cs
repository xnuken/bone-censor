using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Gui.ContextMenu;

namespace BoneCensor;

/// A BoneCensor submenu in the game's right-click menu on players (in the
/// world, the party list, chat, friends and so on). It holds:
///   - whether they're on the Who list, worded to suit the filter. From
///     Everyone / Everyone but me, leaving them uncensored switches to a
///     blacklist of just them (and you, for Everyone but me). Not offered
///     while a controller owns who is censored.
///   - their player overrides: every region, or one at a time, on or off
///     for just them. Overrides always stay yours, so these are never locked.
///   - a way into the settings.
internal sealed class PlayerMenu : IDisposable
{
    private readonly Configuration cfg;
    private readonly Action openSettings;

    public PlayerMenu(Configuration cfg, Action openSettings)
    {
        this.cfg = cfg;
        this.openSettings = openSettings;
        Svc.ContextMenu.OnMenuOpened += OnMenuOpened;
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
        if (args.MenuType != ContextMenuType.Default) return;
        if (args.Target is not MenuTargetDefault t) return;

        // Only players have a home world; NPC menus are left alone.
        var name = t.TargetName;
        var world = t.TargetHomeWorld.ValueNullable?.Name.ExtractText();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(world)) return;

        // Read now: the object may be gone by the time an item is clicked.
        var traits = t.TargetObject is ICharacter chr ? CharacterTraits.Read(chr) : default;
        var target = new Target(name, $"{name}@{world}", traits);

        args.AddMenuItem(new MenuItem
        {
            Name = "BoneCensor",
            PrefixChar = 'C',
            IsSubmenu = true,
            OnClicked = a => a.OpenSubmenu(Items(target)),
        });
    }

    private readonly record struct Target(string Name, string Key, CharacterTraits Traits);

    /// Built when the submenu opens, so every label shows the state as it is then.
    private List<MenuItem> Items(Target t)
    {
        var items = new List<MenuItem>();

        if (!ControlCodes.Locked(cfg, ControlAreas.Who))
        {
            var listed = cfg.NameList.Contains(t.Name);
            items.Add(new MenuItem
            {
                Name = cfg.Filter switch
                {
                    TargetFilter.Whitelist => listed ? "Stop censoring" : "Censor",
                    TargetFilter.Blacklist => listed ? "Censor again" : "Don't censor",
                    _                      => "Don't censor",
                },
                OnClicked = _ => ToggleListed(t.Name),
            });
        }

        var rules = cfg.Rules.Where(r => r.Enabled).ToList();
        if (rules.Count > 0)
        {
            var anyOn = rules.Any(r => IsOn(r, t.Key));
            items.Add(new MenuItem
            {
                Name = anyOn ? "All regions off for them" : "All regions back on for them",
                OnClicked = _ => SetAll(rules, t, !anyOn),
            });

            foreach (var rule in rules)
            {
                var on = IsOn(rule, t.Key);
                items.Add(new MenuItem
                {
                    Name = $"{rule.Name}: {(on ? "on" : "off")}",
                    OnClicked = _ => SetRule(rule, t, !on),
                });
            }
        }

        items.Add(new MenuItem { Name = "Open settings", OnClicked = _ => openSettings() });
        return items;
    }

    // ---- the Who list ----

    private void ToggleListed(string name)
    {
        if (ControlCodes.Locked(cfg, ControlAreas.Who)) return;

        if (cfg.Filter is TargetFilter.Everyone or TargetFilter.EveryoneButMe)
        {
            // The list wasn't in use under these filters; say what it held
            // before it's replaced, so nothing goes without notice.
            if (cfg.NameList.Count > 0)
                Svc.Chat.Print($"BoneCensor: replaced the unused name list ({string.Join(", ", cfg.NameList)}).");

            var me = Svc.Objects.LocalPlayer?.Name.TextValue;
            cfg.NameList.Clear();
            cfg.NameList.Add(name);
            if (cfg.Filter == TargetFilter.EveryoneButMe && !string.IsNullOrEmpty(me) && me != name)
                cfg.NameList.Add(me);

            cfg.Filter = TargetFilter.Blacklist;
            Svc.Chat.Print($"BoneCensor: {name} won't be censored. Who to censor is now a blacklist.");
        }
        else if (cfg.NameList.Remove(name))
        {
            Svc.Chat.Print(cfg.Filter == TargetFilter.Whitelist
                ? $"BoneCensor: {name} won't be censored any more."
                : $"BoneCensor: {name} will be censored again.");
        }
        else
        {
            cfg.NameList.Add(name);
            Svc.Chat.Print(cfg.Filter == TargetFilter.Whitelist
                ? $"BoneCensor: {name} will be censored."
                : $"BoneCensor: {name} won't be censored.");
        }

        cfg.Save();
    }

    // ---- player overrides ----

    private static bool IsOn(CensorRule rule, string key)
        => !rule.Players.TryGetValue(key, out var po) || po.Enabled;

    private void SetAll(List<CensorRule> rules, Target t, bool on)
    {
        foreach (var rule in rules) Set(rule, t, on);
        cfg.Save();
        Svc.Chat.Print(on ? $"BoneCensor: every region is back on for {t.Key}."
                          : $"BoneCensor: every region is off for {t.Key}.");
    }

    private void SetRule(CensorRule rule, Target t, bool on)
    {
        Set(rule, t, on);
        cfg.Save();
        Svc.Chat.Print($"BoneCensor: {rule.Name} is {(on ? "on" : "off")} for {t.Key}.");
    }

    private static void Set(CensorRule rule, Target t, bool on)
    {
        if (rule.Players.TryGetValue(t.Key, out var po))
        {
            po.Enabled = on;

            // An override that only ever switched the region off would pin
            // them to the rule's placement as it was then; drop it instead.
            if (on && Untouched(rule, po)) rule.Players.Remove(t.Key);
            return;
        }

        if (on) return;

        // Start from what they get now, so it matches if it's turned back on.
        var now = RulePlacement.Resolve(rule, t.Traits, null);
        rule.Players[t.Key] = new PlayerOverride { Enabled = false, Space = now.Space, Offset = now.Offset, Radius = now.Radius };
    }

    private static bool Untouched(CensorRule rule, PlayerOverride po)
        => po.Space == rule.Space && po.Radius == rule.Radius &&
           (po.Offset == rule.Offset || rule.Overrides.ContainsValue(po.Offset));

    public void Dispose() => Svc.ContextMenu.OnMenuOpened -= OnMenuOpened;
}
