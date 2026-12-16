using System;
using System.Threading;
using System.Threading.Tasks;

namespace BoneCensor;

/// The work done off the draw thread: reading models and building covers.
/// Each job runs in a Tracy zone on its worker, and how many of each kind
/// started and what they allocated is counted, for Tracy's plots.
internal static class Jobs
{
    public enum Kind { ModelLoad, CoverBuild, AnchorResolve, GenitalsRead }

    private static readonly string[] Names = ["model load", "cover build", "anchor resolve", "genitals read"];
    private static readonly string[] CountPlots = Array.ConvertAll(Names, n => $"jobs: {n} (started)");
    private static readonly string[] AllocPlots = Array.ConvertAll(Names, n => $"jobs: {n} (MB allocated)");
    private static readonly nint[] Zones = Array.ConvertAll(Names, n => Tracy.Location($"job: {n}", 0x4A6A3A));

    private static readonly long[] started = new long[Names.Length];
    private static readonly long[] allocated = new long[Names.Length];

    public static Task<T> Run<T>(Kind kind, Func<T> work) => Task.Run(() =>
    {
        var k = (int)kind;
        Interlocked.Increment(ref started[k]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        using var zone = Tracy.Scope(Zones[k]);
        try
        {
            return work();
        }
        finally
        {
            Interlocked.Add(ref allocated[k], GC.GetAllocatedBytesForCurrentThread() - before);
        }
    });

    /// Running totals since the plugin loaded; on the draw thread, once a frame.
    public static void Plot()
    {
        for (var k = 0; k < Names.Length; k++)
        {
            Tracy.Plot(CountPlots[k], Interlocked.Read(ref started[k]));
            Tracy.Plot(AllocPlots[k], Interlocked.Read(ref allocated[k]) / (1024.0 * 1024.0));
        }
    }
}
