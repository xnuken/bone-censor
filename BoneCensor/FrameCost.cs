using System.Diagnostics;

namespace BoneCensor;

/// What censoring costs: counted while the renderer draws each frame, and
/// summed up over each second for Tools > Debug, the top of the settings and the status bar. The
/// time is CPU time spent building the draw; the blur passes and pixel
/// quads are what the GPU then has to draw.
internal sealed class FrameCost
{
    public readonly record struct Second(
        int Frames, double AvgMs, double MaxMs, double Characters, double Regions, double Blobs,
        double Layers, double BlurPasses, double PixelQuads, double TextDraws, double CapCovers,
        double BudgetHitShare);

    // ---- this frame, while the renderer draws ----
    public int Characters;
    public int Regions;
    public int Blobs;
    public int Layers;
    public int BlurPasses;
    public int PixelQuads;
    public int TextDraws;

    /// Full-body covers drawn because the region cap was reached.
    public int CapCovers;
    public bool BudgetHit;

    /// The last full second; Frames == 0 until one has passed.
    public Second Last { get; private set; }

    private long started;
    private long secondStarted = Stopwatch.GetTimestamp();
    private int frames, budgetHits;
    private double totalMs, maxMs;
    private long characters, regions, blobs, layers, blurPasses, pixelQuads, textDraws, capCovers;

    /// Before the renderer draws. Painting after End (the settings previews)
    /// lands in counters this clears, so it isn't counted.
    public void Begin()
    {
        Characters = Regions = Blobs = Layers = BlurPasses = PixelQuads = TextDraws = CapCovers = 0;
        BudgetHit = false;
        started = Stopwatch.GetTimestamp();
    }

    public void End()
    {
        var now = Stopwatch.GetTimestamp();
        var ms = (now - started) * 1000.0 / Stopwatch.Frequency;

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
        if (BudgetHit) budgetHits++;

        if (now - secondStarted < Stopwatch.Frequency) return;

        double f = frames;
        Last = new Second(frames, totalMs / f, maxMs, characters / f, regions / f, blobs / f, layers / f,
                          blurPasses / f, pixelQuads / f, textDraws / f, capCovers / f, budgetHits / f);

        secondStarted = now;
        frames = budgetHits = 0;
        totalMs = maxMs = 0;
        characters = regions = blobs = layers = blurPasses = pixelQuads = textDraws = capCovers = 0;
    }
}
