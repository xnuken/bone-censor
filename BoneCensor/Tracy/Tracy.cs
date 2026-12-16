using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace BoneCensor;

/// Zones, frame marks and plots for the Tracy profiler
/// (https://github.com/wolfpld/tracy), through TracyClient.dll's C API.
///
/// Only Debug builds ship the DLL (Tracy/build-client.sh makes it); without
/// it every call here is one branch and nothing else. With it, the client
/// starts with the plugin and listens on localhost; connect the profiler
/// (version 0.15) to 127.0.0.1. It collects only while one is connected.
///
/// Zones must nest and end on the thread that began them.
///
/// The client is started once per game and never shut down or unloaded:
/// it's process-wide, and outlives plugin reloads. Tracy's shutdown only
/// resets the calling thread's state, and the plugin unloads on another
/// thread than it draws on, so a restart left the draw thread writing to
/// the freed session and crashed the game (2026-12-16).
internal static unsafe class Tracy
{
    /// Must match TracyCZoneCtx in a client built with TRACY_ON_DEMAND.
    [StructLayout(LayoutKind.Sequential)]
    public struct Zone
    {
        public uint Id;
        public int Active;
        public ulong ConnectionId;
    }

    /// Ends the zone when disposed: using var _ = Tracy.Scope(loc);
    public readonly ref struct ZoneScope(Zone zone)
    {
        public void Dispose() => End(zone);
    }

    private const string DllName = "TracyClient.dll";

    /// TracyMessageSeverityInfo.
    private const sbyte SeverityInfo = 2;

    private static nint lib;
    private static delegate* unmanaged<void> startup;
    private static delegate* unmanaged<int> started;
    private static delegate* unmanaged<nint, int, Zone> zoneBegin;
    private static delegate* unmanaged<Zone, void> zoneEnd;
    private static delegate* unmanaged<Zone, byte*, nuint, void> zoneText;
    private static delegate* unmanaged<Zone, ulong, void> zoneValue;
    private static delegate* unmanaged<nint, void> frameMark;
    private static delegate* unmanaged<nint, double, void> plot;
    private static delegate* unmanaged<sbyte, int, int, nint, void> logStringL;
    private static delegate* unmanaged<int> connected;

    // Source locations and plot names: Tracy reads them by pointer whenever
    // the profiler asks, even after this plugin instance is gone, so they
    // are never freed. A few KB per plugin load.
    private static readonly Dictionary<string, nint> locations = new();
    private static readonly Dictionary<string, nint> names = new();

    /// The client is loaded and running.
    public static bool Running { get; private set; }

    /// A profiler is connected and collecting.
    public static bool Connected => Running && connected() != 0;

    /// Loads TracyClient.dll from the plugin's folder, if it's there, and
    /// starts it unless an earlier load of the plugin already did.
    public static void Start(string pluginDir)
    {
        var path = Path.Combine(pluginDir, DllName);
        if (Running || !File.Exists(path)) return;

        try
        {
            lib = NativeLibrary.Load(path);
            startup   = (delegate* unmanaged<void>)NativeLibrary.GetExport(lib, "___tracy_startup_profiler");
            started   = (delegate* unmanaged<int>)NativeLibrary.GetExport(lib, "___tracy_profiler_started");
            zoneBegin = (delegate* unmanaged<nint, int, Zone>)NativeLibrary.GetExport(lib, "___tracy_emit_zone_begin");
            zoneEnd   = (delegate* unmanaged<Zone, void>)NativeLibrary.GetExport(lib, "___tracy_emit_zone_end");
            zoneText  = (delegate* unmanaged<Zone, byte*, nuint, void>)NativeLibrary.GetExport(lib, "___tracy_emit_zone_text");
            zoneValue = (delegate* unmanaged<Zone, ulong, void>)NativeLibrary.GetExport(lib, "___tracy_emit_zone_value");
            frameMark = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport(lib, "___tracy_emit_frame_mark");
            plot      = (delegate* unmanaged<nint, double, void>)NativeLibrary.GetExport(lib, "___tracy_emit_plot");
            logStringL = (delegate* unmanaged<sbyte, int, int, nint, void>)NativeLibrary.GetExport(lib, "___tracy_emit_logStringL");
            connected = (delegate* unmanaged<int>)NativeLibrary.GetExport(lib, "___tracy_connected");

            var already = started() != 0;
            if (!already) startup();
            Running = true;
            Svc.Log.Info($"Tracy client {(already ? "already running" : "started")} from {path}; " +
                         "connect the profiler to 127.0.0.1");
        }
        catch (Exception ex)
        {
            // Not started, so nothing of it runs: safe to unload.
            Svc.Log.Error(ex, "Tracy client failed to load");
            if (lib != 0) NativeLibrary.Free(lib);
            lib = 0;
        }
    }

