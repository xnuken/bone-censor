using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

internal sealed partial class ConfigWindow : Window
{
    // What the tabs edit: the settings themselves (own), or while a profile
    // is being edited, a copy holding that profile, so editing it doesn't
    // change what's censored now.
    private readonly Configuration own;
    private Configuration cfg;
    private Profile? editing;
    private readonly Occlusion occlusion;
    private readonly MeshCover meshCover;
    private readonly AutoFit autoFit;
    private readonly Genitals genitals;
    private readonly MoodlesIpc moodles;
    private readonly MoodleWatch moodleWatch;
    private readonly MoodleStats moodleStats;
    private readonly EffectPainter painter;
    private readonly CensorRenderer renderer;
    private readonly FrameCost cost;
    private readonly LiveControl live;
    private readonly List<Blob> previewBlobs = new(1);
    private readonly Dictionary<string, BoneXf> browse = new(256, StringComparer.Ordinal);
    private string boneFilter = string.Empty;

    // The bone picker window, the bones it last read, and the bone chosen in
    // the Debug tab's bone list (ringed in the picker).
    private readonly SkeletonView skeletonView = new();
    private readonly BonePickerWindow picker;
    private string labBone = string.Empty;

    /// The bone picker, for the plugin's window system.
    public Window Picker => picker;
    private string nameInput = string.Empty;
    private readonly FileDialogManager fileDialog = new();

    // Unpacking a .pstp runs in the background; the folder it lands in is
    // written into importEffect's path.
    private Task<StickerPack.Result>? importTask;
    private CensorEffect? importEffect;
    private string importNote = string.Empty;
    private (string Pack, CensorEffect Effect, string Name)? packAsk;

    // Last caption import, and the lines it replaced so it can be undone.
    private CensorEffect? captionEffect;
    private string captionNote = string.Empty;
    private (string Text, string Off, string Meta)? captionUndo;

    // Caption being typed, and the text layer shown as a plain text box.
    private string captionInput = string.Empty;
    private CensorEffect? captionsAsText;

    // Auto-fit runs in the background; the result is applied to whichever rule
    // has fitRule's Id once it lands.
    private Task<MeshExtents.FitResult>? fitTask;
    private Guid fitRule;
    private string fitKey = string.Empty;
    private string? fitPlayer;
    private string fitNote = string.Empty;
    private string fitDetail = string.Empty;

    // Picking a surface anchor: armed for one rule and one character, fired
    // by the next left click that lands on the game rather than on ImGui.
    private Guid? pickRule;
    private ulong pickTarget;
    private Guid pickNoteRule;
    private string pickNote = string.Empty;

    private bool dirty;

    private readonly ThemeFonts? themeFonts;
    private string activeTab = "Scope";

    /// For the UI preview tool (BoneCensor.UiPreview), which draws each page
    /// to a picture outside the game: the tab to show, and the sub-tab (by
    /// its visible name) to open in it.
    internal string ActiveTab { get => activeTab; set => activeTab = value; }
    internal static string? PreviewSubTab { get; set; }

    /// Sub-tabs drawn since the preview tool last cleared this; null in the game.
    internal static List<string>? PreviewSeen { get; set; }

    /// The tabs there are now, for the UI preview tool.
    internal IReadOnlyList<string> TabNames => BuildTabs().ConvertAll(t => t.Name);

    /// Whether a sub-tab should be opened this frame: only for the preview.
    private static ImGuiTabItemFlags PreviewFlags(string label)
    {
        if (PreviewSeen == null) return ImGuiTabItemFlags.None;
        var at = label.IndexOf("##", StringComparison.Ordinal);
        var name = at < 0 ? label : label[..at];
        if (!PreviewSeen.Contains(name)) PreviewSeen.Add(name);
        return name == PreviewSubTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
    }

