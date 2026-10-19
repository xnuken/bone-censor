using System;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// The settings of one effect layer.
internal sealed partial class ConfigWindow
{
    // ================= one layer =================

    private void PickCaptions(CensorEffect e)
    {
        fileDialog.OpenFileDialog("Caption collection", "Caption collections{.json}", (ok, paths) =>
        {
            if (!ok || paths.Count == 0) return;

            captionEffect = e;
            try
            {
                var lines = CaptionImport.Read(paths[0]);
                captionUndo = e.Text;
                e.Text = string.Join("\n", lines);
                captionNote = $"Imported {lines.Count} captions from {System.IO.Path.GetFileName(paths[0])}.";
                Changed();
            }
            catch (Exception ex)
            {
                captionUndo = null;
                captionNote = $"Import failed: {ex.Message}";
                Svc.Log.Warning(ex, "[BoneCensor] Caption import failed");
            }
        }, 1, null, true);
    }

    private void PickPack(CensorEffect e)
    {
        fileDialog.OpenFileDialog("Sticker pack", "Sticker packs{.pstp}", (ok, paths) =>
        {
            if (!ok || paths.Count == 0 || importTask != null) return;

            var pack = paths[0];
            var root = System.IO.Path.Combine(Svc.Pi.ConfigDirectory.FullName, "stickers");
            importEffect = e;
            importNote = $"Importing {System.IO.Path.GetFileName(pack)}...";
            importTask = Task.Run(() => StickerPack.Import(pack, root));
        }, 1, null, true);
    }

    private void PollImport()
    {
        if (importTask is not { IsCompleted: true } task) return;
        importTask = null;

        if (task.IsFaulted)
        {
            importNote = $"Import failed: {task.Exception?.GetBaseException().Message}";
            Svc.Log.Warning(task.Exception!, "[BoneCensor] Sticker pack import failed");
            return;
        }

        var r = task.Result;
        importNote = r.Skipped > 0
            ? $"Imported {r.Written} stickers from \"{r.Name}\" ({r.Skipped} skipped: not PNG, JPG or GIF)."
            : $"Imported {r.Written} stickers from \"{r.Name}\".";
        if (importEffect == null) return;
        importEffect.Path = r.Folder;
        Changed();
    }

    /// Opens the file dialog on the folder the sticker path is in, or names,
    /// and writes the choice back into the path.
    private void PickSticker(CensorEffect e, bool folder)
    {
        var start = System.IO.Directory.Exists(e.Path) ? e.Path : System.IO.Path.GetDirectoryName(e.Path);
        if (string.IsNullOrEmpty(start) || !System.IO.Directory.Exists(start)) start = null;

        void Done(bool ok, string path)
        {
            if (!ok || string.IsNullOrEmpty(path)) return;
            e.Path = path;
            Changed();
        }

        if (folder)
            fileDialog.OpenFolderDialog("Sticker folder", Done, start, true);
        else
            fileDialog.OpenFileDialog("Sticker image", "Images{.png,.jpg,.jpeg,.gif}",
                                      (ok, paths) => Done(ok, paths.Count > 0 ? paths[0] : string.Empty),
                                      1, start, true);
    }

