using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Dalamud.Bindings.ImGui;

namespace BoneCensor.UiPreview;

/// Draws every page of the settings window, with Dalamud's own ImGui, and
/// saves each as a PNG. The game's services are stand-ins that report
/// nothing (no player, no target, no objects), so pages show what they show
/// out of the game. The settings come from a copy of your real settings file,
/// never written back.
///
/// Arguments: --out DIR (where the pictures go), --config FILE (settings to
/// show; the defaults if left out), --dalamud DIR (Dalamud's files),
/// --scale N (UI scale, as in Dalamud's settings), --size WxH (window size
/// before scaling), --advanced (show advanced settings), --only NAME
/// (pages whose file name contains NAME), --fixed (cut pages off at the
/// window's height, as in the game, instead of showing all of each).
internal static class Program
{
    private static string dalamudDir = "";

    private static int Main(string[] args)
    {
        string Arg(string name, string fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        dalamudDir = Arg("--dalamud", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                                    "XIVLauncher", "addon", "Hooks", "dev"));
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var file = Path.Combine(dalamudDir, name.Name + ".dll");
            return File.Exists(file) ? ctx.LoadFromAssemblyPath(file) : null;
        };

        var options = new Options
        {
            Out = Arg("--out", "ui-preview"),
            Config = Arg("--config", ""),
            Scale = float.Parse(Arg("--scale", "1"), System.Globalization.CultureInfo.InvariantCulture),
            Size = Arg("--size", "860x720"),
            Advanced = args.Contains("--advanced"),
            Full = !args.Contains("--fixed"),
            Only = Arg("--only", ""),
            FontDir = Path.Combine(dalamudDir, "..", "..", "..", "dalamudAssets", "dev", "UIRes"),
        };
        var fontDir = Arg("--fonts", "");
        if (fontDir.Length > 0) options.FontDir = fontDir;
        return Run(options);
    }

    // Kept apart from Main so the plugin's types load after the resolver is in place.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(Options o) => Preview.Run(o);
}

internal sealed class Options
{
    public string Out = "";
    public string Config = "";
    public float Scale = 1;
    public string Size = "";
    public bool Advanced;
    public bool Full;
    public string Only = "";
    public string FontDir = "";
}
