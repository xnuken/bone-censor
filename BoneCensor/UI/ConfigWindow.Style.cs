using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Looks tab and each rule's style: stacks, previews, sharing.
internal sealed partial class ConfigWindow
{
    // ================= style =================

    private const string ShapeNames = "Circle\0Rounded square\0Square\0Silhouette\0";
    private static readonly string[] KindLabels = { "Blur", "Mosaic", "Box", "Bars", "Sticker", "Noise", "Text", "Glitch", "Pixelate", "Silhouette",
                                                         "ASCII", "Halftone", "Crystallize", "Swirl", "Frosted glass",
                                                         "Thermal", "Sketch", "CRT" };

    /// Hover text for each kind, in KindLabels order.
    private static readonly string[] KindAbout =
    {
        "Blurs the game image behind the region.",
        "A blur with a grid of cells over it. It looks pixelated but doesn't move real pixels; " +
        "for that, use Pixelate.",
        "A solid fill, with an optional outline.",
        "Stripes across the region, like censor bars.",
        "An image or animated GIF, or one picked from a folder of them.",
        "Moving grain, like TV static.",
        "Captions, written once or repeated as a wall of rows.",
        "Colour-split bands that jump around. They don't move the real image, so put a blur under " +
        "this layer.",
        "Real pixelation: each cell is one colour taken from the game image. Plugin windows aren't " +
        "captured, so layers under this one don't show through it. Shows a blur until the first " +
        "frame is captured.",
        "The body's own shape filled in one colour: the skin under the region, or the whole " +
        "character. Comes from their equipped models; until those load, the region's outline is filled.",
        "The game image redrawn as text characters: each cell's brightness picks a denser or " +
        "lighter character, in the image's colours or one ink. " + ImageNote,
        "Newspaper-style dots: each cell of a turned grid has one dot, sized by how dark (ink) or " +
        "bright (image colours) it is. " + ImageNote,
        "Stained glass: the image broken into irregular crystals, each one colour, with dark seams. " +
        ImageNote,
        "Twists the image around the region's middle. On its own it hides less than a blur, " +
        "especially near the edge. " + ImageNote,
        "Rippled glass: every grain of the image is taken from a little way off, scattering " +
        "detail. " + ImageNote,
        "A heat camera: brightness mapped from black through purple and red to white, in cells. " +
        ImageNote,
        "Only the image's edges, drawn as lines on paper. Outlines still show shapes, so it's best " +
        "with coarse lines or small regions. " + ImageNote,
        "An old TV: big pixels, split colours, scanlines and a rolling bright band. " + ImageNote,
    };

    private const string ImageNote =
        "Drawn from the game image, so layers under this one don't show through (except through a " +
        "see-through background). Shows a blur until the first frame is captured, and pixelation " +
        "if the GPU path is off.";

    // Result of the last copy, paste or import, shown under the buttons.
    private string shareNote = string.Empty;
    private Guid? shareNoteRule;    // null = the Looks tab's

    // The last style deleted and where it was, for Undo. Rules keep the
    // deleted style's Id, so they link back to it when it returns.
    private (CensorStyle Style, int At)? deletedStyle;

    // What the Looks editor shows: a style by Id, the default stack
    // (Guid.Empty), or the sticker packs.
    private Guid selectedStyle;
    private bool showPacks;

    private void DrawStyle()
    {
        LockBanner(ControlAreas.Looks, "Styles");

        var locked = BeginLock(ControlAreas.Looks);
        if (ImGui.Button("New style"))
        {
            var st = CopyStyle(cfg.DefaultEffects, $"Style {cfg.Styles.Count + 1}");
            cfg.Styles.Add(st);
            Select(st.Id);
            Changed();
        }

        Tip("Adds a style, starting as a copy of the default one. Styles are effect stacks that regions " +
            "link to: change a style and every region using it changes with it.");

        ImGui.SameLine();
        DrawStyleSources();

        if (deletedStyle is { } ds)
        {
            if (ImGui.Button($"Undo delete: {ds.Style.Name}###undo-style"))
            {
                cfg.Styles.Insert(Math.Min(ds.At, cfg.Styles.Count), ds.Style);
                Select(ds.Style.Id);
                deletedStyle = null;
                Changed();
            }

            Tip("Brings the style back, and every region that used it goes back to using it.");
        }

        EndLock(locked);

        if (shareNoteRule == null && shareNote.Length > 0) ImGui.TextWrapped(shareNote);
        ImGui.Separator();

        if (selectedStyle != Guid.Empty && cfg.StyleById(selectedStyle) == null) selectedStyle = Guid.Empty;

        DrawStyleList();
        ImGui.SameLine();
        if (ImGui.BeginChild("##styleedit", Vector2.Zero, false))
            Pane(() =>
            {
                // Sticker packs are files, not settings, so they stay yours.
                if (showPacks)
                {
                    DrawPacks();
                    return;
                }

                var locked = BeginLock(ControlAreas.Looks);
                if (cfg.StyleById(selectedStyle) is { } st) DrawStyleEditor(st);
                else DrawDefaultStyle();
                EndLock(locked);
            });

        ImGui.EndChild();
    }

