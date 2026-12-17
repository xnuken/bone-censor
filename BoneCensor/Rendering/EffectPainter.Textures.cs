using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using static BoneCensor.CensorMath;

namespace BoneCensor;

/// Noise, the screen capture and sticker images.
internal sealed partial class EffectPainter
{
    /// The game frame as drawn before any ImGui, kept up to date by Dalamud
    /// while it lives. Null until the first capture lands.
    private IDalamudTextureWrap? ScreenTexture()
    {
        if (screenFailed) return null;
        screenUsed = frame;

        if (screen == null)
        {
            try
            {
                screen = Svc.Textures.CreateFromImGuiViewportAsync(
                    new ImGuiViewportTextureArgs
                    {
                        ViewportId = ImGui.GetMainViewport().ID,
                        AutoUpdate = true,
                        TakeBeforeImGuiRender = true,
                    },
                    "BoneCensor screen");
            }
            catch (Exception ex)
            {
                screenFailed = true;
                Svc.Log.Warning(ex, "[BoneCensor] Could not capture the screen; Pixelate falls back to blur");
                return null;
            }
        }

        if (screen.IsFaulted || screen.IsCanceled)
        {
            screenFailed = true;
            Svc.Log.Warning(screen.Exception, "[BoneCensor] Screen capture failed; Pixelate falls back to blur");
            screen = null;
            return null;
        }

        return screen.IsCompletedSuccessfully ? screen.Result : null;
    }

    /// The game frame as it was before any censoring, for drawing into `dl`:
    /// under the UI, the copy UnderUi takes there (which has no UI in it);
    /// otherwise Dalamud's capture. False until there is one.
    private bool Screen(ImDrawListPtr dl, out ImTextureID id)
    {
        if (under?.Is(dl) == true)
        {
            id = new ImTextureID(UnderUi.SceneTexture);
            return true;
        }

        var tex = ScreenTexture();
        id = tex?.Handle ?? default;
        return tex != null;
    }

    /// Paints `rects` back from the game frame as it was before any censoring.
    /// False, painting nothing, until the frame has been captured.
    public bool Restore(ImDrawListPtr dl, List<Blob> rects)
    {
        if (!Screen(dl, out var tex)) return false;

        var vpPos = ImGuiHelpers.MainViewport.Pos;
        var vpSize = ImGuiHelpers.MainViewport.Size;
        if (vpSize.X < 1f || vpSize.Y < 1f) return false;

        foreach (var r in rects)
            dl.AddImage(tex, r.Min, r.Max, (r.Min - vpPos) / vpSize, (r.Max - vpPos) / vpSize);
        return true;
    }

