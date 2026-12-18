using System;
using System.Diagnostics;

namespace BoneCensor;

/// What censoring costs: counted while the renderer draws each frame, and
/// summed up over each second for the Debug tab, the top of the settings and the status bar. The
/// time is CPU time spent building the draw; the blur passes and pixel
/// quads are what the GPU then has to draw.
internal sealed class FrameCost
{
    public readonly record struct Second(
        int Frames, double AvgMs, double MaxMs, double Characters, double Regions, double Blobs,
        double Layers, double BlurPasses, double PixelQuads, double TextDraws, double CapCovers,
        double BudgetHitShare, double OffScreen, double[] StageMs);

    /// Where the renderer's CPU time goes, in the order it runs. Time not
    /// inside any stage (cap covers, fallbacks, loop overhead) is Other.
    public enum Stage
    {
        Setup, FindTargets, Skeleton, MeshActor, Placement, MeshCover, Occlusion, Project, Paint,
        Markers, Arms, PoseInFront, PoseSilhouette, Other,
    }

    public static readonly string[] StageNames =
    [
        "setup (caches and queued work)", "finding characters", "reading skeletons", "mesh lookup",
        "placing regions", "mesh cover / anchors", "occlusion", "projecting to screen", "painting effects",
        "debug markers", "in front: masks", "in front: posing", "posing silhouettes", "other",
    ];

    private const int StageCount = (int)Stage.Other + 1;

    // Tracy zones: the whole censor pass, and each stage inside it.
    private static readonly nint DrawZone = Tracy.Location("censor frame", 0x7A3B3B);
    private static readonly nint CharacterZone = Tracy.Location("character", 0x3B5A7A);
    private static readonly nint[] StageZones = MakeStageZones();

    private static nint[] MakeStageZones()
    {
        var zones = new nint[StageCount];
        for (var i = 0; i < StageCount; i++) zones[i] = Tracy.Location(StageNames[i]);
        return zones;
    }

    // ---- this frame, while the renderer draws ----
    public int Characters;
    public int Regions;
    public int Blobs;
    public int Layers;
    public int BlurPasses;
    public int PixelQuads;
    public int TextDraws;

    /// Characters skipped as wholly out of view.
    public int OffScreen;

    /// Full-body covers drawn because the region cap was reached.
    public int CapCovers;
    public bool BudgetHit;

    /// The last full second; Frames == 0 until one has passed.
    public Second Last { get; private set; }

    private long started;
    private long secondStarted = Stopwatch.GetTimestamp();
    private int frames, budgetHits;
    private double totalMs, maxMs;
    private int openStage = -1;
    private long stageStarted, allocatedAtBegin, processAllocatedBefore;
    private Tracy.Zone stageZone, drawZone, characterZone;
    private bool inCharacter;
    private readonly long[] stageTicks = new long[StageCount];
    private readonly long[] stageTotal = new long[StageCount];
    private long characters, regions, blobs, layers, blurPasses, pixelQuads, textDraws, capCovers, offScreen;

    /// Before the renderer draws. Painting after End (the settings previews)
    /// lands in counters this clears, so it isn't counted.
    public void Begin()
    {
        Characters = Regions = Blobs = Layers = BlurPasses = PixelQuads = TextDraws = CapCovers = OffScreen = 0;
        BudgetHit = false;
        Array.Clear(stageTicks);
        openStage = -1;
        inCharacter = false;
        drawZone = Tracy.Begin(DrawZone);
        if (Tracy.Running) allocatedAtBegin = GC.GetAllocatedBytesForCurrentThread();
        started = Stopwatch.GetTimestamp();
    }

    /// Ends the stage running now, if any, and starts `stage`. Time until
    /// the next Enter, Leave or End is counted as `stage`.
    public void Enter(Stage stage)
    {
        var now = Stopwatch.GetTimestamp();
        Close(now);
        openStage = (int)stage;
        stageStarted = now;
        stageZone = Tracy.Begin(StageZones[(int)stage]);
    }