    private void DrawEffect(CensorEffect e)
    {
        var kind = (int)e.Kind;
        if (ImGui.Combo("Kind", ref kind, KindNames))
        {
            e.Kind = (EffectKind)kind;
            Changed();
        }

        if (e.Kind is not (EffectKind.Sticker or EffectKind.Text) || e is { Kind: EffectKind.Text, Wall: true })
        {
            var shape = (int)e.Shape;
            if (ImGui.Combo("Layer shape", ref shape, "Same as the region\0Circle\0Rounded square\0Square\0"))
            {
                e.Shape = (LayerShape)shape;
                Changed();
            }

            if (ImGui.SliderFloat("Layer size", ref e.Size, 0.25f, 2.5f, "%.2fx")) Changed();
            ImGui.SameLine();
            Help("Grows or shrinks just this layer around the region's centre.");

            if (ImGui.SliderFloat("Feather", ref e.Feather, 0f, 1f, "%.2f")) Changed();
            ImGui.SameLine();
            Help("Softens the edge: the outer part of the layer fades out, as a share of its radius. " +
                 "0 = hard edge. The faded rim hides less, so grow the layer to make up for it. " +
                 "Blur and Mosaic fade in a few steps rather than smoothly.");
        }

        switch (e.Kind)
        {
            case EffectKind.Blur:
                if (ImGui.SliderFloat("Strength", ref e.BlurStrength, 0.5f, 16f)) Changed();
                if (ImGui.ColorEdit4("Tint", ref e.Tint)) Changed();
                if (ImGui.SliderFloat("Grain", ref e.Grain, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("Dalamud's built-in grain over the blur, hides banding. Its default is 0.17.");
                break;

            case EffectKind.Mosaic:
                if (ImGui.SliderFloat("Blur strength", ref e.BlurStrength, 4f, 16f)) Changed();
                if (ImGui.ColorEdit4("Tint", ref e.Tint)) Changed();
                if (ImGui.SliderFloat("Cell (px)", ref e.CellSize, 3f, 48f)) Changed();
                if (ImGui.SliderFloat("Grid alpha", ref e.GridAlpha, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("A blur with a pixel grid over it. For real blocks of the image underneath, use Pixelate.");
                break;

            case EffectKind.Pixelate:
                if (ImGui.SliderFloat("Cell (px)", ref e.CellSize, 2f, 48f)) Changed();
                if (ImGui.Checkbox("Smooth", ref e.Smooth)) Changed();
                ImGui.SameLine();
                Help("Averages four points of each cell instead of taking one, so hair, lace and other " +
                     "fine detail doesn't flicker as the camera moves. Costs four times the drawing.");
                if (ImGui.Checkbox("Pin the grid to the body", ref e.PinGrid)) Changed();
                ImGui.SameLine();
                Help("The cells move and turn with the character instead of staying put on the screen, " +
                     "where they slide over a moving body.");
                Opacity(e);
                ImGui.SameLine();
                Help("Real pixelation of the game image: each cell is one colour taken from the frame. " +
                     "Big regions get bigger cells than asked for. Plugin windows aren't captured, so " +
                     "layers under this one don't show through it. Shows a blur until the first frame is captured.");
                break;

            case EffectKind.Box:
                if (ImGui.ColorEdit4("Colour", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Outline (px)", ref e.OutlineWidth, 0f, 12f)) Changed();
                if (e.OutlineWidth > 0f && ImGui.ColorEdit4("Outline colour", ref e.OutlineColor)) Changed();
                break;

            case EffectKind.Bars:
                if (ImGui.ColorEdit4("Colour", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderInt("Bars", ref e.Count, 1, 12)) Changed();
                if (ImGui.SliderFloat("Thickness", ref e.Fill, 0.05f, 1f)) Changed();
                ImGui.SameLine();
                Help("Share of each bar's slot that is filled. 1 = solid.");
                Angle(e);
                break;

            case EffectKind.Sticker:
                if (ImGui.InputText("Image or folder", ref e.Path, 260)) Changed();
                ImGui.SameLine();
                Help("A PNG, JPG or GIF (animated ones play), or a folder of them: each character then " +
                     "gets one picked from it. When nothing loads, the region is filled with the colour below.");
                if (ImGui.Button("Pick image...")) PickSticker(e, folder: false);
                ImGui.SameLine();
                if (ImGui.Button("Pick folder...")) PickSticker(e, folder: true);
                ImGui.SameLine();
                using (ImRaii.Disabled(importTask != null))
                    if (ImGui.Button("Import .pstp...")) PickPack(e);
                ImGui.SameLine();
                Help("Unpacks a .pstp sticker pack into a folder of images in the plugin's settings " +
                     "folder and points this layer at it. The pack's per-sticker chances and body " +
                     "parts aren't used.");
                if (importEffect == e && importNote.Length > 0) ImGui.TextDisabled(importNote);
                if (e.Path.Length > 0 && !System.IO.File.Exists(e.Path) && !System.IO.Directory.Exists(e.Path))
                    ImGui.TextDisabled("Not found - falls back to the fill colour.");
                if (ImGui.ColorEdit4("Fill if missing", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Size", ref e.Scale, 0.2f, 2f)) Changed();
                if (ImGui.Checkbox("Keep proportions", ref e.KeepAspect)) Changed();
                Angle(e);
                if (System.IO.Directory.Exists(e.Path)) Cycle(e, "images in the folder");
                Sync(e);
                break;

            case EffectKind.Noise:
                if (ImGui.ColorEdit4("Tint", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Grain (px)", ref e.GrainSize, 1f, 12f)) Changed();
                if (ImGui.Checkbox("Monochrome", ref e.Monochrome)) Changed();
                if (ImGui.SliderFloat("Updates / s", ref e.Speed, 0f, 60f)) Changed();
                ImGui.SameLine();
                Help("0 = still. Large regions get coarser grain than asked for.");
                Sync(e);
                break;

            case EffectKind.Text:
                // Room to keep typing past an imported list, which can be long.
                if (ImGui.InputTextMultiline("Text##lines", ref e.Text, Math.Max(2048, e.Text.Length + 1024),
                                             new Vector2(-1f, 70f))) Changed();
                ImGui.TextDisabled("One option per line.");
                ImGui.SameLine();
                if (ImGui.SmallButton("Import captions (.json)...")) PickCaptions(e);
                ImGui.SameLine();
                Help("Replaces the lines with the captions in a caption collection .json. Their " +
                     "chances, tags and content types aren't used.");
                if (captionEffect == e && captionNote.Length > 0)
                {
                    ImGui.TextDisabled(captionNote);
                    if (captionUndo != null)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("Undo##captions"))
                        {
                            e.Text = captionUndo;
                            captionUndo = null;
                            captionNote = string.Empty;
                            Changed();
                        }
                    }
                }
                if (ImGui.Checkbox("Wall of text", ref e.Wall)) Changed();
                ImGui.SameLine();
                Help("Fills the whole layer with rows of the text, repeated edge to edge. With several " +
                     "lines, each row starts on the next one.");
                if (e.Wall)
                {
                    if (ImGui.Checkbox("Same line on every row", ref e.WallSameLine)) Changed();
                    ImGui.SameLine();
                    Help("Every row repeats the chosen line. Off: each row starts on the next line " +
                         "of the list.");
                }

                Cycle(e, e.Wall && !e.WallSameLine ? "line the rows start from" : "lines");
                Sync(e);
                if (ImGui.ColorEdit4("Colour", ref e.Color)) Changed();
                Opacity(e);
                if (ImGui.SliderFloat("Outline (px)", ref e.OutlineWidth, 0f, 6f)) Changed();
                if (e.OutlineWidth > 0f && ImGui.ColorEdit4("Outline colour", ref e.OutlineColor)) Changed();

                if (e.Wall)
                {
                    if (ImGui.SliderInt("Rows", ref e.Rows, 1, 20)) Changed();
                    ImGui.SameLine();
                    Help("Rows across the region's height; more rows means smaller text.");
                    if (ImGui.SliderFloat("Drift", ref e.Scroll, -1f, 1f, "%.2f")) Changed();
                    ImGui.SameLine();
                    Help("Rows slide sideways, every other row the opposite way. In region widths " +
                         "per second; 0 = still.");
                }
                else if (ImGui.SliderFloat("Width", ref e.Scale, 0.2f, 2f)) Changed();

                Angle(e);

                if (ImGui.Checkbox("Shadow", ref e.Shadow)) Changed();
                if (e.Shadow)
                {
                    if (ImGui.ColorEdit4("Shadow colour", ref e.ShadowColor)) Changed();
                    if (ImGui.SliderFloat2("Shadow offset", ref e.ShadowOffset, -0.3f, 0.3f, "%.2f")) Changed();
                    ImGui.SameLine();
                    Help("Right and down, as a share of the text's height. It keeps falling the same " +
                         "way on screen when the text turns.");
                    if (ImGui.SliderFloat("Shadow softness", ref e.ShadowSoftness, 0f, 1f, "%.2f")) Changed();
                }
                break;

            case EffectKind.Glitch:
                Opacity(e);
                if (ImGui.SliderInt("Bands", ref e.Count, 1, 24)) Changed();
                if (ImGui.SliderFloat("Shift", ref e.Intensity, 0f, 1f)) Changed();
                if (ImGui.SliderFloat("Updates / s", ref e.Speed, 0f, 60f)) Changed();
                ImGui.SameLine();
                Help("Colour-split bands that jump around. They don't move the real image, so put a " +
                     "blur under this layer.");
                Sync(e);
                break;
        }
    }

    private void Cycle(CensorEffect e, string what)
    {
        var mode = (int)e.Cycle;
        if (ImGui.Combo("Choose", ref mode,
                        "One pick, never changes\0In order, on a timer\0Random, on a timer\0" +
                        "Next each time it's shown\0Random each time it's shown\0"))
        {
            e.Cycle = (CycleMode)mode;
            Changed();
        }

        ImGui.SameLine();
        Help($"How the {what} are chosen. \"Shown\" means the region comes back into view: after being " +
             "hidden behind something, off screen, or out of range.");

        if (e.Cycle is CycleMode.InOrder or CycleMode.Random &&
            ImGui.SliderFloat("Every", ref e.CycleSeconds, 0.2f, 30f, "%.1f s")) Changed();
    }

    private void Sync(CensorEffect e)
    {
        if (ImGui.Checkbox("Same on every region", ref e.Sync)) Changed();
        ImGui.SameLine();
        Help("Every region using this layer shows the same pick and pattern at the same time, " +
             "e.g. both chest regions say the same thing. Off: each region and character chooses " +
             "on its own. The \"each time it's shown\" modes still count per region.");
    }

    private void Opacity(CensorEffect e)
    {
        if (ImGui.SliderFloat("Opacity", ref e.Opacity, 0f, 1f)) Changed();
    }

    private void Angle(CensorEffect e)
    {
        if (ImGui.SliderFloat("Angle", ref e.Angle, -180f, 180f, "%.0f deg")) Changed();
        if (ImGui.Checkbox("Follow the body", ref e.FollowBody)) Changed();
        ImGui.SameLine();
        Help("Measure the angle from the character's left-right axis instead of the screen, so it " +
             "turns with them.");
    }
}
