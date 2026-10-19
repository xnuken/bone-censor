using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

internal sealed partial class ConfigWindow : Window
{
    private readonly Configuration cfg;
    private readonly Occlusion occlusion;
    private readonly MeshCover meshCover;
    private readonly EffectPainter painter;
    private readonly FrameCost cost;
    private readonly List<Blob> previewBlobs = new(1);
    private int addKind;
    private readonly Dictionary<string, BoneXf> browse = new(256, StringComparer.Ordinal);
    private string boneFilter = string.Empty;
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

    private static readonly (string Label, TargetFilter Value)[] FilterOptions =
    {
        ("Everyone",                             TargetFilter.Everyone),
        ("Everyone but me",                      TargetFilter.EveryoneButMe),
        ("Whitelist (only names below)",         TargetFilter.Whitelist),
        ("Blacklist (everyone but names below)", TargetFilter.Blacklist),
    };

    public ConfigWindow(Configuration cfg, Occlusion occlusion, MeshCover meshCover, EffectPainter painter,
                        FrameCost cost)
        : base("BoneCensor###bonecensor")
    {
        this.cfg = cfg;
        this.occlusion = occlusion;
        this.meshCover = meshCover;
        this.painter = painter;
        this.cost = cost;
        Size = new Vector2(600, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        PollFit();
        PollPick();
        PollImport();

        if (ImGui.Checkbox("Enabled", ref cfg.Enabled)) Changed();
        ImGui.SameLine();
        Help("Turns all censoring on or off. The server info bar entry does the same.");
        ImGui.SameLine();
        if (ImGui.Checkbox("Debug markers", ref cfg.DebugMarkers)) Changed();
        ImGui.SameLine();
        Help("Draws each region's bone and offset point on screen, to help place rules. The Debug " +
             "tab explains the colours.");

        if (ImGui.BeginTabBar("##tabs"))
        {
            DrawTabs();
            ImGui.EndTabBar();
        }

        // Sliders and drags report a change every frame while held; write the
        // file once the user lets go instead of ~60 times a second.
        if (dirty && !ImGui.IsAnyItemActive()) Flush();
        FlushStickerFolders();

        fileDialog.Draw();
        DrawPackQuestion();
    }

    public override void OnClose()
    {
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
        cfg.Save();
    }

    private void DrawTabs()
    {
        if (ImGui.BeginTabItem("Targets"))   { DrawTargets();     ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Rules"))     { DrawRules();       ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Style"))     { DrawStyle();       ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Coverage"))  { DrawCoverage();    ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Occlusion")) { DrawOcclusion();   ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Bodies"))    { DrawBodies();      ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Bones"))     { DrawBoneBrowser(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Debug"))     { DrawDebug();       ImGui.EndTabItem(); }
    }

    private static void Help(string text)
    {
        ImGui.TextDisabled("(?)");
        Tip(text);
    }

    /// Tooltip on the item just drawn, for controls too small for a (?).
    private static void Tip(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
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
