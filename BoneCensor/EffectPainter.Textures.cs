using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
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

    /// A file, or one file of a folder chosen by the layer's cycle mode.
    private IDalamudTextureWrap? StickerFor(CensorEffect e, int seed)
    {
        var path = e.Path;
        if (string.IsNullOrWhiteSpace(path)) return null;

        var file = path;
        var files = FolderFiles(path);
        if (files != null)
        {
            if (files.Length == 0) return null;
            file = files[Pick(e, seed, files.Length)];
        }
        else if (!FileExists(path))
        {
            return null;
        }

        var key = (seed, e);
        if ((AnimatedFrame(file) ?? Svc.Textures.GetFromFile(file).GetWrapOrDefault()) is { } ready)
        {
            if (lastSticker.Count > 512) lastSticker.Clear();
            lastSticker[key] = file;
            return ready;
        }

        return lastSticker.TryGetValue(key, out var shown) && shown != file
            ? Svc.Textures.GetFromFile(shown).GetWrapOrDefault()
            : null;
    }

    /// Disk hits; painting runs per region per frame. Re-checked every couple
    /// of seconds so newly saved images still show up.
    private bool FileExists(string path)
    {
        var now = Environment.TickCount64;
        if (fileExists.TryGetValue(path, out var e) && now - e.CheckedAt < 2000) return e.Exists;

        var exists = File.Exists(path);
        fileExists[path] = (exists, now);
        return exists;
    }

    /// Null when `path` isn't a folder.
    private string[]? FolderFiles(string path)
    {
        var now = Environment.TickCount64;
        if (folders.TryGetValue(path, out var e) && now - e.CheckedAt < 2000) return e.Files;

        string[]? files = null;
        try
        {
            if (Directory.Exists(path))
            {
                var list = new List<string>();
                foreach (var f in Directory.EnumerateFiles(path))
                {
                    var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg" or ".gif") list.Add(f);
                }

                list.Sort(StringComparer.OrdinalIgnoreCase);
                files = list.ToArray();
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[BoneCensor] Can't list sticker folder {path}");
            files = Array.Empty<string>();
        }

        folders[path] = (files!, now);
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

    private readonly Dictionary<string, (Task<Animation?> Load, long LastUsed)> animations =
        new(StringComparer.OrdinalIgnoreCase);

    /// The frame of a GIF showing now; null for other files, still-images
    /// and while it loads, where the caller shows the plain image (the
    /// GIF's first frame) instead.
    private IDalamudTextureWrap? AnimatedFrame(string file)
    {
        if (!file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return null;

        if (!animations.TryGetValue(file, out var entry))
        {
            if (animations.Count >= MaxAnimations) DropAnimation(OldestAnimation());
            entry = (Task.Run(() => LoadAnimation(file)), frame);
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