    private void Select(Guid style)
    {
        selectedStyle = style;
        showPacks = false;
    }

    private void DrawStyleList()
    {
        var labels = cfg.Styles.ConvertAll(st => $"{st.Name}  ({Uses(st.Id)})");
        if (ImGui.BeginChild("##stylelist", new Vector2(ListWidth(labels), 0f), true))
        {
            if (ImGui.Selectable($"Default  ({Uses(Guid.Empty)})###default", !showPacks && selectedStyle == Guid.Empty))
                Select(Guid.Empty);
            Tip("Used by regions with no style of their own. The number is how many regions use it.");

            for (var i = 0; i < cfg.Styles.Count; i++)
            {
                var st = cfg.Styles[i];
                ImGui.PushID(st.Id.ToString());
                if (ImGui.Selectable($"{labels[i]}###style", !showPacks && selectedStyle == st.Id)) Select(st.Id);
                if (ImGui.CalcTextSize(labels[i]).X > ImGui.GetItemRectSize().X)
                    Tip($"{st.Name} - used by {Uses(st.Id)} {(Uses(st.Id) == 1 ? "rule" : "rules")}");
                ImGui.PopID();
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextDisabled("Files");
            if (ImGui.Selectable("Sticker packs###packs", showPacks)) showPacks = true;
            Tip("The .pstp packs you've imported: open or delete them.");
        }

        ImGui.EndChild();
    }

    private void DrawDefaultStyle()
    {
        ImGui.PushID("style-default");
        ImGui.TextUnformatted("Default");
        ImGui.TextDisabled("Used by regions with no style of their own, and when a style is deleted.");
        CopyButton("Default", cfg.DefaultEffects);
        Heading("Layers");
        DrawEffectStack(cfg.DefaultEffects, RegionShape.Circle);
        ImGui.PopID();
    }

    private void DrawStyleEditor(CensorStyle st)
    {
        ImGui.PushID(st.Id.ToString());
        if (ImGui.InputText("Name", ref st.Name, 64)) Changed();

        if (ImGui.Button("Duplicate"))
        {
            var copy = CopyStyle(st.Effects, $"{st.Name} copy");
            cfg.Styles.Add(copy);
            Select(copy.Id);
            Changed();
        }

        Tip("Adds a copy of this style. Regions stay linked to this one.");
        ImGui.SameLine();
        if (ImGui.Button("Delete"))
        {
            deletedStyle = (st, cfg.Styles.IndexOf(st));
            cfg.Styles.Remove(st);
            Select(Guid.Empty);
            Changed();
        }

        Tip("Regions using a deleted style go back to the default. An Undo button appears at the top.");
        ImGui.SameLine();
        CopyButton(st.Name, st.Effects);

        Heading("Layers");
        DrawEffectStack(st.Effects, RegionShape.Circle);
        ImGui.PopID();
    }

    // Imported packs on disk, re-listed every couple of seconds while shown.
    private List<StickerPack.Installed> packs = new();
    private long packsListedAt = long.MinValue;
    private string packNote = string.Empty;

    private void DrawPacks()
    {
        ImGui.TextUnformatted("Sticker packs");
        var root = StickerPaths.PacksRoot;
        var now = Environment.TickCount64;
        if (now - packsListedAt > 2000)
        {
            try { packs = StickerPack.List(root); }
            catch (Exception ex) { packs = new(); packNote = $"Can't list packs: {ex.Message}"; }
            packsListedAt = now;
        }

        ImGui.TextDisabled("Packs imported with a sticker layer's \"Import .pstp...\" button.");
        if (ImGui.SmallButton("Open packs folder")) OpenFolder(root);
        Tip(root);

        if (packs.Count == 0) ImGui.TextDisabled("No packs imported yet.");

        string? delete = null;
        foreach (var pack in packs)
        {
            ImGui.PushID(pack.Folder);
            var uses = StickerUses(pack.Folder);
            ImGui.TextUnformatted($"{pack.Name} - {pack.Images} images, {pack.Bytes / (1024f * 1024f):0.#} MB, " +
                                  (uses == 1 ? "1 layer uses it" : $"{uses} layers use it"));
            ImGui.SameLine();
            if (ImGui.SmallButton("Open")) OpenFolder(pack.Folder);
            ImGui.SameLine();

            var ctrl = ImGui.GetIO().KeyCtrl;
            if (!ctrl) ImGui.BeginDisabled();
            if (ImGui.SmallButton("Delete")) delete = pack.Folder;
            if (!ctrl) ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                WrappedTooltip("Hold Ctrl and click to delete this pack's folder for good. Layers using " +
                                 "it fall back to their fill colour.");
            ImGui.PopID();
        }

        if (delete != null)
        {
            try
            {
                StickerPack.Delete(delete, root);
                packNote = $"Deleted {System.IO.Path.GetFileName(delete)}.";
            }
            catch (Exception ex)
            {
                packNote = $"Couldn't delete: {ex.Message}";
                Svc.Log.Warning(ex, "[BoneCensor] Deleting a sticker pack failed");
            }

            packsListedAt = long.MinValue;
        }

        if (packNote.Length > 0) ImGui.TextWrapped(packNote);
    }

    /// Sticker layers anywhere in the settings that show `folder`.
    private int StickerUses(string folder)
    {
        var full = System.IO.Path.GetFullPath(folder);
        var n = 0;
        void Count(List<CensorEffect> stack)
        {
            foreach (var e in stack)
                if (e.Kind == EffectKind.Sticker && e.Path.Length > 0 &&
                    string.Equals(System.IO.Path.GetFullPath(StickerPaths.Resolve(e.Path)).TrimEnd('/', '\\'),
                                  full.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
                    n++;
        }

        Count(cfg.DefaultEffects);
        foreach (var st in cfg.Styles) Count(st.Effects);
        foreach (var r in cfg.Rules) Count(r.Effects);
        return n;
    }

    private void OpenFolder(string folder)
    {
        try
        {
            System.IO.Directory.CreateDirectory(folder);
            Dalamud.Utility.Util.OpenLink(folder);
        }
        catch (Exception ex)
        {
            packNote = $"Couldn't open the folder: {ex.Message}";
        }
    }

    /// Where new styles come from besides "New style": the clipboard and
    /// the ready-made ones.
    private void DrawStyleSources()
    {
        if (ImGui.Button("Import from clipboard"))
        {
            if (StyleShare.TryImport(ImGui.GetClipboardText(), out var st, out var error))
            {
                cfg.Styles.Add(st);
                Select(st.Id);
                Note($"Imported \"{st.Name}\" ({st.Effects.Count} layers).");
                Changed();
            }
            else
            {
                Note($"Couldn't import: {error}.");
            }
        }

        Tip("Adds a style someone copied with \"Copy to clipboard\". Sticker images aren't part of " +
            "it: a sticker layer keeps the file path it had, which only works if you have the same file " +
            "or imported the same pack.");

        ImGui.SameLine();
        if (ImGui.Button("Ready-made styles...")) ImGui.OpenPopup("##presets");
        Tip("Adds one of the styles that come with BoneCensor to your styles. No region changes until you " +
            "link it to the style. Hover one in the list for what it does.");
        if (!ImGui.BeginPopup("##presets")) return;

        foreach (var preset in StylePresets.All)
        {
            if (ImGui.Selectable(preset.Name))
            {
                var added = new CensorStyle { Name = preset.Name, Effects = preset.Make() };
                cfg.Styles.Add(added);
                Select(added.Id);
                Note($"Added \"{preset.Name}\". Link regions to it from the Regions tab, under Look.");
                Changed();
            }

            Tip(preset.About);
        }

        ImGui.EndPopup();
    }

    private void Note(string note, Guid? rule = null)
    {
        shareNote = note;
        shareNoteRule = rule;
    }

    private void CopyButton(string name, List<CensorEffect> effects)
    {
        var copy = ImGui.Button("Copy to clipboard");
        Tip("Copies this style as text, to share it or keep a backup. \"Import from clipboard\" reads it back.");
        if (!copy) return;
        ImGui.SetClipboardText(StyleShare.Export(name, effects));
        Note($"Copied \"{name}\". Paste it anywhere to share it or keep it as a backup. Sticker layers " +
             "include their file path: imported packs as a path inside the plugin's folder, which works " +
             "for anyone who imported the same pack; other files as a full path, which only works on " +
             "your PC and can show your Windows user name.");
    }

    private int Uses(Guid style)
    {
        var n = 0;
        foreach (var r in cfg.Rules)
            if (r.Effects.Count == 0 && (style == Guid.Empty ? cfg.StyleById(r.StyleId) == null : r.StyleId == style))
                n++;
        return n;
    }

    private static CensorStyle CopyStyle(List<CensorEffect> from, string name)
    {
        var st = new CensorStyle { Name = name };
        foreach (var e in from) st.Effects.Add(e.Clone());
        return st;
    }

    /// Default, a named style, or this rule's own stack.
    private void DrawRuleStyle(CensorRule rule)
    {
        var linked = cfg.StyleById(rule.StyleId);
        var current = rule.Effects.Count > 0 ? "Custom (this region only)" : linked?.Name ?? "Default";

        if (ImGui.BeginCombo("Style", current))
        {
            if (ImGui.Selectable("Default", rule.Effects.Count == 0 && linked == null))
            {
                rule.Effects.Clear();
                rule.StyleId = Guid.Empty;
                Changed();
            }

            foreach (var st in cfg.Styles)
            {
                ImGui.PushID(st.Id.ToString());
                if (ImGui.Selectable(st.Name, rule.Effects.Count == 0 && linked == st))
                {
                    rule.Effects.Clear();
                    rule.StyleId = st.Id;
                    Changed();
                }

                ImGui.PopID();
            }

            if (ImGui.Selectable("Custom (this region only)", rule.Effects.Count > 0) && rule.Effects.Count == 0)
            {
                // Starts from what the rule looks like now.
                foreach (var e in cfg.EffectsFor(rule)) rule.Effects.Add(e.Clone());
                if (rule.Effects.Count == 0) rule.Effects.Add(new CensorEffect());
                rule.StyleId = Guid.Empty;
                Changed();
            }

            ImGui.EndCombo();
        }

        Tip("Link the region to a style so it changes with every other region on that style, or pick " +
             "Custom to give this region layers of its own. Styles are edited in the Looks tab.");

        if (rule.Effects.Count > 0)
        {
            if (ImGui.Button("Save as a new style"))
            {
                var st = CopyStyle(rule.Effects, rule.Name);
                cfg.Styles.Add(st);
                rule.Effects.Clear();
                rule.StyleId = st.Id;
                Changed();
            }

            Tip("Turns these layers into a named style and links this region to it, so other regions can use it too.");

            if (ImGui.Button("Copy layers"))
            {
                ImGui.SetClipboardText(StyleShare.Export(rule.Name, rule.Effects));
                Note("Copied this region's layers.", rule.Id);
            }

            ImGui.SameLine();
            if (ImGui.Button("Paste layers"))
            {
                if (StyleShare.TryImport(ImGui.GetClipboardText(), out var pasted, out var error))
                {
                    rule.Effects.Clear();
                    rule.Effects.AddRange(pasted.Effects);
                    Note($"Pasted {pasted.Effects.Count} layers.", rule.Id);
                    Changed();
                }
                else
                {
                    Note($"Couldn't paste: {error}.", rule.Id);
                }
            }

            Tip("Copy and paste work with the same text as the Looks tab's copy and import, so a " +
                 "style can become one region's own layers and back.");
            if (shareNoteRule == rule.Id && shareNote.Length > 0) ImGui.TextWrapped(shareNote);

            DrawEffectStack(rule.Effects, rule.Shape);
        }
        else
        {
            ImGui.TextDisabled("Edit this style in the Looks tab. Preview with this region's shape:");
            DrawPreview(cfg.EffectsFor(rule), rule.Shape);
        }
    }

    /// Edits one stack in place: add, remove, reorder, toggle and tune layers,
    /// with a live preview painted the same way the renderer paints regions.
    private void DrawEffectStack(List<CensorEffect> stack, RegionShape shape)
    {
        DrawPreview(stack, shape);

        int? remove = null, up = null, down = null;

        // Each layer's row is a table of its own, so the layer's settings can
        // go under it at full width; the fixed columns line the rows up.
        var width = MathF.Min(ImGui.GetContentRegionAvail().X, ImGui.CalcItemWidth() + Px(180f));
        for (var i = 0; i < stack.Count; i++)
        {
            var e = stack[i];
            ImGui.PushID($"fx{i}");

            var open = false;
            if (ImGui.BeginTable("##layer", 3, ImGuiTableFlags.SizingFixedFit, new Vector2(width, 0f)))
            {
                ImGui.TableSetupColumn("##name", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##move", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                if (ImGui.Checkbox("##on", ref e.Enabled)) Changed();
                Tip(e.Enabled ? "On - click to turn this layer off" : "Off - click to turn it on. Off layers aren't drawn.");
                ImGui.SameLine();
                if (!e.Enabled) ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
                open = ImGui.TreeNodeEx($"{i + 1}. {KindLabels[(int)e.Kind]}###node",
                                        ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth |
                                        ImGuiTreeNodeFlags.FramePadding);
                if (!e.Enabled) ImGui.PopStyleColor();
                Tip(KindAbout[(int)e.Kind]);

                ImGui.TableNextColumn();
                if (i == 0) ImGui.BeginDisabled();
                if (ImGui.ArrowButton("##up", ImGuiDir.Up)) up = i;
                if (i == 0) ImGui.EndDisabled();
                Tip("Move up: drawn earlier, under the layers below it.");

                ImGui.SameLine();
                if (i == stack.Count - 1) ImGui.BeginDisabled();
                if (ImGui.ArrowButton("##down", ImGuiDir.Down)) down = i;
                if (i == stack.Count - 1) ImGui.EndDisabled();
                Tip("Move down: drawn later, over the layers above it.");

                ImGui.TableNextColumn();
                ImGui.Dummy(new Vector2(Px(8f), 0f));
                ImGui.SameLine();
                if (ImGui.Button("Remove")) remove = i;

                ImGui.EndTable();
            }

            if (open)
            {
                ImGui.Indent();
                DrawEffect(e);
                ImGui.Unindent();
                ImGui.Spacing();
            }

            ImGui.PopID();
        }

        if (remove is { } r) { stack.RemoveAt(r); Changed(); }
        if (up is { } u) { (stack[u - 1], stack[u]) = (stack[u], stack[u - 1]); Changed(); }
        if (down is { } d) { (stack[d + 1], stack[d]) = (stack[d], stack[d + 1]); Changed(); }

        ImGui.Spacing();
        if (ImGui.Button("Add layer...")) ImGui.OpenPopup("##addlayer");
        Tip("Adds a layer at the end of the list, so it's drawn over the others.");
        if (ImGui.BeginPopup("##addlayer"))
        {
            for (var k = 0; k < KindLabels.Length; k++)
            {
                if (ImGui.Selectable(KindLabels[k]))
                {
                    stack.Add(CensorEffect.Create((EffectKind)k));
                    Changed();
                }

                Tip(KindAbout[k]);
            }

            ImGui.EndPopup();
        }

        if (stack.Count == 0 || !stack.Exists(e => e.Enabled))
            ImGui.TextDisabled("No layers on: regions fall back to a plain blur, so nothing is left uncovered.");
    }

    private void DrawPreview(List<CensorEffect> stack, RegionShape shape)
    {
        const float Size = 110f;
        var at = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Size * 2f + 16f, Size));

        // A checker behind the right swatch shows what the layers let through.
        var dl = ImGui.GetWindowDrawList();
        var right = at + new Vector2(Size + 16f, 0f);
        const float Check = 11f;
        for (var y = 0; y < (int)(Size / Check); y++)
        for (var x = 0; x < (int)(Size / Check); x++)
        {
            var col = ((x + y) & 1) == 0 ? 0xFFD0D0D0u : 0xFF404040u;
            var p = right + new Vector2(x * Check, y * Check);
            dl.AddRectFilled(p, p + new Vector2(Check), col);
        }

        foreach (var origin in new[] { at, right })
        {
            var c = origin + new Vector2(Size * 0.5f);
            previewBlobs.Clear();
            previewBlobs.Add(Blob.Of(c, Size * 0.5f - 2f, shape));
            painter.Paint(dl, previewBlobs, new PaintTarget(c, Size * 0.5f - 2f, 0f, 7), stack);
        }
    }
}
