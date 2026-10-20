using System;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;

namespace BoneCensor;

/// The server info bar entry: shows whether censoring is on, toggles it on
/// left-click and opens the settings on right-click. The tooltip carries
/// the last second's cost.
internal sealed class StatusEntry : IDisposable
{
    private const string Title = "BoneCensor";

    private readonly Configuration cfg;
    private readonly CensorRenderer renderer;
    private readonly FrameCost cost;
    private readonly Action openSettings;

    private IDtrBarEntry? entry;
    private bool failed;
    private string text = string.Empty;
    private string tooltip = string.Empty;

    public StatusEntry(Configuration cfg, CensorRenderer renderer, FrameCost cost, Action openSettings)
    {
        this.cfg = cfg;
        this.renderer = renderer;
        this.cost = cost;
        this.openSettings = openSettings;
    }

    /// Once a frame. Only touches the entry when what it shows changes.
    public void Update()
    {
        if (!cfg.ShowInStatusBar || failed)
        {
            if (entry != null) entry.Shown = false;
            return;
        }

        if (entry == null)
        {
            try
            {
                entry = Svc.DtrBar.Get(Title);
                entry.OnClick = OnClick;
            }
            catch (Exception ex)
            {
                // Another entry already has the title; nothing to show then.
                Svc.Log.Warning(ex, "[BoneCensor] Can't add the server info bar entry");
                failed = true;
                return;
            }
        }

        entry.Shown = true;

        var paused = renderer.Paused;
        var now = !cfg.Enabled ? "Censor: off" : paused.Length > 0 ? "Censor: paused" : "Censor: on";
        if (now != text)
        {
            text = now;
            entry.Text = new SeStringBuilder().AddText(now).Build();
        }

        var tip = Tooltip(paused);
        if (tip != tooltip)
        {
            tooltip = tip;
            entry.Tooltip = new SeStringBuilder().AddText(tip).Build();
        }
    }

    private string Tooltip(string paused)
    {
        var tip = cfg.Enabled
            ? "Left-click: turn censoring off\nRight-click: settings"
            : "Left-click: turn censoring on\nRight-click: settings";

        if (cfg.Enabled && paused.Length > 0) return $"Paused: {paused}\n{tip}";

        var s = cost.Last;
        if (!cfg.Enabled || s.Frames == 0) return tip;
        return $"{s.Regions:0} regions on {s.Characters:0} characters, {s.AvgMs:0.00} ms a frame\n{tip}";
    }

    private void OnClick(DtrInteractionEvent ev)
    {
        if (ev.ClickType == MouseClickType.Right)
        {
            openSettings();
            return;
        }

        cfg.Enabled = !cfg.Enabled;
        cfg.Save();
    }

    public void Dispose()
    {
        entry?.Remove();
        entry = null;
    }
}
