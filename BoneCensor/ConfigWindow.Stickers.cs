using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// A sticker folder's images as thumbnails: click to turn one on or off,
/// right-click for its chance and parts. Saved in the folder's sidecar, so
/// every layer showing the folder follows it.
internal sealed partial class ConfigWindow
{
    private const float Thumb = 56f;

    private sealed class StickerFolder
    {
        public List<string> Files = new();
        public Dictionary<string, StickerPack.SidecarEntry> Meta = new(StringComparer.OrdinalIgnoreCase);
        public long ListedAt;
        public bool Dirty;
        public string Error = string.Empty;
    }

    // Folders shown in the settings, re-listed every couple of seconds.
    private readonly Dictionary<string, StickerFolder> stickerFolders = new(StringComparer.OrdinalIgnoreCase);

    private StickerFolder FolderFor(string folder)
    {
        var now = Environment.TickCount64;
        if (stickerFolders.TryGetValue(folder, out var f) && (f.Dirty || now - f.ListedAt < 2000)) return f;

        f ??= new StickerFolder();
        f.ListedAt = now;
        try
        {
            var files = new List<string>();
            foreach (var p in Directory.EnumerateFiles(folder))
                if (StickerPack.IsImage(p)) files.Add(p);
            files.Sort(StringComparer.OrdinalIgnoreCase);
            f.Files = files;
            f.Meta = StickerPack.ReadSidecar(folder);
            f.Error = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            f.Error = ex.Message;
        }

        return stickerFolders[folder] = f;
    }

    private static StickerPack.SidecarEntry EntryFor(StickerFolder f, string file)
    {
        var name = Path.GetFileName(file);
        if (!f.Meta.TryGetValue(name, out var m)) f.Meta[name] = m = new StickerPack.SidecarEntry();
        return m;
    }

