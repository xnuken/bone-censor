using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Plugin;
using Newtonsoft.Json;

namespace BoneCensor.UiPreview;

internal static unsafe class Preview
{
    private static readonly ushort[] TextRanges = { 0x20, 0x7E, 0xA0, 0xFF, 0x2000, 0x206F, 0x2190, 0x21FF, 0x2500, 0x25FF, 0x2600, 0x26FF, 0x2700, 0x27BF, 0 };
    private static readonly ushort[] BlockRanges = { 0x2500, 0x259F, 0 };

    public static int Run(Options o)
    {
        var temp = Path.Combine(Path.GetTempPath(), "bonecensor-ui-preview");
        Directory.CreateDirectory(temp);
        FakeServices(temp);
        Svc.Log.Open(temp);
        StickerPaths.Root = temp;

        var cfg = LoadConfig(o.Config);
        cfg.Reveal = RevealMode.Off;   // its animation would be caught part way
        cfg.ShowAdvanced = o.Advanced;

        ImGui.CreateContext();
        var io = ImGui.GetIO();
        io.Handle->IniFilename = null;
        io.Handle->LogFilename = null;
        var size = o.Size.Split('x').Select(float.Parse).ToArray();
        var windowSize = new Vector2(size[0], size[1]) * o.Scale;
        // Room for a page drawn at its full length (see Page).
        io.DisplaySize = new Vector2(windowSize.X, MathF.Max(windowSize.Y, TallPx * o.Scale)) + new Vector2(2);
        io.DeltaTime = 1f / 60f;
        io.MousePos = new Vector2(-100000);
        io.FontGlobalScale = o.Scale;
        var style = ImGui.GetStyle();
        style.ScaleAllSizes(o.Scale);
        style.WindowPadding = new Vector2(8);   // Dalamud leaves this one unscaled

        var themeFonts = BuildFonts(o, io);
        var textures = UploadAtlas(io);
        Console.WriteLine($"UI scale {ImGuiHelpers.GlobalScale}");

        var cost = new FrameCost();
        // Sample numbers, so the Debug tab's cost table is drawn, not "Measuring...".
        var stages = new double[FrameCost.StageNames.Length];
        for (var i = 0; i < stages.Length; i++) stages[i] = 0.05 / (i + 1);
        typeof(FrameCost).GetProperty(nameof(FrameCost.Last))!.SetValue(cost,
            new FrameCost.Second(60, 0.08, 0.13, 1, 2, 3, 4, 1, 120, 0, 0, 0.25, 0, stages));
        var occlusion = new Occlusion(cfg);
        var meshCover = new MeshCover(cfg);
        var autoFit = new AutoFit(cfg);
        var genitals = new Genitals();
        var painter = new EffectPainter(cost);
        var moodles = new MoodlesIpc(cfg);
        var moodleStats = new MoodleStats(cfg, cost, painter, null);
        var moodleWatch = new MoodleWatch(cfg, moodles, moodleStats);
        var renderer = new CensorRenderer(cfg, occlusion, meshCover, autoFit, genitals, moodles, moodleStats, painter, cost);
        var live = new LiveControl(cfg);
        var window = new ConfigWindow(cfg, occlusion, meshCover, autoFit, genitals, moodles, moodleWatch, moodleStats, painter,
                                      cost, renderer, live, themeFonts);
        window.OnOpen();

        Directory.CreateDirectory(o.Out);
        var failed = 0;
        // Draws one page and saves it. With o.Full, the window grows until
        // nothing in it (it, or a list or editor pane inside) has more to scroll.
        void Page(string tab, string? sub, bool save)
        {
            var file = Slug(tab) + (sub == null ? "" : "-" + Slug(sub)) + ".png";
            save &= o.Only.Length == 0 || file.Contains(o.Only, StringComparison.OrdinalIgnoreCase);
            ConfigWindow.PreviewSubTab = sub;
            window.ActiveTab = tab;
            var size = windowSize;
            try
            {
                for (var frame = 0; frame < 3; frame++) Frame(window, size);
                for (var grow = 0; o.Full && save && grow < 8; grow++)
                {
                    var more = MathF.Ceiling(MostToScroll());
                    if (more < 1 || size.Y + more > TallPx * o.Scale) break;
                    size.Y += more;
                    for (var frame = 0; frame < 3; frame++) Frame(window, size);
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"{file}: {ex}");
                return;
            }

            if (!save) return;
            var path = Path.Combine(o.Out, file);
            Raster.Save(ImGui.GetDrawData(), textures, (int)size.X + 2, (int)size.Y + 2, path);
            Console.WriteLine(path);
        }

        foreach (var tab in window.TabNames)
        {
            // Drawn once to learn its sub-tabs; then each of them, if it has any.
            ConfigWindow.PreviewSeen = new List<string>();
            Page(tab, null, save: false);
            var subs = ConfigWindow.PreviewSeen.ToList();
            if (subs.Count == 0) Page(tab, null, save: true);
            foreach (var sub in subs) Page(tab, sub, save: true);
            // Back to the first, so it's the one open next time, as in the game.
            if (subs.Count > 1) Page(tab, subs[0], save: false);
        }

        ConfigWindow.PreviewSeen = null;
        return failed == 0 ? 0 : 1;
    }

