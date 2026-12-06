using System;
using System.Text;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// What moves when a tab opens: the title (and the section headings) resolve
/// out of block characters, or a bar wipes off the title, and a rule is drawn
/// under it. It runs for well under a second and nothing else animates.
internal static class Reveal
{
    private static readonly float Title = (float)Palette.Tokens["reveal"]!["title"]!;
    private static readonly char[] Glyphs = ((string)Palette.Tokens["reveal"]!["glyphs"]!).ToCharArray();

    private static double start = double.NegativeInfinity;
    public static RevealMode Mode { get; set; } = RevealMode.Ascii;

    /// A tab has just opened.
    public static void Restart() => start = ImGui.GetTime();

    /// How far a reveal of `seconds` has got, 0 to 1; 1 when it's off or done.
    private static float Progress(float seconds)
    {
        if (Mode == RevealMode.Off) return 1f;
        return (float)Math.Clamp((ImGui.GetTime() - start) / seconds, 0.0, 1.0);
    }

    /// How much of the title the bar has uncovered (1 when not using the bar).
    public static float BarOpen()
    {
        if (Mode != RevealMode.Bar) return 1f;
        var p = Progress(Title);
        return 1f - MathF.Pow(1f - p, 3f);
    }

    /// `text` as it shows now: with the ASCII reveal, the letters still to come
    /// are block characters, a few of them changing every frame.
    public static string Text(string text)
    {
        if (Mode != RevealMode.Ascii) return text;
        var p = Progress(Title);
        return p >= 1f ? text : Scramble(text, p, (uint)ImGui.GetFrameCount());
    }

    /// `text` `p` of the way through the reveal (0 to 1), in frame `frame`: the
    /// letters reached, then six block characters that change with the frame,
    /// then shade blocks. Spaces stay.
    internal static string Scramble(string text, float p, uint frame)
    {
        var at = p * (text.Length + 6f) - 6f;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == ' ' || i < at) sb.Append(c);
            else if (i < at + 6f) sb.Append(Glyphs[(int)((((uint)i * 2654435761u + frame * 40503u) >> 3) % (uint)Glyphs.Length)]);
            else sb.Append('░');
        }

        return sb.ToString();
    }

    /// The rule under a title, `n` characters: a bright head sweeping across
    /// while the ASCII reveal runs.
    public static (string Line, string Head, string Pad) Rule(int n) => RuleAt(n, Mode == RevealMode.Ascii ? Progress(Title + 0.1f) : 1f);

    /// The rule `p` of the way through: the line drawn so far, the head, and the room left.
    internal static (string Line, string Head, string Pad) RuleAt(int n, float p)
    {
        if (p >= 1f) return (new string('─', n), "", "");
        const string head = "░▒▓█▓▒░";
        var at = (int)(p * (n + head.Length));
        var trail = Math.Clamp(at - head.Length, 0, n);
        var shown = Math.Clamp(at - trail, 0, Math.Min(head.Length, n - trail));
        var used = Math.Min(at, n);
        return (new string('─', trail), head[..shown], new string(' ', Math.Max(0, n - used)));
    }
}