    private static readonly (string Label, TargetFilter Value)[] FilterOptions =
    {
        ("Everyone",                             TargetFilter.Everyone),
        ("Everyone but me",                      TargetFilter.EveryoneButMe),
        ("Whitelist (only names below)",         TargetFilter.Whitelist),
        ("Blacklist (everyone but names below)", TargetFilter.Blacklist),
    };

    public ConfigWindow(Configuration cfg, Occlusion occlusion, MeshCover meshCover, AutoFit autoFit, Genitals genitals,
                        MoodlesIpc moodles, MoodleWatch moodleWatch, MoodleStats moodleStats, EffectPainter painter,
                        FrameCost cost, CensorRenderer renderer, LiveControl live, ThemeFonts? themeFonts)
        : base("BoneCensor###bonecensor")
    {
        own = this.cfg = cfg;
        this.occlusion = occlusion;
        this.meshCover = meshCover;
        this.autoFit = autoFit;
        this.genitals = genitals;
        this.moodles = moodles;
        this.moodleWatch = moodleWatch;
        this.moodleStats = moodleStats;
        this.painter = painter;
        this.cost = cost;
        this.renderer = renderer;
        this.live = live;
        this.themeFonts = themeFonts;
        picker = new BonePickerWindow(this);
        Size = new Vector2(860, 720);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(560, 420), MaximumSize = new Vector2(float.MaxValue) };
    }

    public override void Draw()
    {
        // The theme's padding applies to the contents only; see ThemeStyle.
        ThemeStyle.PushContent();
        try
        {
            DrawContents();
        }
        finally
        {
            ThemeStyle.PopContent();
        }
    }

    private void DrawContents()
    {
        Ui.Fonts = themeFonts;
        Reveal.Mode = own.Reveal;
        PollFit();
        PollPick();
        PollImport();

        DrawTopBar();

        if (editing != null) DrawEditingBar();

        DrawTabs();

        // Sliders and drags report a change every frame while held; write the
        // file once the user lets go instead of ~60 times a second.
        if (dirty && !ImGui.IsAnyItemActive()) Flush();
        FlushStickerFolders();

        fileDialog.Draw();
        DrawPackQuestion();
        DrawMoodleNotices();
        DrawAiNotice();
    }

    public override void OnClose()
    {
        StopEditing();
        pickRule = null;
        fileDialog.Reset();
        packAsk = null;
        Flush();
        FlushStickerFolders();
    }

    private void Changed() => dirty = true;

    private void Flush()
    {
        if (!dirty) return;
        dirty = false;
        if (editing != null) Profiles.Store(editing, cfg);
        own.Save();

        // Codes come from the settings or a profile; only a change to the
        // one they come from needs sending.
        if (own.Control.SendProfile == (editing?.Id ?? Guid.Empty))
            live.SettingsChanged(MyKey(make: false), people);
    }

    /// On/off, what censoring is doing right now, profiles, and at the right
    /// the Advanced switch. The window's title bar already gives its name.
    private void DrawTopBar()
    {
        var short_ = ImGui.GetContentRegionAvail().X < 520f * ImGuiHelpers.GlobalScale;
        var text = (own.Enabled, short_) switch
        {
            (true, true) => "Live",
            (false, true) => "Off",
            (true, false) => "Censoring live",
            (false, false) => "Censoring off",
        };
        if (Ui.Pill("power", own.Enabled, text))
        {
            own.Enabled = !own.Enabled;
            Changed();
        }

        Tip("Turns all censoring on or off. The server info bar entry does the same.");

        // The pill already says when censoring is off.
        if (own.Enabled)
        {
            ImGui.SameLine();
            var (status, colour, why) = Status();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(colour, status);
            if (why.Length > 0) Tip(why);
        }

        DrawProfileSwitch();

        // The Advanced switch sits at the right edge.
        const string Label = "Advanced settings";
        var style = ImGui.GetStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var width = 34f * scale + style.ItemInnerSpacing.X + ImGui.CalcTextSize(Label).X;
        var right = ImGui.GetWindowContentRegionMax().X - width;
        // Too narrow for them at the right: they go on a line of their own.
        if (right > ImGui.GetCursorPosX() + style.ItemSpacing.X) ImGui.SameLine(right);
        if (Ui.Switch(Label, ref own.ShowAdvanced)) Changed();
        Tip("Shows the settings most setups never need: offset spaces and mirroring, mesh cover and " +
            "occlusion tuning, auto-fit tuning and logging. Hidden settings keep working as set.");

        ImGui.Spacing();
    }

    /// What censoring is doing, beside the on/off pill (which already says
    /// it's on): quiet when all is well, in the warning colour when it's on
    /// but covering nothing, with why on hover.
    private (string Text, Vector4 Colour, string Why) Status()
    {
        var p = ThemeStyle.P;
        var grey = ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled];
        if (!own.Enabled) return ("Off", grey, "");

        var paused = renderer.Paused;
        if (paused.Length > 0) return ($"Paused: {paused}", p.Warn, "");
        if (!own.Rules.Exists(r => r.Enabled))
            return ("No regions are turned on", p.Warn, "Tick a region in the Regions tab to censor anything.");

        var s = cost.Last;
        if (s.Frames == 0) return ("Waiting for the game...", grey, "");

        var chars = (int)Math.Round(s.Characters);
        var regions = (int)Math.Round(s.Regions);
        if (chars == 0) return ("Nobody in range right now", grey, "");

        var who = $"{chars} {(chars == 1 ? "character" : "characters")}";
        if (regions == 0)
            return ($"{who}, nothing covered", p.Warn,
                    "Censoring is on and someone is in range, but no region is being drawn on them. Usually that's " +
                    "right: the region is covered by clothing, hidden from view, or for a body part, body type or " +
                    "genitals they don't have. Show markers in the Regions tab says why for each one.");

        return ($"{who}, {regions} {(regions == 1 ? "region" : "regions")}", p.Paper2, "");
    }

    /// The tabs: a strip across the top, the page's title and its settings below.
    private void DrawTabs()
    {
        var tabs = BuildTabs();
        var names = new string[tabs.Count];
        for (var i = 0; i < names.Length; i++) names[i] = tabs[i].Name;
        if (Array.IndexOf(names, activeTab) < 0) activeTab = names[0];

        if (Ui.TabStrip(names, ref activeTab)) Reveal.Restart();
        ImGui.Spacing();
        DrawPageHeader(activeTab);
        foreach (var (name, draw) in tabs)
            if (name == activeTab)
                Pane(draw);
    }

    private List<(string Name, Action Draw)> BuildTabs()
    {
        // A profile has only these parts.
        if (editing != null)
        {
            return new List<(string, Action)>
            {
                ("Scope", () =>
                {
                    DrawTargets();
                    Heading("Bodies");
                    DrawBodies();
                }),
                ("Regions", DrawRules),
                ("Looks", DrawStyle),
            };
        }

        return new List<(string, Action)>
        {
            ("Scope", () =>
            {
                LockBanner(ControlAreas.Who, "Who is censored");
                DrawTargets();
                Heading("Bodies");
                var locked = BeginLock(ControlAreas.Who);
                DrawBodies();
                EndLock(locked);
            }),
            ("Regions", DrawRules),
            ("Looks", DrawStyle),
            ("Accuracy", () => SubTabs("##accuracy", ("Mesh cover", DrawCoverage), ("Occlusion", DrawOcclusion), ("Auto-fit", DrawAutoFit))),
            ("Control", DrawControl),
            ("Profiles", DrawProfiles),
            ("Settings", DrawSettings),
            ("Debug", DrawDebug),
        };
    }

    private void SubTabs(string id, params (string Name, Action Draw)[] tabs)
    {
        if (!ImGui.BeginTabBar(id)) return;
        foreach (var (name, draw) in tabs)
        {
            if (!ImGui.BeginTabItem(name, PreviewFlags(name))) continue;
            ImGui.Spacing();
            draw();
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    /// Draws `draw` with the window's usual control width: most of the space,
    /// leaving room for labels, but never sprawling across a wide window.
    /// Each child window needs its own, since widths don't carry into them.
    private static void Pane(Action draw)
    {
        ImGui.PushItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X * 0.55f, Px(340f)));
        try { draw(); }
        finally { ImGui.PopItemWidth(); }
    }

    /// `px` design pixels in screen pixels, at Dalamud's UI scale, the way
    /// the font is scaled. Fixed widths that skip this clip their text.
    private static float Px(float px) => px * ImGuiHelpers.GlobalScale;

    /// Greyed text that wraps at the window edge instead of running past it.
    private static void DisabledWrapped(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    /// A colour as a swatch that opens a picker (with exact values in it),
    /// instead of a row of number boxes.
    private static bool ColourEdit(string label, ref Vector4 colour)
        => ImGui.ColorEdit4(label, ref colour,
                            ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf);

    /// A caution about the setting above, wrapped, in the theme's warning colour.
    private static void Warning(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ThemeStyle.P.Warn);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    /// A label for a row of controls with none of their own (Ui.Segmented,
    /// a row of checkboxes), in the column ImGui puts its labels in: the
    /// control width on from where the row started (`rowStart`, the cursor's
    /// X before the row). Just after the row when it runs past that column.
    private static void SideLabel(string text, float rowStart)
    {
        var column = rowStart + ImGui.CalcItemWidth() + ImGui.GetStyle().ItemInnerSpacing.X;
        ImGui.SameLine();
        if (ImGui.GetCursorPosX() < column) ImGui.SameLine(column);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
    }

    /// A line or two about the page or sub-page, in the page's quieter text
    /// colour, before its settings.
    /// Greyed-out text, as TextDisabled, but wrapped at the window's edge:
    /// for hints and notes, which can be wider than the window.
    private static void Dim(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    private static void PageNote(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ThemeStyle.P.Paper2);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
        ImGui.Spacing();
    }

    /// A section title with a line beside it.
    private static void Heading(string title) => Ui.Heading(title);

    private bool Advanced => own.ShowAdvanced;

    /// Says that a section has more settings behind the Advanced switch.
    private void MoreInAdvanced()
    {
        if (!Advanced) Dim("More settings here with \"Advanced settings\" on (top right).");
    }

    /// Combo labels, in GenitalFilter order.
    private const string GenitalFilterNames = "Anything\0A penis\0A vagina\0";

    private static string GenitalNames(Genitalia g) => g switch
    {
        Genitalia.Penis  => "penis",
        Genitalia.Vagina => "vagina",
        Genitalia.Penis | Genitalia.Vagina => "penis and vagina",
        _ => "no genitals",
    };

    // The item the pointer has rested on, and since when, for Tip's delay.
    private static Vector2 tipItem;
    private static double tipSince;
    private static int tipFrame;

    /// The help for the item just drawn, shown once the pointer rests on it
    /// (label included) for a moment. Not while it's being dragged or typed
    /// in, and also on a greyed-out item, so a locked setting still explains
    /// itself. Settings carry their help this way instead of a (?) each.
    private static void Tip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive()) return;

        // The bindings have no hover delay flags, so time it here: the same
        // item, hovered in consecutive frames.
        var at = ImGui.GetItemRectMin();
        var frame = ImGui.GetFrameCount();
        var now = ImGui.GetTime();
        if (at != tipItem || frame - tipFrame > 1)
        {
            tipItem = at;
            tipSince = now;
        }

        tipFrame = frame;
        if (now - tipSince >= TipDelay) WrappedTooltip(text + ResetHint());
    }

    private const double TipDelay = 0.35;

    /// A tooltip that wraps at about 35 characters' width of the current
    /// font, instead of one line as long as its text.
    private static void WrappedTooltip(string text)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 35f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static void Row(string label, int value) => Row(label, value.ToString());

    private static void Row(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }
}
