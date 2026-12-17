using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace BoneCensor;

/// The look of the window: its theme and typefaces, the name and page titles
/// at the top, and the Settings tab that sets them.
internal sealed partial class ConfigWindow
{
    private Palette palette = Palette.Redaction;
    private (string Name, Vector3 Background, Vector3 Accent)? paletteFor;
    private string themeNote = string.Empty;

    private static string ThemesDir => Path.Combine(Svc.Pi.ConfigDirectory.FullName, "themes");

    /// The palette the settings name, worked out again only when they change
    /// (a theme file is read from disk, not every frame).
    private Palette CurrentPalette()
    {
        var key = (own.Theme, own.CustomBackground, own.CustomAccent);
        if (paletteFor != key)
        {
            palette = Palette.Resolve(own.Theme, own.CustomBackground, own.CustomAccent, ThemesDir);
            paletteFor = key;
        }

        return palette;
    }

    // The text typeface picked, pushed around the whole window (and the picker's).
    private IDisposable? textFont, pickerTextFont;

    public override void PreDraw()
    {
        ThemeStyle.Push(CurrentPalette());
        textFont = PushTextFont();
    }

    public override void PostDraw()
    {
        textFont?.Dispose();
        textFont = null;
        ThemeStyle.Pop();
    }

    internal void PickerPreDraw()
    {
        ThemeStyle.Push(CurrentPalette());
        pickerTextFont = PushTextFont();
    }

    internal void PickerPostDraw()
    {
        pickerTextFont?.Dispose();
        pickerTextFont = null;
        ThemeStyle.Pop();
    }

    private IDisposable? PushTextFont()
    {
        if (themeFonts == null) return null;
        themeFonts.LabelChoice = own.LabelFont;
        return ThemeFonts.Use(themeFonts.Body(own.TextFont));
    }

    public override void OnOpen()
    {
        Reveal.Restart();
        controlTabPicked = false;
    }

    private static uint U(Vector4 c) => ImGui.GetColorU32(c);

    /// A page's title and the line under it, by its tab's name.
    private static (string Lead, string Last, string About) PageTitle(string tab) => tab switch
    {
        "Scope" => ("Who gets", "censored", "Who is censored, where, and how far away; and the bodies that count."),
        "Regions" => ("Where it", "covers", "The regions drawn on each body, anchored to its bones or to spots on its mesh."),
        "Looks" => ("How it", "looks", "Styles: stacks of effects that any number of regions can share."),
        "Accuracy" => ("How", "exact", "Finding the real skin, skipping what's hidden from view, and fitting regions to each body."),
        "Control" => ("Letting someone else", "decide", "Let someone set parts of your settings, or set parts of someone else's."),
        "Profiles" => ("Saved", "setups", "Whole setups to switch between in one click: who is censored, the regions and the styles."),
        "Settings" => ("The plugin's", "settings", "Where the censor is drawn, how this window looks, and where settings are kept."),
        "Debug" => ("Under the", "hood", "What censoring costs, markers, logs, and your target's bones."),
        _ => (tab, "", ""),
    };

    /// The page's title in the titles' typeface, a line of explanation, and a
    /// rule across, with the reveal playing when the tab opened.
    private void DrawPageHeader(string tab)
    {
        var p = ThemeStyle.P;
        var (lead, last, about) = PageTitle(tab);
        using (ThemeFonts.Use(themeFonts?.Title(own.TitleFont)))
        {
            var full = last.Length > 0 ? lead + " " + last : lead;
            var shown = Reveal.Text(full);
            var split = Math.Min(lead.Length + 1, shown.Length);
            var (a, b) = (shown[..split], shown[split..]);
            var size = ImGui.CalcTextSize(full);
            var pos = ImGui.GetCursorScreenPos();
            var dl = ImGui.GetWindowDrawList();
            dl.AddText(pos, U(p.Paper), a);
            dl.AddText(pos + new Vector2(ImGui.CalcTextSize(a).X, 0f), U(p.Paper2), b);
            var open = Reveal.BarOpen();
            if (open < 1f)
            {
                var pad = 6f * ImGuiHelpers.GlobalScale;
                dl.AddRectFilled(new Vector2(pos.X - pad + (size.X + 2f * pad) * open, pos.Y + 4f), new Vector2(pos.X + size.X + pad, pos.Y + size.Y - 2f), U(p.Paper3), 1f);
            }

            ImGui.Dummy(size);
        }

        if (about.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, p.Paper2);
            ImGui.TextWrapped(about);
            ImGui.PopStyleColor();
        }

        using (ThemeFonts.Use(themeFonts?.Caps))
        {
            var width = ImGui.CalcTextSize("─").X;
            var n = Math.Max(10, (int)(ImGui.GetContentRegionAvail().X / MathF.Max(1f, width)));
            var (line, head, pad) = Reveal.Rule(n);
            var pos = ImGui.GetCursorScreenPos();
            var dl = ImGui.GetWindowDrawList();
            dl.AddText(pos, U(p.Line), line);
            var x = pos.X + ImGui.CalcTextSize(line).X;
            dl.AddText(new Vector2(x, pos.Y), U(p.Signal), head);
            _ = pad;
            ImGui.Dummy(new Vector2(width * n, ImGui.GetTextLineHeight()));
        }