    /// How tall the window is drawn to measure a page, before scaling.
    private const float TallPx = 4000;

    /// The most any window drawn last frame could still scroll down.
    private static float MostToScroll()
    {
        var windows = ImGui.GetCurrentContext().Windows;
        var most = 0f;
        for (var i = 0; i < windows.Size; i++)
        {
            var w = windows[i];
            if (w.WasActive && !w.Hidden) most = MathF.Max(most, w.ScrollMax.Y);
        }
        return most;
    }

    private static void Frame(ConfigWindow window, Vector2 size)
    {
        ImGui.NewFrame();
        try
        {
            window.PreDraw();
            ImGui.SetNextWindowPos(new Vector2(1));
            ImGui.SetNextWindowSize(size);
            if (ImGui.Begin(window.WindowName, window.Flags)) window.Draw();
            ImGui.End();
            window.PostDraw();
        }
        finally
        {
            ImGui.Render();
        }
    }

    private static string Slug(string s) =>
        new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');

    // ---- settings ------------------------------------------------------

    private static Configuration LoadConfig(string file)
    {
        if (file.Length == 0 || !File.Exists(file))
        {
            if (file.Length > 0) Console.WriteLine($"No settings at {file}; showing the defaults.");
            return Configuration.Default();
        }

        var cfg = JsonConvert.DeserializeObject<Configuration>(File.ReadAllText(file),
            new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.Objects }) ?? Configuration.Default();
        cfg.Migrate();
        return cfg;
    }

    // ---- the game's services --------------------------------------------

    /// Every [PluginService] in Svc gets a stand-in that answers with nothing.
    private static void FakeServices(string dir)
    {
        ServiceFake.Folder = new DirectoryInfo(dir);
        // This thread stands in for the game's, where drawing happens.
        typeof(Dalamud.Utility.Util).Assembly.GetType("Dalamud.Utility.ThreadSafety")!
            .GetMethod("MarkMainThread", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, null);
        foreach (var p in typeof(Svc).GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (!p.PropertyType.IsInterface || p.SetMethod == null) continue;
            p.SetValue(null, DispatchProxy.Create(p.PropertyType, typeof(ServiceFake)));
        }
    }

    // ---- fonts ------------------------------------------------------------

    private static ushort* Pin(ushort[] ranges)
    {
        var p = (ushort*)NativeMemory.Alloc((nuint)(ranges.Length * sizeof(ushort)));
        for (var i = 0; i < ranges.Length; i++) p[i] = ranges[i];
        return p;
    }

    private static ImFontPtr AddFont(ImGuiIOPtr io, string face, float px, ushort[] ranges, float scale, bool merge = false)
    {
        var config = ImGui.ImFontConfig();
        config.OversampleH = 2;
        config.OversampleV = 1;
        config.MergeMode = merge;
        var font = io.Fonts.AddFontFromFileTTF(face, px * scale, config, Pin(ranges));
        if (!merge) font.Scale = 1 / scale;
        return font;
    }

    /// Dalamud's default font, then the theme's, as the plugin makes them.
    private static ThemeFonts BuildFonts(Options o, ImGuiIOPtr io)
    {
        var text = Path.Combine(o.FontDir, "NotoSansCJKjp-Medium.otf");
        if (!File.Exists(text)) throw new FileNotFoundException("Dalamud's font isn't there; pass --fonts", text);
        AddFont(io, text, 16, TextRanges, o.Scale);

        var fonts = new ThemeFonts(AppContext.BaseDirectory, new FontMaker(io, text, o.Scale));
        // The atlas is built once, before drawing: every text font now.
        foreach (var f in Enum.GetValues<TextFont>()) fonts.Body(f);
        return fonts;
    }

    /// Fonts made straight into the atlas, as AtlasFontMaker makes them in Dalamud's.
    private sealed class FontMaker(ImGuiIOPtr io, string dalamudFont, float scale) : IFontMaker
    {
        public float TextPx => 16;

        public event Action? TextChanged { add { } remove { } }

        public IFontHandle? Make(string face, float px, ushort[] ranges, string? blocks, bool fallback)
        {
            var font = AddFont(io, face, px, ranges, scale);
            if (blocks != null) AddFont(io, blocks, px, BlockRanges, scale, merge: true);
            if (fallback) AddFont(io, dalamudFont, px, TextRanges, scale, merge: true);
            return FontFake.Of(font);
        }
    }

    /// The atlas's pages as pictures the rasterizer reads, by texture id.
    private static Dictionary<ulong, Raster.Texture> UploadAtlas(ImGuiIOPtr io)
    {
        io.Fonts.Build();
        var textures = new Dictionary<ulong, Raster.Texture>();
        for (var i = 0; i < io.Fonts.Textures.Size; i++)
        {
            byte* pixels;
            int w, h, bpp;
            io.Fonts.GetTexDataAsRGBA32(i, &pixels, &w, &h, &bpp);
            var copy = new byte[w * h * 4];
            Marshal.Copy((IntPtr)pixels, copy, 0, copy.Length);
            var id = (ulong)(i + 1);
            io.Fonts.SetTexID(i, new ImTextureID(id));
            textures[id] = new Raster.Texture(w, h, copy);
        }
        return textures;
    }
}