    /// Stops this plugin instance sending anything, on unload. The client
    /// keeps running for the next load (see the class comment).
    public static void Stop() => Running = false;

    /// The source location for zones called `name`, made once and reused.
    /// `color` is 0xRRGGBB, 0 for Tracy's default.
    public static nint Location(string name, uint color = 0, string function = "", string file = "", uint line = 0)
    {
        lock (locations) return MakeLocation(name, color, function, file, line);
    }

    private static nint MakeLocation(string name, uint color, string function, string file, uint line)
    {
        if (locations.TryGetValue(name, out var loc)) return loc;

        // struct ___tracy_source_location_data { name, function, file, line, color }
        loc = Marshal.AllocHGlobal(3 * sizeof(nint) + 2 * sizeof(uint));
        var p = (nint*)loc;
        p[0] = Name(name);
        p[1] = Name(function.Length > 0 ? function : name);
        p[2] = Name(file);
        var tail = (uint*)(p + 3);
        tail[0] = line;
        tail[1] = color;
        locations[name] = loc;
        return loc;
    }

    public static Zone Begin(nint location) => Running ? zoneBegin(location, 1) : default;

    public static void End(Zone zone)
    {
        if (Running) zoneEnd(zone);
    }

    public static ZoneScope Scope(nint location) => new(Begin(location));

    /// Text shown on the zone, such as which character it was for.
    public static void Text(Zone zone, string text)
    {
        if (!Running || zone.Active == 0) return;
        var max = Encoding.UTF8.GetMaxByteCount(text.Length);
        var buf = max <= 256 ? stackalloc byte[max] : new byte[max];
        var n = Encoding.UTF8.GetBytes(text, buf);
        fixed (byte* b = buf) zoneText(zone, b, (nuint)n);
    }

    public static void Value(Zone zone, ulong value)
    {
        if (Running && zone.Active != 0) zoneValue(zone, value);
    }

    /// Ends a frame: the profiler draws its frame timeline from these.
    public static void FrameMark()
    {
        if (Running) frameMark(0);
    }

    public static void Plot(string name, double value)
    {
        if (Running) plot(Name(name), value);
    }

    /// A message on the timeline. `text` must be a literal or otherwise
    /// a fixed set: each distinct one is kept until the client stops.
    public static void Message(string text)
    {
        if (Running) logStringL(SeverityInfo, 0, 0, Name(text));
    }

    /// A NUL-terminated UTF-8 copy of `s`, made once and kept. Any thread.
    private static nint Name(string s)
    {
        lock (names) return MakeName(s);
    }

    private static nint MakeName(string s)
    {
        if (names.TryGetValue(s, out var p)) return p;
        var len = Encoding.UTF8.GetByteCount(s);
        p = Marshal.AllocHGlobal(len + 1);
        var span = new Span<byte>((void*)p, len + 1);
        Encoding.UTF8.GetBytes(s, span);
        span[len] = 0;
        names[s] = p;
        return p;
    }
}