    /// Writes changed sidecars once nothing is being dragged.
    private void FlushStickerFolders()
    {
        if (ImGui.IsAnyItemActive()) return;
        foreach (var (folder, f) in stickerFolders)
        {
            if (!f.Dirty) continue;
            f.Dirty = false;
            try
            {
                StickerPack.WriteSidecar(folder, f.Meta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                f.Error = $"Couldn't save {StickerPack.SidecarName}: {ex.Message}";
                Svc.Log.Warning(ex, $"[BoneCensor] Saving the sidecar of {folder} failed");
            }
        }
    }

    private void DrawStickerGrid(string folder)
    {
        var f = FolderFor(folder);
        var on = 0;
        foreach (var file in f.Files)
            if (!(f.Meta.TryGetValue(Path.GetFileName(file), out var m) && m.Off)) on++;

        var open = ImGui.TreeNode($"Images - {on} of {f.Files.Count} on###stickergrid");
        ImGui.SameLine();
        Help("Click an image to turn it on or off, right-click it to set its chance and body parts. " +
             $"Saved in the folder's {StickerPack.SidecarName}, so every layer showing this folder " +
             "follows it.");
        if (!open) return;

        if (f.Error.Length > 0) ImGui.TextColored(new Vector4(1f, 0.5f, 0.4f, 1f), f.Error);

        if (ImGui.SmallButton("All on"))
            foreach (var file in f.Files) SetOff(f, file, false);
        ImGui.SameLine();
        if (ImGui.SmallButton("All off"))
            foreach (var file in f.Files) SetOff(f, file, true);
        if (on == 0 && f.Files.Count > 0)
            ImGui.TextDisabled("All images are off, so the fill colour shows instead.");

        DrawThumbnails(f);
        ImGui.TreePop();
    }

    private static void SetOff(StickerFolder f, string file, bool off)
    {
        var m = EntryFor(f, file);
        if (m.Off == off) return;
        m.Off = off;
        f.Dirty = true;
    }

    private void DrawThumbnails(StickerFolder f)
    {
        var style = ImGui.GetStyle();
        var step = Thumb + style.ItemSpacing.X;
        var height = MathF.Min(4f, MathF.Ceiling(f.Files.Count / 6f)) * (Thumb + style.ItemSpacing.Y) + 12f;
        if (!ImGui.BeginChild("##thumbs", new Vector2(-1f, MathF.Max(height, Thumb + 12f)), true))
        {
            ImGui.EndChild();
            return;
        }

        var cols = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + style.ItemSpacing.X) / step));
        var rows = (f.Files.Count + cols - 1) / cols;

        // Only the rows in view are drawn, so only their images load.
        var clipper = ImGui.ImGuiListClipper();
        clipper.Begin(rows, Thumb + style.ItemSpacing.Y);
        while (clipper.Step())
            for (var r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
                for (var c = 0; c < cols; c++)
                {
                    var i = r * cols + c;
                    if (i >= f.Files.Count) break;
                    if (c > 0) ImGui.SameLine();
                    DrawThumbnail(f, i);
                }

        clipper.End();
        clipper.Destroy();
        ImGui.EndChild();
    }

    private void DrawThumbnail(StickerFolder f, int i)
    {
        var file = f.Files[i];
        var name = Path.GetFileName(file);
        f.Meta.TryGetValue(name, out var m);
        var off = m?.Off ?? false;
        var chance = m?.Chance ?? 1f;
        var fit = m?.Fit ?? PartFit.None;

        ImGui.PushID(i);
        var at = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##thumb", new Vector2(Thumb))) SetOff(f, file, !off);
        var hovered = ImGui.IsItemHovered();

        var colors = ImGui.GetStyle().Colors;
        var dl = ImGui.GetWindowDrawList();
        var tex = painter.Thumbnail(file);
        dl.AddRectFilled(at, at + new Vector2(Thumb), ImGui.GetColorU32(colors[(int)ImGuiCol.FrameBg]));

        if (tex is { Width: > 0, Height: > 0 })
        {
            var size = Fit(tex.Width, tex.Height, Thumb - 4f);
            var min = at + (new Vector2(Thumb) - size) * 0.5f;
            dl.AddImage(tex.Handle, min, min + size, Vector2.Zero, Vector2.One,
                        off ? 0x40FFFFFFu : 0xFFFFFFFFu);
        }

        // On: the theme's button colour round the edge. Off: dimmed, with a
        // disabled-text edge.
        var edge = off ? colors[(int)ImGuiCol.TextDisabled] : colors[(int)(hovered ? ImGuiCol.ButtonHovered : ImGuiCol.ButtonActive)];
        dl.AddRect(at, at + new Vector2(Thumb), ImGui.GetColorU32(edge), ImGui.GetStyle().FrameRounding, 0, off ? 1f : 2f);
        if (chance != 1f && !off)
            dl.AddText(at + new Vector2(3f, Thumb - ImGui.GetTextLineHeight() - 1f),
                       ImGui.GetColorU32(colors[(int)ImGuiCol.Text]), $"{chance:P0}");

        if (hovered)
        {
            ImGui.BeginTooltip();
            if (tex is { Width: > 0, Height: > 0 }) ImGui.Image(tex.Handle, Fit(tex.Width, tex.Height, ImageCache.ThumbSide));
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 35f);
            ImGui.TextUnformatted(name);
            ImGui.TextDisabled($"{(off ? "Off - click to turn on" : "On - click to turn off")}\n" +
                               $"Chance {chance:0.###}, for {BodyPartMap.Describe(fit)}. Right-click to change.");
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }

        if (ImGui.BeginPopupContextItem("##thumbmeta"))
        {
            if (DrawChoiceMeta("sticker", ref chance, ref fit))
            {
                var e = EntryFor(f, file);
                e.Chance = chance;
                e.Fit = fit;
                f.Dirty = true;
            }

            ImGui.EndPopup();
        }

        ImGui.PopID();
    }

    /// `w` x `h` scaled to fit a `box`-sized square.
    private static Vector2 Fit(int w, int h, float box)
    {
        var s = box / MathF.Max(w, h);
        return new Vector2(w * s, h * s);
    }
}