/// A game service that knows nothing: no player, no target, nothing nearby.
public class ServiceFake : DispatchProxy
{
    internal static DirectoryInfo Folder = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method == null) return null;
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(DirectoryInfo)) return Folder;
        if (type == typeof(FileInfo)) return new FileInfo(Path.Combine(Folder.FullName, "BoneCensor.json"));
        if (type == typeof(string)) return "";
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 0);
        // What would need the game (a screen capture, a texture) fails, and the plugin falls back.
        var failure = new NotSupportedException($"{method.Name} needs the game");
        if (type == typeof(System.Threading.Tasks.Task)) return System.Threading.Tasks.Task.FromException(failure);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Threading.Tasks.Task<>))
            return typeof(System.Threading.Tasks.Task).GetMethod(nameof(System.Threading.Tasks.Task.FromException), 1, new[] { typeof(Exception) })!
                .MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, new object[] { failure });
        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            var item = type.GetGenericArguments()[0];
            var empty = Array.CreateInstance(item, 0);
            if (def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>) || def == typeof(IReadOnlyCollection<>))
                return empty;
            if (def == typeof(IEnumerator<>))
                return typeof(IEnumerable<>).MakeGenericType(item).GetMethod("GetEnumerator")!.Invoke(empty, null);
        }
        if (type == typeof(IEnumerator)) return Array.Empty<object>().GetEnumerator();
        return null;
    }
}

/// A font handle around a font built here: Push pushes it.
public class FontFake : DispatchProxy
{
    private ImFontPtr font;

    internal static IFontHandle Of(ImFontPtr font)
    {
        var handle = DispatchProxy.Create<IFontHandle, FontFake>();
        ((FontFake)(object)handle).font = font;
        return handle;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_Available": return true;
            case "Push":
                ImGui.PushFont(font);
                return new Popper();
            case "Pop":
                ImGui.PopFont();
                return null;
        }
        var type = method?.ReturnType;
        return type != null && type != typeof(void) && type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private sealed class Popper : IDisposable
    {
        public void Dispose() => ImGui.PopFont();
    }
}
