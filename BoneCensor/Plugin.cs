using System;
using System.IO;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;

namespace BoneCensor;

public sealed class Plugin : IDalamudPlugin
{
    private readonly Configuration cfg;
    private readonly Occlusion occlusion;
    private readonly MeshCover meshCover;
    private readonly AutoFit autoFit;
    private readonly Genitals genitals;
    private readonly FrameCost cost = new();
    private readonly EffectPainter painter;
    private readonly CensorRenderer renderer;
    private readonly StatusEntry status;
    private readonly WindowSystem windows = new("BoneCensor");
    private readonly ConfigWindow window;
    private readonly ThemeFonts? themeFonts;
    private readonly LiveControl live;
    private readonly PlayerMenu menu;
    private readonly MoodlesIpc moodles;
    private readonly MoodleWatch moodleWatch;
    private readonly MoodleStats moodleStats;

    public Plugin(IDalamudPluginInterface pi)
    {
        pi.Create<Svc>();
        Svc.Log.Open(pi.ConfigDirectory.FullName);
        Tracy.Start(pi.AssemblyLocation.Directory!.FullName);
        StickerPaths.Root = pi.ConfigDirectory.FullName;

        cfg = pi.GetPluginConfig() as Configuration ?? Configuration.Default();
        if (cfg.Version < Configuration.CurrentVersion) BackUpConfig(pi, cfg.Version);
        if (cfg.Migrate()) cfg.Save();

        occlusion = new Occlusion(cfg);
        meshCover = new MeshCover(cfg);
        autoFit   = new AutoFit(cfg);
        genitals  = new Genitals();
        painter   = new EffectPainter(cost);
        moodles   = new MoodlesIpc(cfg);
        moodleStats = new MoodleStats(cfg, cost, painter, pi.ConfigDirectory.FullName);
        moodleWatch = new MoodleWatch(cfg, moodles, moodleStats);
        renderer  = new CensorRenderer(cfg, occlusion, meshCover, autoFit, genitals, moodles, moodleStats, painter, cost);

        live      = new LiveControl(cfg);

        themeFonts = MakeFonts(pi);
        window = new ConfigWindow(cfg, occlusion, meshCover, autoFit, genitals, moodles, moodleWatch, moodleStats, painter,
                                  cost, renderer, live, themeFonts);
        windows.AddWindow(window);
        windows.AddWindow(window.Picker);

        // Until its notice about how it's made has been read, the settings
        // window opens by itself, with the notice over it.
        if (!cfg.SeenAiNotice) window.IsOpen = true;
        status = new StatusEntry(cfg, renderer, cost, OpenUi);
        menu   = new PlayerMenu(cfg, OpenUi);

        Svc.Pi.UiBuilder.Draw += OnDraw;
        Svc.Pi.UiBuilder.OpenConfigUi += OpenUi;
        Svc.Pi.UiBuilder.OpenMainUi   += OpenUi;
        Svc.ClientState.TerritoryChanged += OnTerritoryChanged;
        Svc.ClientState.Logout += OnLogout;

        Svc.Commands.AddHandler("/censor", new CommandInfo(OnCommand)
        {
            HelpMessage = "/censor - open settings. /censor toggle - enable or disable. " +
                          "/censor recal - recalibrate the camera matrix. " +
                          "/censor release - end control by someone else and unlock everything.",
        });
    }

    /// The window's decorative typefaces; without them the default font is
    /// used, so a failure here never stops the plugin loading.
    private static ThemeFonts? MakeFonts(IDalamudPluginInterface pi)
    {
        try
        {
            return new ThemeFonts(pi.AssemblyLocation.Directory!.FullName, new AtlasFontMaker(pi.UiBuilder));
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[BoneCensor] Couldn't set up the window's fonts; using the default.");
            return null;
        }
    }

    /// Keeps the settings file as it was before Migrate rewrites it, once
    /// per old version, so a bad update can be undone by hand. Updating goes
    /// ahead even if this fails.
    private static void BackUpConfig(IDalamudPluginInterface pi, int version)
    {
        try
        {
            var file = pi.ConfigFile;
            if (!file.Exists) return;

            pi.ConfigDirectory.Create();
            var backup = Path.Combine(pi.ConfigDirectory.FullName, $"settings-v{version}.backup.json");
            if (File.Exists(backup)) return;

            file.CopyTo(backup);
            Svc.Log.Information($"[BoneCensor] Backed up version {version} settings to {backup} before updating them");
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[BoneCensor] Couldn't back up the settings before updating them");
        }
    }

    private void OpenUi() => window.IsOpen = true;

    // Dalamud API 15: TerritoryChanged is Action<uint>, not Action<ushort>.
    private void OnTerritoryChanged(uint _)
    {
        occlusion.ForgetAll();
        meshCover.ForgetAll();
        autoFit.ForgetAll();
        genitals.ForgetAll();
        CameraInfo.Recalibrate();
    }

    // API 15: Logout carries (int type, int code). Drop the args on older API.
    private void OnLogout(int type, int code)
    {
        moodleStats.NewSession();
        occlusion.ForgetAll();
        meshCover.ForgetAll();
        autoFit.ForgetAll();
        genitals.ForgetAll();
        CameraInfo.Recalibrate();
    }

    private void OnDraw()
    {
        // Under the game's UI, the censor is drawn from UnderUi's hook, right
        // after the game records the world (same thread, this frame's camera
        // and skeletons); here only while it's an overlay.
        var under = cfg.DrawUnderGameUi || painter.HasUnder ? painter.Under : null;
        if (under != null) under.Record ??= DrawCensor;

        if (under?.Want(cfg.DrawUnderGameUi, cfg.UnderNameplates) != true) DrawCensor();

        status.Update();
        try
        {
            live.Update();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "BoneCensor live control failed");
        }

        // What's on you first, so it can still be taken off in the frame
        // the integration is turned off.
        try
        {
            moodleWatch.Update();
            moodles.Update();
            moodleStats.Update();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "BoneCensor Moodles update failed");
        }

        windows.Draw();
    }

    /// Everything censored this frame, once a frame.
    private void DrawCensor()
    {
        Projection.BeginFrame();
        painter.BeginFrame();
        cost.Begin();
        try
        {
            renderer.Draw();
            if (moodleStats.Active) moodleStats.FrameDone();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "BoneCensor draw failed");
        }

        cost.End();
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

        // Always works, without the controller: see ControlCodes.Release.
        if (a.Equals("release", StringComparison.OrdinalIgnoreCase))
        {
            var was = ControlCodes.Paired(cfg);
            ControlCodes.Release(cfg);
            cfg.Save();
            Svc.Chat.Print(was ? "BoneCensor: released from control. Everything is yours again."
                               : "BoneCensor: nobody is controlling your settings.");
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
        // Last, so whatever the rest logs while stopping still gets written.
        using var closeLog = new LogCloser();
        Svc.Commands.RemoveHandler("/censor");
        Svc.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Svc.ClientState.Logout -= OnLogout;
        Svc.Pi.UiBuilder.Draw -= OnDraw;
        Svc.Pi.UiBuilder.OpenConfigUi -= OpenUi;
        Svc.Pi.UiBuilder.OpenMainUi   -= OpenUi;
        windows.RemoveAllWindows();
        themeFonts?.Dispose();
        status.Dispose();
        menu.Dispose();
        live.Dispose();
        moodleWatch.Dispose();
        moodles.Dispose();
        moodleStats.Save();
        painter.Dispose();
        cfg.Save();
        Tracy.Stop();
    }

    private readonly struct LogCloser : IDisposable
    {
        public void Dispose() => Svc.Log.Close();
    }
}
