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
                var read = CaptionImport.Read(paths[0]);
                var lines = read.ConvertAll(c => c.Value);
                var meta = new System.Collections.Generic.Dictionary<string, (float, PartFit)>();
                foreach (var c in read) meta[c.Value] = (c.Chance, c.Fit);

                captionUndo = (e.Text, e.TextOff, e.TextMeta);
                e.Text = TextLines.Join(lines);
                e.TextOff = string.Empty;
                e.TextMeta = TextLines.WriteMeta(lines, meta);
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

            // Already imported: ask whether to update it or keep both.
            var name = StickerPack.PeekFolderName(paths[0]);
            if (System.IO.Directory.Exists(System.IO.Path.Combine(StickerPaths.PacksRoot, name)))
            {
                packAsk = (paths[0], e, name);
                return;
            }

            StartImport(paths[0], e, replace: false);
        }, 1, null, true);
    }

    private void StartImport(string pack, CensorEffect e, bool replace)
    {
        var root = StickerPaths.PacksRoot;
        importEffect = e;
        importNote = $"Importing {System.IO.Path.GetFileName(pack)}...";
        importTask = Task.Run(() => StickerPack.Import(pack, root, replace));
    }

    /// Asks what to do with a pack that's already imported. Drawn by the
    /// window itself, since the file dialog's callback runs outside it.
    private void DrawPackQuestion()
    {
        const string Id = "Pack already imported###packask";
        if (packAsk != null && !ImGui.IsPopupOpen(Id)) ImGui.OpenPopup(Id);
        if (!ImGui.BeginPopupModal(Id, ImGuiWindowFlags.AlwaysAutoResize)) return;

        if (packAsk is { } ask)
        {
            ImGui.TextUnformatted($"A pack named \"{ask.Name}\" is already imported.");
            ImGui.TextDisabled("Updating it keeps the images you turned off; its chances and body parts\n" +
                               "come from the pack again. Layers and shared styles using it keep working.");

            if (ImGui.Button("Update it"))
            {
                StartImport(ask.Pack, ask.Effect, replace: true);
                packAsk = null;
            }

            ImGui.SameLine();
            if (ImGui.Button("Import a copy"))
            {
                StartImport(ask.Pack, ask.Effect, replace: false);
                packAsk = null;
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel")) packAsk = null;
        }

        if (packAsk == null) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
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
        importEffect.Path = StickerPaths.Store(r.Folder);
        Changed();
    }

    /// Opens the file dialog on the folder the sticker path is in, or names,
    /// and writes the choice back into the path.
    private void PickSticker(CensorEffect e, bool folder)
    {
        var full = StickerPaths.Resolve(e.Path);
        var start = System.IO.Directory.Exists(full) ? full : System.IO.Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(start) || !System.IO.Directory.Exists(start)) start = null;

        void Done(bool ok, string path)
        {
            if (!ok || string.IsNullOrEmpty(path)) return;
            e.Path = StickerPaths.Store(path);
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
        if (ImGui.BeginCombo("Kind", KindLabels[(int)e.Kind]))
        {
            for (var k = 0; k < KindLabels.Length; k++)
            {
                if (ImGui.Selectable(KindLabels[k], k == (int)e.Kind))
                {
                    e.Kind = (EffectKind)k;
                    Changed();
                }

                Tip(KindAbout[k]);
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        Help(KindAbout[(int)e.Kind] + "\n\nSwitching kind keeps this layer's other settings.");

        if (e.Kind is not (EffectKind.Sticker or EffectKind.Text or EffectKind.Silhouette) ||
            e is { Kind: EffectKind.Text, Wall: true })
        {
            var shape = (int)e.Shape;
            if (ImGui.Combo("Layer shape", ref shape,
                            "Same as the region\0Circle\0Rounded square\0Square\0Silhouette (skin)\0" +
                            "Silhouette (whole body)\0"))
            {
                e.Shape = (LayerShape)shape;
                Changed();
            }

            ImGui.SameLine();
            Help("\"Same as the region\" uses the region's Shape. The others give just this layer its own outline.\n\n" +
                 "The silhouettes cut this layer to the body, from the equipped models: the skin under the " +
                 "region, or the whole character (hair and clothes included, once per character however " +
                 "many regions have it). They need \"Draw under the game's UI\" (Targets tab); without it, " +
                 "and while the models load, the layer is a rounded square. Cut to the skin, the layer stops at " +
                 "the region's outline (a circle for a silhouette region), with its size and feather; Soft " +
                 "edge softens the body's edge. Size and Feather don't apply to the whole body.");

            var cut = e.Shape is LayerShape.Silhouette or LayerShape.BodySilhouette ||
                      e.Shape == LayerShape.Region && cfg.Rules.Exists(r => r.Shape == RegionShape.Silhouette);
            if (cut)
            {
                if (ImGui.SliderFloat("Grow (px)", ref e.Grow, 0f, 8f, "%.1f")) Changed();
                ImGui.SameLine();
                Help("For silhouette shapes: pushes the cut out by this many pixels, covering for the posed " +
                     "model being a little off the real one.");
                Softness(e);
                if (!own.DrawUnderGameUi)
                    ImGui.TextDisabled("Silhouette shapes need \"Draw under the game's UI\" (Targets tab).");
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
                ImGui.SameLine();
                Help("How blurry. Dalamud's own default is 1.5.");
                if (ImGui.ColorEdit4("Tint", ref e.Tint)) Changed();
                ImGui.SameLine();
                Help("Colour laid over the blur; its alpha sets how strong. A blur can't be faded " +
                     "out, so this is how to make it lighter or darker.");
                if (ImGui.SliderFloat("Grain", ref e.Grain, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("Dalamud's built-in grain over the blur, hides banding. Its default is 0.17.");
                break;

            case EffectKind.Mosaic:
                if (ImGui.SliderFloat("Blur strength", ref e.BlurStrength, 4f, 16f)) Changed();
                ImGui.SameLine();
                Help("How blurry the image under the grid is.");
                if (ImGui.ColorEdit4("Tint", ref e.Tint)) Changed();
                ImGui.SameLine();
                Help("Colour laid over the blur; its alpha sets how strong.");
                if (ImGui.SliderFloat("Cell (px)", ref e.CellSize, 3f, 48f)) Changed();
                ImGui.SameLine();
                Help("Size of the grid's cells, in screen pixels.");
                if (ImGui.SliderFloat("Grid alpha", ref e.GridAlpha, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("How visible the grid lines are. 0 = none.");
                break;

            case EffectKind.Pixelate:
                if (ImGui.SliderFloat("Cell (px)", ref e.CellSize, 2f, 48f)) Changed();
                ImGui.SameLine();
                Help("Size of each block, in screen pixels. Big regions get bigger cells than asked for.");
                if (ImGui.Checkbox("Smooth", ref e.Smooth)) Changed();
                ImGui.SameLine();
                Help("Averages four points of each cell instead of taking one, so hair, lace and other " +
                     "fine detail doesn't flicker as the camera moves. Costs four times the drawing.");
                if (ImGui.Checkbox("Pin the grid to the body", ref e.PinGrid)) Changed();
                ImGui.SameLine();
                Help("The cells move and turn with the character instead of staying put on the screen, " +
                     "where they slide over a moving body.");
                Opacity(e);
                break;

            case EffectKind.Box:
                Colour(e, "Fill colour");
                Opacity(e);
                Outline(e, 12f);
                break;

            case EffectKind.Bars:
                Colour(e, "Colour of the bars");
                Opacity(e);
                if (ImGui.SliderInt("Bars", ref e.Count, 1, 12)) Changed();
                ImGui.SameLine();
                Help("How many stripes cross the region.");
                if (ImGui.SliderFloat("Thickness", ref e.Fill, 0.05f, 1f)) Changed();
                ImGui.SameLine();
                Help("Share of each bar's slot that is filled. 1 = solid.");
                Angle(e);
                break;

            case EffectKind.Sticker:
                if (ImGui.InputText("Image or folder", ref e.Path, 260)) Changed();
                ImGui.SameLine();
                Help("A PNG, JPG or GIF (animated ones play), or a folder of them: each character then " +
                     "gets one picked from it. When nothing loads, the region is filled with the colour below.\n\n" +
                     "Paths inside the plugin's settings folder, like imported packs, are kept relative to it " +
                     "(stickers/<pack>), so styles using them can be shared.");
                if (ImGui.Button("Pick image...")) PickSticker(e, folder: false);
                Tip("Choose one PNG, JPG or GIF.");
                ImGui.SameLine();
                if (ImGui.Button("Pick folder...")) PickSticker(e, folder: true);
                Tip("Choose a folder of images; Choose below decides which one shows.");
                ImGui.SameLine();
                using (ImRaii.Disabled(importTask != null))
                    if (ImGui.Button("Import .pstp...")) PickPack(e);
                ImGui.SameLine();
                Help("Unpacks a .pstp sticker pack into a folder of images in the plugin's settings " +
                     "folder and points this layer at it. Each sticker keeps its chance and the body " +
                     "parts it's meant for; set a region's Body part to use them. Imported packs are " +
                     "listed under Sticker packs in the Looks tab.");
                if (importEffect == e && importNote.Length > 0) ImGui.TextDisabled(importNote);
                var stickerPath = StickerPaths.Resolve(e.Path);
                if (e.Path.Length > 0 && !System.IO.File.Exists(stickerPath) && !System.IO.Directory.Exists(stickerPath))
                    ImGui.TextDisabled("Not found - falls back to the fill colour.");
                if (ImGui.ColorEdit4("Fill if missing", ref e.Color)) Changed();
                ImGui.SameLine();
                Help("Fills the region, fully opaque, whenever there's no image to show: the file is " +
                     "missing, can't be read, or is still loading. So the region is never left bare.");
                Opacity(e);
                if (ImGui.SliderFloat("Size", ref e.Scale, 0.2f, 2f)) Changed();
                ImGui.SameLine();
                Help("The sticker's width as a share of the region's width. Above 1 it reaches past " +
                     "the region.");
                if (ImGui.Checkbox("Keep proportions", ref e.KeepAspect)) Changed();
                ImGui.SameLine();
                Help("Keeps the image's own shape. Off: it's stretched to a square.");
                Angle(e);
                if (System.IO.Directory.Exists(stickerPath))
                {
                    DrawStickerGrid(stickerPath);
                    Cycle(e, "images in the folder");
                }
                Sync(e);
                break;

            case EffectKind.Noise:
                if (ImGui.ColorEdit4("Tint", ref e.Color)) Changed();
                ImGui.SameLine();
                Help("Colour the grain is multiplied by. White keeps it as it is.");
                Opacity(e);
                if (ImGui.SliderFloat("Grain (px)", ref e.GrainSize, 1f, 12f)) Changed();
                ImGui.SameLine();
                Help("Size of each grain dot, in screen pixels. Large regions get coarser grain than " +
                     "asked for.");
                if (ImGui.Checkbox("Monochrome", ref e.Monochrome)) Changed();
                ImGui.SameLine();
                Help("Grey grain. Off: coloured grain.");
                if (ImGui.SliderFloat("Updates / s", ref e.Speed, 0f, 60f)) Changed();
                ImGui.SameLine();
                Help("How often the grain changes. 0 = still.");
                Sync(e);
                break;

            case EffectKind.Text:
                DrawCaptions(e);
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
                Colour(e, "Colour of the text");
                Opacity(e);
                Outline(e, 6f);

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
                else
                {
                    if (ImGui.SliderFloat("Width", ref e.Scale, 0.2f, 2f)) Changed();
                    ImGui.SameLine();
                    Help("The text's width as a share of the region's width; it's sized to fit. It " +
                         "never gets taller than most of the region's height, so short lines can " +
                         "come out narrower.");
                }

                Angle(e);

                if (ImGui.Checkbox("Shadow", ref e.Shadow)) Changed();
                ImGui.SameLine();
                Help("A drop shadow behind the text, to keep it readable on any background.");
                if (e.Shadow)
                {
                    if (ImGui.ColorEdit4("Shadow colour", ref e.ShadowColor)) Changed();
                    if (ImGui.SliderFloat2("Shadow offset", ref e.ShadowOffset, -0.3f, 0.3f, "%.2f")) Changed();
                    ImGui.SameLine();
                    Help("Right and down, as a share of the text's height. It keeps falling the same " +
                         "way on screen when the text turns.");
                    if (ImGui.SliderFloat("Shadow softness", ref e.ShadowSoftness, 0f, 1f, "%.2f")) Changed();
                    ImGui.SameLine();
                    Help("0 = a crisp copy of the text, 1 = widely spread.");
                }
                break;

            case EffectKind.Silhouette:
                if (ImGui.Checkbox("Whole body", ref e.WholeBody)) Changed();
                ImGui.SameLine();
                Help("Fills the character's whole outline, hair and clothes included, instead of just " +
                     "the skin under the region. Drawn once per character, however many of their regions " +
                     "use this layer.");
                Colour(e, "Fill colour");
                Opacity(e);
                ImGui.SameLine();
                Help("Drawn under the game's UI, it's one even shade. As an overlay, where the body " +
                     "overlaps itself (an arm in front of the chest) it shows darker below 1, since each " +
                     "part is faded on its own.");
                if (ImGui.SliderFloat("Grow (px)", ref e.Grow, 0f, 8f, "%.1f")) Changed();
                ImGui.SameLine();
                Help("Pushes the shape out by this many pixels, closing hairline seams and covering " +
                     "for the posed model being a little off the real one.");
                Softness(e);
                if (!e.WholeBody && cfg.MeshCover == MeshCoverMode.Off)
                    ImGui.TextDisabled("Mesh cover is off, but this still reads the skin under the region.");
                break;

            case EffectKind.Glitch:
                Opacity(e);
                if (ImGui.SliderInt("Bands", ref e.Count, 1, 24)) Changed();
                ImGui.SameLine();
                Help("How many bands are drawn at a time.");
                if (ImGui.SliderFloat("Shift", ref e.Intensity, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("How far the bands can shift sideways. 1 = as far as the region's radius.");
                if (ImGui.SliderFloat("Updates / s", ref e.Speed, 0f, 60f)) Changed();
                ImGui.SameLine();
                Help("How often the bands jump to new places. 0 = still.");
                Sync(e);
                break;

            case EffectKind.Ascii:
                Cell(e, 4f, 32f, "Size of each character, in screen pixels.");
                Brightness(e, "the character it picks");
                InkOrImage(e, "characters");
                Backdrop(e);
                PinGrid(e);
                Opacity(e);
                break;

            case EffectKind.Halftone:
                Cell(e, 3f, 32f, "Distance between dots, in screen pixels.");
                if (ImGui.SliderFloat("Angle", ref e.Angle, -90f, 90f, "%.0f deg")) Changed();
                ImGui.SameLine();
                Help("Turns the dot grid; print uses 45.");
                Brightness(e, "the dot sizes");
                InkOrImage(e, "dots");
                Backdrop(e);
                PinGrid(e);
                Opacity(e);
                break;

            case EffectKind.Crystallize:
                Cell(e, 4f, 64f, "Rough size of each crystal, in screen pixels.");
                if (ImGui.SliderFloat("Seams", ref e.Seams, 0f, 1f)) Changed();
                ImGui.SameLine();
                Help("How dark the lines between crystals are. 0 = none.");
                PinGrid(e);
                Opacity(e);
                break;

            case EffectKind.Swirl:
                if (ImGui.SliderFloat("Twist", ref e.Twist, -3f, 3f, "%.2f turns")) Changed();
                ImGui.SameLine();
                Help("How far the middle is turned, in whole turns; the turn fades to none at the layer's " +
                     "edge. Negative turns the other way. Grow the layer for a wider swirl.");
                Opacity(e);
                break;

            case EffectKind.Frosted:
                if (ImGui.SliderFloat("Spread (px)", ref e.Spread, 1f, 48f, "%.0f")) Changed();
                ImGui.SameLine();
                Help("How far away each grain takes its colour from. Higher hides more.");
                Cell(e, 1f, 12f, "Size of each grain of the glass, in screen pixels.");
                if (ImGui.ColorEdit4("Frost", ref e.Frost)) Changed();
                ImGui.SameLine();
                Help("Colour laid over the glass; its alpha sets how strong.");
                Opacity(e);
                break;

            case EffectKind.Thermal:
                Cell(e, 1f, 32f, "Size of each block, in screen pixels. 1 = no blocks.");
                Brightness(e, "the heat colour");
                PinGrid(e);
                Opacity(e);
                break;

            case EffectKind.Sketch:
                if (ImGui.SliderFloat("Line width (px)", ref e.LineWidth, 0.5f, 8f, "%.1f")) Changed();
                ImGui.SameLine();
                Help("Thicker, rougher lines that leave out more of the fine detail.");
                if (ImGui.SliderFloat("Edge strength", ref e.EdgeGain, 0.5f, 10f, "%.1f")) Changed();
                ImGui.SameLine();
                Help("Higher draws fainter edges too.");
                if (ImGui.ColorEdit4("Ink", ref e.Ink)) Changed();
                Backdrop(e);
                Opacity(e);
                break;

            case EffectKind.Crt:
                Cell(e, 2f, 24f, "Size of each screen pixel, in game pixels.");
                if (ImGui.SliderFloat("Colour split (px)", ref e.Spread, 0f, 16f, "%.1f")) Changed();
                ImGui.SameLine();
                Help("How far red and blue slide apart.");
                PinGrid(e);
                Opacity(e);
                break;
        }
    }

    private void Cell(CensorEffect e, float min, float max, string help)
    {
        if (ImGui.SliderFloat("Cell (px)", ref e.CellSize, min, max, "%.0f")) Changed();
        ImGui.SameLine();
        Help(help);
    }

    private void Brightness(CensorEffect e, string what)
    {
        if (ImGui.SliderFloat("Brightness", ref e.Brightness, 0.5f, 4f, "%.2fx")) Changed();
        ImGui.SameLine();
        Help($"Brightens the image before it picks {what}. The game is mostly darker than mid-grey, " +
             "so above 1 uses more of the range.");
    }

    private void InkOrImage(CensorEffect e, string what)
    {
        if (ImGui.Checkbox("One ink colour", ref e.UseInk)) Changed();
        ImGui.SameLine();
        Help($"Draws the {what} in one colour instead of the image's own colours.");
        if (e.UseInk && ImGui.ColorEdit4("Ink", ref e.Ink)) Changed();
    }

    private void Backdrop(CensorEffect e)
    {
        if (ImGui.ColorEdit4("Background", ref e.Background)) Changed();
        ImGui.SameLine();
        Help("Behind the drawing. Lower its alpha to let the layers under this one show through.");
    }

    private void PinGrid(CensorEffect e)
    {
        if (ImGui.Checkbox("Pin the grid to the body", ref e.PinGrid)) Changed();
        ImGui.SameLine();
        Help("The cells move and turn with the character instead of staying put on the screen, " +
             "where they slide over a moving body.");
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
             "hidden behind something, off screen, or out of range.\n\n" +
             "Chances (from an imported pack, or set on a caption) make the random and one-pick modes " +
             "favour some options; the in-order modes go through every option. When the region has a " +
             "body part, options meant for other parts are left out.");

        if (e.Cycle is not (CycleMode.InOrder or CycleMode.Random)) return;

        if (ImGui.SliderFloat("Every", ref e.CycleSeconds, 0.2f, 30f, "%.1f s")) Changed();
        ImGui.SameLine();
        Help("How long each pick stays before the next.");
    }

    private void Sync(CensorEffect e)
    {
        if (ImGui.Checkbox("Same on every region", ref e.Sync)) Changed();
        ImGui.SameLine();
        Help("Every region using this layer shows the same pick and pattern at the same time, " +
             "e.g. both chest regions say the same thing. Off: each region and character chooses " +
             "on its own. The \"each time it's shown\" modes still count per region.");
    }

    private void Softness(CensorEffect e)
    {
        if (ImGui.SliderFloat("Soft edge (px)", ref e.Softness, 0f, EffectPainter.MaxSoftness, "%.1f")) Changed();
        ImGui.SameLine();
        Help("Fades the silhouette's edge out over this many pixels. 0 = a crisp edge, still smoothed " +
             "(anti-aliased). Needs \"Draw under the game's UI\".");
    }

    private void Opacity(CensorEffect e)
    {
        if (ImGui.SliderFloat("Opacity", ref e.Opacity, 0f, 1f)) Changed();
        ImGui.SameLine();
        Help("Fades the whole layer: 0 = invisible, 1 = solid. Faded layers let what's under them show.");
    }

    private void Colour(CensorEffect e, string what)
    {
        if (ImGui.ColorEdit4("Colour", ref e.Color)) Changed();
        ImGui.SameLine();
        Help($"{what}. Its alpha and Opacity both fade it.");
    }

    private void Outline(CensorEffect e, float max)
    {
        if (ImGui.SliderFloat("Outline (px)", ref e.OutlineWidth, 0f, max)) Changed();
        ImGui.SameLine();
        Help("A line around the edge, in pixels. 0 = none.");
        if (e.OutlineWidth > 0f && ImGui.ColorEdit4("Outline colour", ref e.OutlineColor)) Changed();
    }

    private void Angle(CensorEffect e)
    {
        if (ImGui.SliderFloat("Angle", ref e.Angle, -180f, 180f, "%.0f deg")) Changed();
        ImGui.SameLine();
        Help("Turns the layer, in degrees clockwise.");
        if (ImGui.Checkbox("Follow the body", ref e.FollowBody)) Changed();
        ImGui.SameLine();
        Help("Measure the angle from the character's left-right axis instead of the screen, so it " +
             "turns with them.");
    }
}