        ImGui.Spacing();
    }

    /// The Settings tab: the look's controls, and where the plugin's settings are kept.
    /// (They were a popup behind a cog; a combo's list is a window of its own, and
    /// choosing from one counted as a click outside the popup and closed it.)
    private void DrawSettings()
    {
        DrawDrawingSettings();

        Heading("This window");
        DrawLookSettings();

        DrawMoodleSettings();

        Heading("Where it's kept");
        ImGui.PushStyleColor(ImGuiCol.Text, ThemeStyle.P.Paper2);
        ImGui.TextWrapped("Settings file: " + Svc.Pi.ConfigFile.FullName);
        ImGui.TextWrapped("Theme files: " + ThemesDir);
        ImGui.PopStyleColor();

        DrawAboutSettings();
    }

    private void DrawLookSettings()
    {
        var p = ThemeStyle.P;
        var themes = Palette.Available(ThemesDir);
        var shown = themes.Find(t => t.Id == own.Theme).Label ?? "Redaction";
        if (ImGui.BeginCombo("Theme", shown))
        {
            foreach (var (id, label) in themes)
            {
                if (!ImGui.Selectable(label, id == own.Theme)) continue;
                own.Theme = id;
                Changed();
            }

            ImGui.EndCombo();
        }

        if (own.Theme == Palette.Custom)
        {
            if (ImGui.ColorEdit3("Background", ref own.CustomBackground, ImGuiColorEditFlags.NoInputs)) Changed();
            ImGui.SameLine();
            if (ImGui.ColorEdit3("Accent", ref own.CustomAccent, ImGuiColorEditFlags.NoInputs)) Changed();
        }

        var row = ImGui.GetCursorPosX();
        if (Ui.Segmented("titles", ref own.TitleFont, (TitleFont.Serif, "Fraunces"), (TitleFont.Mono, "Martian"),
                         (TitleFont.Terminal, "VT323"), (TitleFont.Iosevka, "Iosevka"))) Changed();
        SideLabel("Titles", row);
        Tip("The typeface of page titles: a serif (Fraunces), a wide mono (Martian Mono), a terminal's " +
            "(VT323), or a narrow mono (Iosevka).");
        if (Ui.Segmented("labels", ref own.LabelFont, (LabelFont.MartianMono, "Martian"), (LabelFont.Iosevka, "Iosevka"))) Changed();
        SideLabel("Labels", row);
        Tip("The typeface of the small spaced capitals: section names, the tabs and the on/off pill.");
        if (Ui.Segmented("text", ref own.TextFont, (TextFont.Dalamud, "Dalamud's"), (TextFont.Iosevka, "Iosevka"),
                         (TextFont.IosevkaAile, "Iosevka Aile"))) Changed();
        SideLabel("Text", row);
        Tip("The typeface of everything else. Dalamud's is the one set in Dalamud's settings, at its size. " +
            "Iosevka is a narrow mono, Iosevka Aile a sans of the same shapes; both come at Dalamud's size, " +
            "and use Dalamud's font for any character they haven't got, so names and captions in any " +
            "script still show.");
        if (Ui.Segmented("reveal", ref own.Reveal, (RevealMode.Ascii, "ASCII"), (RevealMode.Bar, "Bar"), (RevealMode.Off, "Off")))
        {
            Changed();
            Reveal.Mode = own.Reveal;
            Reveal.Restart();
        }

        SideLabel("Reveal", row);
        Tip("How a page title appears when you open its tab.");

        ImGui.Spacing();
        if (ImGui.Button("Copy this theme"))
        {
            ImGui.SetClipboardText(p.ToJson(themes.Find(t => t.Id == own.Theme).Label ?? "My theme"));
            themeNote = "Copied. The same text works in the screen-censor app.";
        }

        Tip("As the text of a theme file, to keep or share. screen-censor's themes use the same text.");
        ImGui.SameLine();
        if (ImGui.Button("Paste a theme")) PasteTheme();
        Tip("Adds the theme file copied to the clipboard, from here or from screen-censor, and uses it.");
        ImGui.SameLine();
        if (ImGui.Button("Folder")) OpenThemesFolder();
        Tip("A theme file dropped in this folder shows in the list.");
        if (themeNote.Length > 0) Dim(themeNote);
    }

    /// Saves the theme on the clipboard as a file and uses it.
    private void PasteTheme()
    {
        try
        {
            var (name, _) = Palette.FromJson(ImGui.GetClipboardText());
            var stem = SafeFileName(name);
            Directory.CreateDirectory(ThemesDir);
            File.WriteAllText(Path.Combine(ThemesDir, stem + ".json"), ImGui.GetClipboardText());
            own.Theme = "file:" + stem;
            Changed();
            themeNote = $"Added \"{name}\".";
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            themeNote = "The clipboard doesn't hold a theme file.";
        }
    }

    /// A file name from a theme's name: letters, digits, dashes and underscores.
    private static string SafeFileName(string name)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in name)
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : c is '-' or '_' ? c : '-');
        var stem = sb.ToString().Trim('-');
        return stem.Length == 0 ? "theme" : stem;
    }

    private void OpenThemesFolder()
    {
        try
        {
            Directory.CreateDirectory(ThemesDir);
            Process.Start(new ProcessStartInfo { FileName = ThemesDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            themeNote = "Couldn't open it: " + ex.Message;
        }
    }
}
