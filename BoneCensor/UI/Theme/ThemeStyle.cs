using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace BoneCensor;

/// Lays a palette over ImGui's style for the settings window: its colours, the
/// roundness and the padding. Pushed in the window's PreDraw and popped in its
/// PostDraw, so nothing outside the window changes.
///
/// The padding is pushed separately, inside Draw (PushContent/PopContent), so
/// the title bar is laid out with Dalamud's own. ImGui puts its close and
/// collapse buttons FramePadding.X in from the right, while Dalamud places its
/// title bar buttons (the ≡ options menu) as if that were ItemInnerSpacing.X;
/// with a wider FramePadding they overlapped.
internal static class ThemeStyle
{
    private static readonly Vector2 FramePadding = new(9f, 4f);

    private static int colours;
    private static int vars;
    private static bool contentPushed;

    /// The palette in use, for the widgets that draw themselves.
    public static Palette P { get; private set; } = Palette.Redaction;

    private static Vector4 Alpha(Vector4 c, float a) => c with { W = a };

    private static Vector4 Mix(Vector4 a, Vector4 b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, 1f);

    private static void C(ImGuiCol idx, Vector4 c)
    {
        ImGui.PushStyleColor(idx, c);
        colours++;
    }

    private static void V(ImGuiStyleVar idx, float v)
    {
        ImGui.PushStyleVar(idx, v * ImGuiHelpers.GlobalScale);
        vars++;
    }

    private static void V(ImGuiStyleVar idx, Vector2 v)
    {
        ImGui.PushStyleVar(idx, v * ImGuiHelpers.GlobalScale);
        vars++;
    }

    public static void Push(Palette p)
    {
        P = p;
        colours = vars = 0;

        C(ImGuiCol.Text, p.Paper);
        C(ImGuiCol.TextDisabled, Mix(p.Paper2, p.Ink1, 0.1f));
        C(ImGuiCol.WindowBg, p.Ink1);
        C(ImGuiCol.ChildBg, Alpha(p.Ink1, 0f));
        C(ImGuiCol.PopupBg, p.Ink2);
        C(ImGuiCol.Border, p.Line);
        C(ImGuiCol.BorderShadow, Alpha(p.Ink, 0f));
        C(ImGuiCol.FrameBg, p.Ink);
        C(ImGuiCol.FrameBgHovered, Mix(p.Ink, p.Paper, 0.06f));
        C(ImGuiCol.FrameBgActive, Mix(p.Ink, p.Paper, 0.10f));
        C(ImGuiCol.TitleBg, p.Ink);
        C(ImGuiCol.TitleBgActive, p.Ink);
        C(ImGuiCol.TitleBgCollapsed, p.Ink);
        C(ImGuiCol.MenuBarBg, p.Ink);
        C(ImGuiCol.ScrollbarBg, Alpha(p.Ink1, 0f));
        C(ImGuiCol.ScrollbarGrab, p.Ink3);
        C(ImGuiCol.ScrollbarGrabHovered, p.Hover);
        C(ImGuiCol.ScrollbarGrabActive, p.Signal);
        C(ImGuiCol.CheckMark, p.Signal);
        C(ImGuiCol.SliderGrab, p.Paper2);
        C(ImGuiCol.SliderGrabActive, p.Paper);
        C(ImGuiCol.Button, p.Ink3);
        C(ImGuiCol.ButtonHovered, p.Hover);
        C(ImGuiCol.ButtonActive, p.Pressed);
        C(ImGuiCol.Header, p.Ink3);
        C(ImGuiCol.HeaderHovered, p.Hover);
        C(ImGuiCol.HeaderActive, p.Pressed);
        C(ImGuiCol.Separator, p.Line);
        C(ImGuiCol.SeparatorHovered, p.Paper3);
        C(ImGuiCol.SeparatorActive, p.Signal);
        C(ImGuiCol.ResizeGrip, p.Ink3);
        C(ImGuiCol.ResizeGripHovered, p.Hover);
        C(ImGuiCol.ResizeGripActive, p.Signal);
        C(ImGuiCol.Tab, p.Ink2);
        C(ImGuiCol.TabHovered, p.Hover);
        C(ImGuiCol.TabActive, p.Ink3);
        C(ImGuiCol.TabUnfocused, p.Ink2);
        C(ImGuiCol.TabUnfocusedActive, p.Ink3);
        C(ImGuiCol.TextSelectedBg, Alpha(Mix(p.Ink3, p.Signal, 0.45f), 1f));
        C(ImGuiCol.DragDropTarget, p.Signal);
        C(ImGuiCol.NavHighlight, p.Signal);
        C(ImGuiCol.TableHeaderBg, p.Ink2);
        C(ImGuiCol.TableBorderStrong, p.Line);
        C(ImGuiCol.TableBorderLight, Alpha(p.Line, 0.6f));

        V(ImGuiStyleVar.WindowRounding, 10f);
        V(ImGuiStyleVar.ChildRounding, 8f);
        V(ImGuiStyleVar.FrameRounding, 6f);
        V(ImGuiStyleVar.PopupRounding, 8f);
        V(ImGuiStyleVar.GrabRounding, 2f);
        V(ImGuiStyleVar.ScrollbarRounding, 6f);
        V(ImGuiStyleVar.TabRounding, 5f);
        V(ImGuiStyleVar.WindowBorderSize, 1f);
        V(ImGuiStyleVar.FrameBorderSize, 1f);
        V(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f));
    }

    /// The window's contents' padding, from the start of Draw to its end.
    public static void PushContent()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, FramePadding * ImGuiHelpers.GlobalScale);
        contentPushed = true;
    }

    public static void PopContent()
    {
        if (!contentPushed) return;
        ImGui.PopStyleVar();
        contentPushed = false;
    }

    public static void Pop()
    {
        ImGui.PopStyleVar(vars);
        ImGui.PopStyleColor(colours);
        colours = vars = 0;
    }
}