    /// Ends the character before, if any, and starts a Tracy zone for the
    /// next, which the stages until then nest in. `label` names it there.
    public void NextCharacter(string? label)
    {
        EndCharacters();
        characterZone = Tracy.Begin(CharacterZone);
        if (label != null) Tracy.Text(characterZone, label);
        inCharacter = true;
    }

    public void EndCharacters()
    {
        Leave();
        if (!inCharacter) return;
        Tracy.End(characterZone);
        inCharacter = false;
    }

    /// Ends the stage running now; what follows counts as Other.
    public void Leave() => Close(Stopwatch.GetTimestamp());

    private void Close(long now)
    {
        if (openStage < 0) return;
        stageTicks[openStage] += now - stageStarted;
        Tracy.End(stageZone);
        openStage = -1;
    }

    public void End()
    {
        var now = Stopwatch.GetTimestamp();
        Close(now);
        EndCharacters();
        Tracy.End(drawZone);

        var ms = (now - started) * 1000.0 / Stopwatch.Frequency;
        Tracy.Plot("censor ms", ms);
        Tracy.Plot("characters", Characters);
        Tracy.Plot("regions", Regions);
        if (Tracy.Running)
        {
            // Garbage collection pauses every managed thread, all plugins'
            // included, and lands in whichever zone is running then.
            Tracy.Plot("censor KB allocated", (GC.GetAllocatedBytesForCurrentThread() - allocatedAtBegin) / 1024.0);

            // Every managed thread in the game since the last frame: all
            // plugins and Dalamud, for comparing with ours above.
            var processAllocated = GC.GetTotalAllocatedBytes();
            if (processAllocatedBefore > 0)
                Tracy.Plot("process KB allocated", (processAllocated - processAllocatedBefore) / 1024.0);
            processAllocatedBefore = processAllocated;
            Tracy.Plot("off screen", OffScreen);
            Jobs.Plot();
            for (var i = 0; i < MeshCover.RebuildReasons.Length; i++)
                Tracy.Plot(MeshCover.RebuildReasonPlots[i], MeshCover.RebuildReasons[i]);
            Tracy.Plot("rebuild: last move (x radius)", MeshCover.LastMoveShare);
            Tracy.Plot("GC gen0", GC.CollectionCount(0));
            Tracy.Plot("GC gen1", GC.CollectionCount(1));
            Tracy.Plot("GC gen2", GC.CollectionCount(2));
            Tracy.Plot("GC pause total ms", GC.GetTotalPauseDuration().TotalMilliseconds);
        }

        Tracy.FrameMark();

        frames++;
        totalMs += ms;
        if (ms > maxMs) maxMs = ms;
        characters += Characters;
        regions += Regions;
        blobs += Blobs;
        layers += Layers;
        blurPasses += BlurPasses;
        pixelQuads += PixelQuads;
        textDraws += TextDraws;
        capCovers += CapCovers;
        offScreen += OffScreen;
        if (BudgetHit) budgetHits++;

        var inStages = 0L;
        for (var i = 0; i < (int)Stage.Other; i++) inStages += stageTicks[i];
        stageTicks[(int)Stage.Other] = Math.Max(0, now - started - inStages);
        for (var i = 0; i < StageCount; i++) stageTotal[i] += stageTicks[i];

        if (now - secondStarted < Stopwatch.Frequency) return;

        double f = frames;
        var stageMs = new double[StageCount];
        for (var i = 0; i < StageCount; i++) stageMs[i] = stageTotal[i] * 1000.0 / Stopwatch.Frequency / f;
        Array.Clear(stageTotal);
        Last = new Second(frames, totalMs / f, maxMs, characters / f, regions / f, blobs / f, layers / f,
                          blurPasses / f, pixelQuads / f, textDraws / f, capCovers / f, budgetHits / f,
                          offScreen / f, stageMs);

        secondStarted = now;
        frames = budgetHits = 0;
        totalMs = maxMs = 0;
        characters = regions = blobs = layers = blurPasses = pixelQuads = textDraws = capCovers = offScreen = 0;
    }
}
