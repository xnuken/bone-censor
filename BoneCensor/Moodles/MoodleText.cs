using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Moodles' text formatting ([color=X], [glow=X], [i]), read well enough to
/// show a moodle's text in colour in the settings, and to check that text
/// BoneCensor writes is text Moodles accepts.
internal static partial class MoodleText
{
    /// The colours Moodles takes by name (ECommons' UIColor names), and the
    /// UIColor rows the ready-made moodles use by number, as the game draws
    /// them (UIColor sheet, Dark column, RGBA).
    private static readonly Dictionary<string, uint> Colours = new(StringComparer.OrdinalIgnoreCase)
    {
        ["White"] = 0xFFFFFFFF, ["Black"] = 0x000000FF, ["LightYellow"] = 0xEEE1C5FF,
        ["Red"] = 0xDC0000FF, ["DarkRed"] = 0x440B00FF, ["Green"] = 0x00CC22FF, ["DarkGreen"] = 0x0A3918FF,
        ["WarmSeaBlue"] = 0x13CCA3FF, ["Orange"] = 0xFF7B1AFF, ["LightBlue"] = 0x40BFFFFF,
        ["Yellow"] = 0xE1C500EEu, ["Gold"] = 0xFFB619FF, ["DarkBlue"] = 0x0018FFFF,
        ["LightGreen"] = 0xC0FFC0FF, ["Pink"] = 0xFA89B6FF,
        ["541"] = 0xC05BFEFF,
    };

    [GeneratedRegex(@"(\[(?:color|glow)=[^\]]*\]|\[/(?:color|glow)\]|\[/?i\])", RegexOptions.IgnoreCase)]
    private static partial Regex Split();

    /// Whether Moodles takes this colour: a name it knows, or (as far as
    /// can be told here) a row number. Rows are only checked against the
    /// game by Moodles itself, so ready-made text sticks to known ones.
    public static bool KnownColour(string value) => Colours.ContainsKey(value);

    /// Why Moodles would refuse this text, or null: a colour it doesn't
    /// know, or a closing tag without its opening one.
    public static string? Problem(string text)
    {
        int colours = 0, glows = 0, italics = 0;
        foreach (var part in Split().Split(text))
        {
            var p = part.ToLowerInvariant();
            if (p.StartsWith("[color=") || p.StartsWith("[glow="))
            {
                var value = part[(part.IndexOf('=') + 1)..^1];
                if (!KnownColour(value)) return $"unknown colour \"{value}\"";
                if (p.StartsWith("[color=")) colours++;
                else glows++;
            }
            else if (p == "[/color]" && --colours < 0) return "[/color] without [color]";
            else if (p == "[/glow]" && --glows < 0) return "[/glow] without [glow]";
            else if (p == "[i]") italics++;
            else if (p == "[/i]" && --italics < 0) return "[/i] without [i]";
        }

        return colours + glows + italics == 0 ? null : "a tag isn't closed";
    }

    /// Draws `text` one line at a time, each run in its colour (the glow
    /// and italics are left out), or the default text colour.
    public static void Draw(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var colours = new Stack<Vector4>();
            var first = true;
            foreach (var part in Split().Split(line))
            {
                var p = part.ToLowerInvariant();
                if (p.StartsWith("[color="))
                {
                    var value = part[7..^1];
                    colours.Push(Colours.TryGetValue(value, out var c) ? Rgba(c) : ImGui.GetStyle().Colors[0]);
                    continue;
                }

                if (p == "[/color]")
                {
                    if (colours.Count > 0) colours.Pop();
                    continue;
                }

                if (p.StartsWith("[glow=") || p is "[/glow]" or "[i]" or "[/i]" || part.Length == 0) continue;

                if (!first) ImGui.SameLine(0f, 0f);
                first = false;
                if (colours.Count > 0) ImGui.TextColored(colours.Peek(), part);
                else ImGui.TextUnformatted(part);
            }

            if (first) ImGui.TextUnformatted(string.Empty);
        }
    }

    private static Vector4 Rgba(uint c)
        => new(((c >> 24) & 0xFF) / 255f, ((c >> 16) & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, 1f);
}
