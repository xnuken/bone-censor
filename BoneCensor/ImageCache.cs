using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

namespace BoneCensor;

/// Sticker images, loaded by the plugin itself rather than through Dalamud's
/// shared file textures: those are cached by path and never notice a file
/// changing, so an updated pack kept showing its old images while in use.
/// Each file is checked every couple of seconds and reloaded when its size or
/// write time changes, with the old image shown until the new one is ready.
/// Thumbnails are small copies, so a grid of big stickers stays light.
/// Draw thread only.
internal sealed class ImageCache : IDisposable
{
    /// Longest side of a thumbnail, in pixels.
    public const int ThumbSide = 160;

    /// Longest side kept for drawing; bigger images are scaled down on load.
    private const int MaxSide = 2048;

    /// Largest file read, in bytes.
    private const long MaxBytes = 64L * 1024 * 1024;

    /// Unused this long, an image is freed.
    private const long IdleMs = 15_000;

    private sealed class Entry
    {
        public long Stamp;
        public Task<IDalamudTextureWrap?>? Load;
        public IDalamudTextureWrap? Shown;
        public long UsedAt;
    }

    private readonly Dictionary<string, Entry> full = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Entry> thumbs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Stamp, long CheckedAt)> stamps = new(StringComparer.OrdinalIgnoreCase);
    private long prunedAt;

    /// The image at `path` for drawing; null while it first loads or when it
    /// can't be read.
    public IDalamudTextureWrap? Get(string path) => Lookup(full, path, MaxSide);

    /// A small copy of the image at `path`.
    public IDalamudTextureWrap? Thumb(string path) => Lookup(thumbs, path, ThumbSide);

    /// Size and write time of the file, re-read every couple of seconds; 0
    /// when it doesn't exist.
    public long Stamp(string path)
    {
        var now = Environment.TickCount64;
        if (stamps.TryGetValue(path, out var s) && now - s.CheckedAt < 2000) return s.Stamp;

        long stamp = 0;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists) stamp = HashCode.Combine(info.Length, info.LastWriteTimeUtc.Ticks) | 1L;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unreadable counts as missing.
        }

        if (stamps.Count > 4096) stamps.Clear();
        stamps[path] = (stamp, now);
        return stamp;
    }

    private IDalamudTextureWrap? Lookup(Dictionary<string, Entry> cache, string path, int side)
    {
        var now = Environment.TickCount64;
        if (now - prunedAt > 2000) Prune(now);

        var stamp = Stamp(path);
        if (!cache.TryGetValue(path, out var e)) cache[path] = e = new Entry();
        e.UsedAt = now;

        if (stamp == 0) return e.Shown;
        if (e.Stamp != stamp)
        {
            // New or changed on disk: load it again, showing the old image
            // meanwhile. A load already running is left to finish and freed.
            Discard(e.Load, e.Shown);
            e.Stamp = stamp;
            e.Load = Task.Run(() => Load(path, side));
        }

        if (e.Load is { IsCompleted: true } done)
        {
            e.Load = null;
            var loaded = done.IsCompletedSuccessfully ? done.Result : null;
            if (done.IsFaulted) Svc.Log.Warning(done.Exception!, $"[BoneCensor] Can't load sticker {path}");
            if (loaded != null)
            {
                if (e.Shown != null && e.Shown != loaded) e.Shown.Dispose();
                e.Shown = loaded;
            }
        }

        return e.Shown;
    }

    private static async Task<IDalamudTextureWrap?> Load(string path, int side)
    {
        if (new FileInfo(path).Length > MaxBytes) return null;

        var bytes = await File.ReadAllBytesAsync(path);
        var tex = await Svc.Textures.CreateFromImageAsync(bytes, $"BoneCensor {Path.GetFileName(path)}");
        if (tex.Width <= side && tex.Height <= side) return tex;

        var scale = side / (float)Math.Max(tex.Width, tex.Height);
        try
        {
            var small = await Svc.Textures.CreateFromExistingTextureAsync(
                tex,
                new TextureModificationArgs
                {
                    NewWidth = Math.Max(1, (int)(tex.Width * scale)),
                    NewHeight = Math.Max(1, (int)(tex.Height * scale)),
                },
                leaveWrapOpen: true,
                debugName: $"BoneCensor {Path.GetFileName(path)} ({side}px)");
            tex.Dispose();
            return small;
        }
        catch (Exception ex)
        {
            // Some formats can't be resized on the GPU; the full image still works.
            Svc.Log.Debug(ex, $"[BoneCensor] Couldn't shrink {path}; keeping it full size");
            return tex;
        }
    }

    private void Prune(long now)
    {
        prunedAt = now;
        foreach (var cache in new[] { full, thumbs })
        {
            List<string>? stale = null;
            foreach (var (k, e) in cache)
                if (now - e.UsedAt > IdleMs) (stale ??= new()).Add(k);
            if (stale == null) continue;

            foreach (var k in stale)
            {
                var e = cache[k];
                cache.Remove(k);
                Discard(e.Load, e.Shown);
                e.Shown?.Dispose();
            }
        }
    }

    /// Frees what a load still running ends with, unless it's `keep`.
    private static void Discard(Task<IDalamudTextureWrap?>? load, IDalamudTextureWrap? keep)
        => load?.ContinueWith(t =>
        {
            if (t is { IsCompletedSuccessfully: true, Result: { } w } && w != keep) w.Dispose();
        });

    public void Dispose()
    {
        foreach (var cache in new[] { full, thumbs })
        {
            foreach (var e in cache.Values)
            {
                Discard(e.Load, null);
                e.Shown?.Dispose();
            }

            cache.Clear();
        }
    }
}
