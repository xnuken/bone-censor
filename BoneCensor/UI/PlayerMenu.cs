using System;
using Dalamud.Game.Gui.ContextMenu;

namespace BoneCensor;

/// An entry in the game's right-click menu on players (in the world, the
/// party list, chat, friends and so on) that puts them on or takes them off
/// the Who list. What it offers follows the filter:
///   Whitelist: censor them, or stop.
///   Blacklist: leave them uncensored, or censor them again.
///   Everyone / Everyone but me: leave them uncensored, which switches to a
///   blacklist of just them (and you, for Everyone but me).
/// Not offered while a controller owns who is censored.
internal sealed class PlayerMenu : IDisposable
{
    private readonly Configuration cfg;

    public PlayerMenu(Configuration cfg)
    {
        this.cfg = cfg;
        Svc.ContextMenu.OnMenuOpened += OnMenuOpened;
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
        if (args.MenuType != ContextMenuType.Default) return;
        if (args.Target is not MenuTargetDefault t) return;

        // Only players have a home world; NPC menus are left alone.
        var name = t.TargetName;
        if (string.IsNullOrEmpty(name) || t.TargetHomeWorld.RowId == 0) return;
        if (ControlCodes.Locked(cfg, ControlAreas.Who)) return;

        var listed = cfg.NameList.Contains(name);
        var label = cfg.Filter switch
        {
            TargetFilter.Whitelist => listed ? "Stop censoring" : "Censor",
            TargetFilter.Blacklist => listed ? "Censor again" : "Don't censor",
            _                      => "Don't censor",
        };

        args.AddMenuItem(new MenuItem
        {
            Name = label,
            PrefixChar = 'C',
            OnClicked = _ => Toggle(name),
        });
    }

    private void Toggle(string name)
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

    public void Dispose() => Svc.ContextMenu.OnMenuOpened -= OnMenuOpened;
}
