using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// The notice about how BoneCensor is made: shown over the settings window
/// until it's been read once, and again from Settings > About.
internal sealed partial class ConfigWindow
{
    private const string AiUsageLink = "https://git.ishgard.net/julie/bone-censor#ai-usage";

    private bool aiAsk;

    /// The Settings tab's About section.
    private void DrawAboutSettings()
    {
        Heading("About");
        ImGui.TextWrapped("BoneCensor is written almost entirely by AI, and no person has reviewed its code.");
        if (ImGui.Button("Read how it's made")) aiAsk = true;
        ImGui.SameLine();
        if (ImGui.Button("AI usage in the README")) Dalamud.Utility.Util.OpenLink(AiUsageLink);
    }

    /// Drawn by the window itself, outside any tab. Not in the UI preview,
    /// where it would cover every page.
    private void DrawAiNotice()
    {
        if (PreviewSeen != null) return;

        const string Id = "How BoneCensor is made###ainotice";
        if ((aiAsk || !own.SeenAiNotice) && !ImGui.IsPopupOpen(Id)) ImGui.OpenPopup(Id);
        if (!ImGui.BeginPopupModal(Id, ImGuiWindowFlags.AlwaysAutoResize)) return;

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 34f);
        AiNotice();
        ImGui.PopTextWrapPos();

        ImGui.EndPopup();
    }

    private void AiNotice()
    {
        ImGui.TextWrapped("Before you use BoneCensor, you should know how it's made.");
        ImGui.Spacing();

        ImGui.TextWrapped("It's written by AI:");
        Point("Nearly all of BoneCensor was written by AI (Anthropic's Claude, through Claude Code): the " +
              "plugin's code, its tests, the relay for live control, and its text, this notice included.");
        Point("Its maintainer decides what it should do, directs the AI and tests changes in game. They " +
              "don't write the code, and haven't reviewed it line by line.");
        Point("No person has reviewed or audited the code. It may have bugs that the tests and testing in " +
              "game missed.");
        ImGui.PushStyleColor(ImGuiCol.Text, ThemeStyle.P.Warn);
        Point("Take extra care with control codes, live control and the relay, which rely on cryptography: " +
              "they were checked only by the same kind of AI that wrote them.");
        ImGui.PopStyleColor();
        ImGui.Spacing();

        ImGui.TextWrapped("What it doesn't do:");
        Point("No AI runs in the plugin. Nothing about your game, your screen or the characters around you " +
              "is sent to an AI.");
        Point("It connects to nothing, except a live-control relay if you set one up, and that relay only " +
              "sees encrypted messages.");
        ImGui.Spacing();

        ImGui.TextWrapped("Also:");
        Point("BoneCensor isn't on the official Dalamud repository, so Dalamud's team hasn't reviewed it.");
        Point("It draws over what the game shows and can miss: a region can be late, out of place or not " +
              "drawn. Don't rely on it where a miss would matter.");
        ImGui.Spacing();

        if (ImGui.Button("I understand"))
        {
            aiAsk = false;
            if (!own.SeenAiNotice)
            {
                own.SeenAiNotice = true;
                Changed();
            }

            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("AI usage in the README")) Dalamud.Utility.Util.OpenLink(AiUsageLink);
        ImGui.SameLine();
        ImGui.TextDisabled("Shown once; it stays in Settings > About.");
    }
}
