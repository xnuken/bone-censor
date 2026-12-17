using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace BoneCensor;

/// Works around kawaii/Moodles#116: every call that changes a character's
/// moodles sets WasTouchedByIPC on their status manager, and Moodles deletes
/// any manager with that flag when its character leaves the screen. For
/// other players that's meant (their moodles came from a sync); for you it
/// takes off every moodle applied to you at logout and on zone changes
/// (the moodles and presets you made, SavedStatuses/SavedPresets, are kept).
///
/// So around each of BoneCensor's own calls on you, this reads the flag on
/// your manager and puts it back as it was: BoneCensor's call leaves no
/// trace, and a flag another plugin set stays set. Once Moodles stops
/// setting it for you, there's nothing to put back and this does nothing.
///
/// It reaches into Moodles' own objects (Moodles.Moodles.P.Config
/// .StatusManagers[Name@World].WasTouchedByIPC), which no API promises: when
/// a Moodles update moves them, Problem says so and the flag is left alone.
internal sealed class MoodlesFlagFix
{
    private const string Flag = "WasTouchedByIPC";

    private readonly Func<IEnumerable<Assembly>> assemblies;
    private readonly Action<string> warn;

    /// Why the flag can't be reached, or empty when it could be last time.
    public string Problem { get; private set; } = string.Empty;

    /// The flag on your manager was put back at least once: Moodles set it.
    public bool Helped { get; private set; }

    /// In the game: Moodles' assembly, from every plugin's load context.
    public MoodlesFlagFix()
        : this(() => AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name == "Moodles"),
               m => Svc.Log.Warning(m)) { }

    /// For tests: where to look for Moodles' types, and where warnings go.
    internal MoodlesFlagFix(Func<IEnumerable<Assembly>> assemblies, Action<string> warn)
    {
        this.assemblies = assemblies;
        this.warn = warn;
    }

    /// Runs `call` (a call to Moodles that changes your moodles) and then
    /// puts your manager's flag back as it was before it. `key` is you as
    /// Moodles names you, "Name@World".
    public bool Around(string key, Func<bool> call)
    {
        var before = Managers(key);
        var was = new bool[before.Count];
        for (var i = 0; i < before.Count; i++) was[i] = Read(before[i]);

        var result = call();

        // A manager made by the call itself had no flag before it.
        foreach (var m in Managers(key))
        {
            var at = before.IndexOf(m);
            var old = at >= 0 && was[at];
            if (Read(m) && !old)
            {
                Write(m, false);
                Helped = true;
            }
        }

        return result;
    }

    /// Your status manager in each copy of Moodles loaded (an old one can
    /// linger after Moodles is reloaded); empty when none can be reached.
    private List<object> Managers(string key)
    {
        var found = new List<object>();
        string? problem = "Moodles' code wasn't found";
        try
        {
            foreach (var asm in assemblies())
            {
                var type = asm.GetType("Moodles.Moodles");
                if (type == null) continue;

                problem = "Moodles' settings weren't where this expects them";
                var plugin = type.GetField("P", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (plugin == null) continue;

                var config = Member(plugin, "Config");
                if (config == null || Member(config, "StatusManagers") is not IDictionary managers) continue;

                problem = null;
                if (!managers.Contains(key) || managers[key] is not { } manager) continue;
                if (manager.GetType().GetField(Flag, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) == null)
                {
                    problem = $"Moodles' {Flag} wasn't found";
                    continue;
                }

                found.Add(manager);
            }
        }
        catch (Exception ex)
        {
            problem = $"reaching Moodles' settings failed: {ex.GetBaseException().Message}";
        }

        if (problem != null && problem != Problem)
            warn($"[BoneCensor] Can't keep your applied moodles on logout: {problem}");
        Problem = problem ?? string.Empty;
        return found;
    }

    private static object? Member(object o, string name)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var t = o.GetType();
        return t.GetField(name, any)?.GetValue(o) ?? t.GetProperty(name, any)?.GetValue(o);
    }

    private static FieldInfo FlagOf(object manager)
        => manager.GetType().GetField(Flag, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static bool Read(object manager) => FlagOf(manager).GetValue(manager) is true;

    private static void Write(object manager, bool value) => FlagOf(manager).SetValue(manager, value);
}