    private void DropScreen()
    {
        var task = screen;
        screen = null;
        task?.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) t.Result.Dispose();
        });
    }

    private IDalamudTextureWrap? NoiseTexture(bool grey)
    {
        if (noiseFailed) return null;
        if (grey ? noiseGrey != null : noiseColour != null) return grey ? noiseGrey : noiseColour;

        try
        {
            var bytes = new byte[NoiseSize * NoiseSize * 4];
            var rng = new Random(grey ? 1 : 2);
            for (var i = 0; i < bytes.Length; i += 4)
            {
                if (grey)
                {
                    var v = (byte)rng.Next(256);
                    bytes[i] = bytes[i + 1] = bytes[i + 2] = v;
                }
                else
                {
                    bytes[i] = (byte)rng.Next(256);
                    bytes[i + 1] = (byte)rng.Next(256);
                    bytes[i + 2] = (byte)rng.Next(256);
                }

                bytes[i + 3] = 255;
            }

            var tex = Svc.Textures.CreateFromRaw(RawImageSpecification.Rgba32(NoiseSize, NoiseSize), bytes,
                                                 "BoneCensor noise");
            if (grey) noiseGrey = tex;
            else noiseColour = tex;
            return tex;
        }
        catch (Exception ex)
        {
            noiseFailed = true;
            Svc.Log.Warning(ex, "[BoneCensor] Could not create the noise texture; noise layers are off");
            return null;
        }
    }

    /// A file, or one file of a folder chosen by the layer's cycle mode from
    /// those meant for the region's part.
    private IDalamudTextureWrap? StickerFor(CensorEffect e, in PaintTarget t)
    {
        if (string.IsNullOrWhiteSpace(e.Path)) return null;
        var path = Resolved(e.Path);
        var seed = t.Seed;

        var file = path;
        if (FolderFiles(path) is { } all)
        {
            var files = Narrow(all, t);
            if (files.Count == 0) return null;
            file = files.Values[Pick(e, seed, files)];
        }
        else if (images.Stamp(path) == 0)
        {
            return null;
        }

        var key = (seed, e);
        if ((AnimatedFrame(file) ?? images.Get(file)) is { } ready)
        {
            if (lastSticker.Count > 512) lastSticker.Clear();
            lastSticker[key] = file;
            return ready;
        }

        return lastSticker.TryGetValue(key, out var shown) && shown != file ? images.Get(shown) : null;
    }

    /// A small copy of a sticker image, for the settings window.
    public IDalamudTextureWrap? Thumbnail(string file) => images.Thumb(file);

    /// The images of a folder with their chance and parts from its sidecar,
    /// if it has one. Null when `path` isn't a folder. The array is kept
    /// while the folder doesn't change, since picks are cached per array.
    private Choice[]? FolderFiles(string path)
    {
        var now = Environment.TickCount64;
        if (folders.TryGetValue(path, out var e) && now - e.CheckedAt < 2000) return e.Files;

        Choice[]? files = null;
        try
        {
            if (Directory.Exists(path))
            {
                var list = new List<string>();
                foreach (var f in Directory.EnumerateFiles(path))
                    if (StickerPack.IsImage(f)) list.Add(f);
                list.Sort(StringComparer.OrdinalIgnoreCase);

                var meta = StickerPack.ReadSidecar(path);
                files = new Choice[list.Count];
                for (var i = 0; i < list.Count; i++)
                    files[i] = meta.TryGetValue(System.IO.Path.GetFileName(list[i]), out var m)
                        ? new Choice(list[i], m.Off ? 0f : m.Chance, m.Fit)
                        : new Choice(list[i], 1f, PartFit.None);

                if (e.Files != null && e.Files.AsSpan().SequenceEqual(files)) files = e.Files;
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[BoneCensor] Can't list sticker folder {path}");
            files = Array.Empty<Choice>();
        }

        folders[path] = (files, now);
        return files;
    }

    // ---- animated GIF stickers ----

    /// Animations kept loaded at once; the least recently shown goes first.
    private const int MaxAnimations = 16;

    /// Frames an animation may go unshown before its textures are freed.
    private const int AnimationIdleFrames = 600;

    /// Largest GIF file read, in bytes.
    private const long MaxGifBytes = 64L * 1024 * 1024;

    private sealed record Animation(IDalamudTextureWrap[] Frames, int[] DelaysMs);

    private readonly Dictionary<string, (Task<Animation?> Load, long LastUsed, long Stamp)> animations =
        new(StringComparer.OrdinalIgnoreCase);

    /// The frame of a GIF showing now; null for other files, still-images
    /// and while it loads, where the caller shows the plain image (the
    /// GIF's first frame) instead.
    private IDalamudTextureWrap? AnimatedFrame(string file)
    {
        if (!file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return null;

        // A GIF changed on disk is decoded again.
        var stamp = images.Stamp(file);
        if (animations.TryGetValue(file, out var entry) && entry.Stamp != stamp)
        {
            DropAnimation(file);
            entry = default;
        }

        if (entry.Load == null)
        {
            if (animations.Count >= MaxAnimations) DropAnimation(OldestAnimation());
            entry = (Task.Run(() => LoadAnimation(file)), frame, stamp);
        }

        animations[file] = entry with { LastUsed = frame };

        if (entry.Load is not { IsCompletedSuccessfully: true, Result: { } anim }) return null;
        return anim.Frames[GifImage.FrameAt(anim.DelaysMs, Environment.TickCount64)];
    }

    private static async Task<Animation?> LoadAnimation(string file)
    {
        var made = new List<IDalamudTextureWrap>();
        try
        {
            if (new FileInfo(file).Length > MaxGifBytes) return null;

            var gif = GifDecoder.Decode(File.ReadAllBytes(file));
            if (gif == null || gif.Frames.Count < 2) return null;

            var spec = RawImageSpecification.Rgba32(gif.Width, gif.Height);
            for (var i = 0; i < gif.Frames.Count; i++)
                made.Add(await Svc.Textures.CreateFromRawAsync(spec, gif.Frames[i],
                                                               $"BoneCensor {Path.GetFileName(file)} #{i}"));

            return new Animation(made.ToArray(), gif.DelaysMs.ToArray());
        }
        catch (Exception ex)
        {
            foreach (var t in made) t.Dispose();
            Svc.Log.Warning(ex, $"[BoneCensor] Can't animate sticker {file}; showing its first frame");
            return null;
        }
    }

    private string OldestAnimation()
    {
        var oldest = string.Empty;
        var at = long.MaxValue;
        foreach (var (k, v) in animations)
            if (v.LastUsed < at) (oldest, at) = (k, v.LastUsed);
        return oldest;
    }

    private void PruneAnimations()
    {
        var stale = new List<string>();
        foreach (var (k, v) in animations)
            if (frame - v.LastUsed > AnimationIdleFrames) stale.Add(k);
        foreach (var k in stale) DropAnimation(k);
    }

    private void DropAnimation(string file)
    {
        if (!animations.Remove(file, out var entry)) return;
        entry.Load.ContinueWith(t =>
        {
            if (t is { IsCompletedSuccessfully: true, Result: { } anim })
                foreach (var f in anim.Frames) f.Dispose();
        });
    }

    private void DropAnimations()
    {
        foreach (var k in new List<string>(animations.Keys)) DropAnimation(k);
    }
}
