using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;

namespace BoneCensor;

public sealed class Plugin : IDalamudPlugin
{
    private readonly Configuration cfg;
    private readonly Occlusion occlusion;
    private readonly MeshCover meshCover;
    private readonly EffectPainter painter;
    private readonly CensorRenderer renderer;
    private readonly WindowSystem windows = new("BoneCensor");
    private readonly ConfigWindow window;

    public Plugin(IDalamudPluginInterface pi)
    {
        pi.Create<Svc>();

        cfg = pi.GetPluginConfig() as Configuration ?? Configuration.Default();
        if (cfg.Migrate()) cfg.Save();

        occlusion = new Occlusion(cfg);
        meshCover = new MeshCover(cfg);
        painter   = new EffectPainter();
        renderer  = new CensorRenderer(cfg, occlusion, meshCover, painter);

        window = new ConfigWindow(cfg, occlusion, meshCover, painter);
        windows.AddWindow(window);

        Svc.Pi.UiBuilder.Draw += OnDraw;
        Svc.Pi.UiBuilder.OpenConfigUi += OpenUi;
        Svc.Pi.UiBuilder.OpenMainUi   += OpenUi;
        Svc.ClientState.TerritoryChanged += OnTerritoryChanged;
        Svc.ClientState.Logout += OnLogout;

        Svc.Commands.AddHandler("/censor", new CommandInfo(OnCommand)
        {
            HelpMessage = "/censor - open settings. /censor toggle - enable or disable. " +
                          "/censor recal - recalibrate the camera matrix.",
        });
    }

    private void OpenUi() => window.IsOpen = true;

    // Dalamud API 15: TerritoryChanged is Action<uint>, not Action<ushort>.
    private void OnTerritoryChanged(uint _)
    {
        occlusion.ForgetAll();
        meshCover.ForgetAll();
        CameraInfo.Recalibrate();
    }

    // API 15: Logout carries (int type, int code). Drop the args on older API.
    private void OnLogout(int type, int code)
    {
        occlusion.ForgetAll();
        meshCover.ForgetAll();
        CameraInfo.Recalibrate();
    }

    private void OnDraw()
    {
        painter.BeginFrame();

        try
        {
            renderer.Draw();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "BoneCensor draw failed");
        }

        windows.Draw();
    }

    private void OnCommand(string _, string args)
    {
        var a = args.Trim();

        if (a.Equals("toggle", StringComparison.OrdinalIgnoreCase))
        {
            cfg.Enabled = !cfg.Enabled;
            cfg.Save();
            return;
        }

        if (a.Equals("recal", StringComparison.OrdinalIgnoreCase))
        {
            CameraInfo.Recalibrate();
            Svc.Log.Information("BoneCensor: camera recalibration queued.");
            return;
        }

        window.IsOpen = !window.IsOpen;
    }

    public void Dispose()
    {
        Svc.Commands.RemoveHandler("/censor");
        Svc.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Svc.ClientState.Logout -= OnLogout;
        Svc.Pi.UiBuilder.Draw -= OnDraw;
        Svc.Pi.UiBuilder.OpenConfigUi -= OpenUi;
        Svc.Pi.UiBuilder.OpenMainUi   -= OpenUi;
        windows.RemoveAllWindows();
        painter.Dispose();
        cfg.Save();
    }
}
