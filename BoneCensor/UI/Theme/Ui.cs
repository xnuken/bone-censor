using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace BoneCensor;

/// The widgets the settings window draws itself, from the palette's tokens:
/// small spaced capitals, section headings, tabs, a switch, the on/off pill,
/// a segmented control, badges and icon buttons.
internal static class Ui
{
    private static Palette P => ThemeStyle.P;
    private static float S => ImGuiHelpers.GlobalScale;

    /// Set by the window each frame, for the capitals.
    public static ThemeFonts? Fonts { get; set; }

    private static uint U(Vector4 c) => ImGui.GetColorU32(c);

    // ---- small spaced capitals ----------------------------------------

    private const float Tracking = 1.6f;

    private static Vector2 CapsSize(string text)
    {
        var w = 0f;
        foreach (var c in text) w += ImGui.CalcTextSize(c.ToString()).X + Tracking * S;
        return new Vector2(w, ImGui.GetTextLineHeight());
    }

    /// Width of `text` in capitals, for laying out.
    public static float CapsWidth(string text)
    {
        using (ThemeFonts.Use(Fonts?.Caps)) return CapsSize(text.ToUpperInvariant()).X;
    }

    /// Draws `text` in capitals at `pos`, a letter at a time, spaced out.
    private static void CapsAt(ImDrawListPtr dl, Vector2 pos, string text, Vector4 colour)
    {
        var col = U(colour);
        foreach (var c in text.ToUpperInvariant())
        {
            var s = c.ToString();
            dl.AddText(pos, col, s);
            pos.X += ImGui.CalcTextSize(s).X + Tracking * S;
        }
    }

    /// Capitals in the window flow.
    public static void Caps(string text, Vector4 colour)
    {
        using (ThemeFonts.Use(Fonts?.Caps))
        {
            var size = CapsSize(text.ToUpperInvariant());
            var pos = ImGui.GetCursorScreenPos();
            CapsAt(ImGui.GetWindowDrawList(), pos, text, colour);
            ImGui.Dummy(size);
        }
    }

    /// A heading within a page: capitals, and a line across the rest.
    public static void Heading(string title)
    {
        ImGui.Spacing();
        ImGui.Spacing();
        using (ThemeFonts.Use(Fonts?.Caps))
        {
            var text = Reveal.Text(title.ToUpperInvariant());
            var size = CapsSize(text);
            var pos = ImGui.GetCursorScreenPos();
            var dl = ImGui.GetWindowDrawList();
            CapsAt(dl, pos, text, P.Paper3);
            var right = pos.X + ImGui.GetContentRegionAvail().X;
            var x = pos.X + size.X + 10f * S;
            if (right > x) dl.AddLine(new Vector2(x, pos.Y + size.Y / 2f), new Vector2(right, pos.Y + size.Y / 2f), U(P.Line), 1f);
            ImGui.Dummy(size);
        }

        ImGui.Spacing();
    }

    // ---- tabs -----------------------------------------------------------

    /// A row of tabs, wrapping when the window is narrow: the one open in the
    /// accent's underline. True when another was picked.
    public static bool TabStrip(string[] names, ref string selected)
    {
        var changed = false;
        var avail = ImGui.GetContentRegionAvail().X;
        var gap = 22f * S;
        using (ThemeFonts.Use(Fonts?.Caps))
        {
            // How much of the row is used, with the gap each tab leaves after it.
            var used = 0f;
            for (var i = 0; i < names.Length; i++)
            {
                var text = names[i].ToUpperInvariant();
                var size = CapsSize(text);
                if (i > 0)
                {
                    if (used + size.X <= avail) ImGui.SameLine(0f, gap);
                    else used = 0f;
                }

                var pos = ImGui.GetCursorScreenPos();
                var height = size.Y + 12f * S;
                ImGui.PushID(names[i]);
                if (ImGui.InvisibleButton("##tab", new Vector2(size.X, height)) && selected != names[i])
                {
                    selected = names[i];
                    changed = true;
                }

                var on = selected == names[i];
                var colour = on ? P.Paper : ImGui.IsItemHovered() ? P.Paper2 : P.Paper3;
                var dl = ImGui.GetWindowDrawList();
                CapsAt(dl, pos + new Vector2(0f, 3f * S), text, colour);
                if (on) dl.AddLine(new Vector2(pos.X, pos.Y + height - 1f), new Vector2(pos.X + size.X, pos.Y + height - 1f), U(P.Signal), 2f * S);
                ImGui.PopID();
                used += size.X + gap;
            }
        }

        return changed;
    }

    // ---- switch, pill, segmented ------------------------------------------

    private static readonly Dictionary<uint, float> Anim = new();

    private static float Animate(uint id, bool on)
    {
        Anim.TryGetValue(id, out var t);
        var target = on ? 1f : 0f;
        t += MathF.Sign(target - t) * MathF.Min(MathF.Abs(target - t), ImGui.GetIO().DeltaTime * 10f);
        Anim[id] = t;
        return t;
    }

    private static Vector4 Mix(Vector4 a, Vector4 b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, 1f);

    /// An on/off switch, with `label` beside it (the label is also its id).
    /// True when it was clicked.
    public static bool Switch(string label, ref bool on)
    {
        var track = new Vector2(34f, 18f) * S;
        var pos = ImGui.GetCursorScreenPos();
        var visible = label.Contains("##") ? label[..label.IndexOf("##", StringComparison.Ordinal)] : label;
        var text = visible.Length > 0 ? ImGui.CalcTextSize(visible).X + ImGui.GetStyle().ItemInnerSpacing.X : 0f;
        var height = MathF.Max(track.Y, ImGui.GetFrameHeight());
        var clicked = ImGui.InvisibleButton("##" + label, new Vector2(track.X + text, height));
        if (clicked) on = !on;
        var hovered = ImGui.IsItemHovered();
        var t = Animate(ImGui.GetID("##" + label), on);
        var dl = ImGui.GetWindowDrawList();
        var top = new Vector2(pos.X, pos.Y + (height - track.Y) / 2f);
        var rounding = track.Y / 2f;
        dl.AddRectFilled(top, top + track, U(Mix(P.Ink3, P.Signal, t)), rounding);
        dl.AddRect(top, top + track, U(hovered ? P.Paper3 : Mix(P.Line, P.Signal, t)), rounding, ImDrawFlags.None, 1f);
        var knob = new Vector2(top.X + rounding + (track.X - 2f * rounding) * t, top.Y + rounding);
        dl.AddCircleFilled(knob, rounding - 3.5f * S, U(Mix(P.Paper3, P.OnSignal, t)));
        if (visible.Length > 0)
            dl.AddText(new Vector2(pos.X + track.X + ImGui.GetStyle().ItemInnerSpacing.X, pos.Y + (height - ImGui.GetTextLineHeight()) / 2f), U(P.Paper), visible);
        return clicked;
    }

    /// The button that turns censoring on and off: a pill with a dot, in
    /// capitals, the dot and the outline lit while it's on. True when clicked.
    public static bool Pill(string id, bool on, string text)
    {
        using (ThemeFonts.Use(Fonts?.Caps))
        {
            var label = text.ToUpperInvariant();
            var size = CapsSize(label);
            var box = new Vector2(14f * S + 8f * S + 8f * S + size.X + 14f * S, 28f * S);
            var pos = ImGui.GetCursorScreenPos();
            var clicked = ImGui.InvisibleButton("##" + id, box);
            var dl = ImGui.GetWindowDrawList();
            var outline = on ? P.Live with { W = 0.55f } : ImGui.IsItemHovered() ? P.Paper3 : P.Line;
            dl.AddRectFilled(pos, pos + box, U(P.Ink2), box.Y / 2f);
            dl.AddRect(pos, pos + box, U(outline), box.Y / 2f, ImDrawFlags.None, 1f);
            dl.AddCircleFilled(new Vector2(pos.X + 18f * S, pos.Y + box.Y / 2f), 4f * S, U(on ? P.Live : P.Paper3));
            CapsAt(dl, new Vector2(pos.X + 30f * S, pos.Y + (box.Y - size.Y) / 2f), label, on ? P.Paper : P.Paper2);
            return clicked;
        }
    }

    /// One of a few choices side by side in a box, the one picked raised and
    /// underlined in the accent. True when another was picked.
    public static bool Segmented<T>(string id, ref T value, params (T Value, string Label)[] options) where T : struct
    {
        var changed = false;
        var pad = 12f * S;
        var height = ImGui.GetFrameHeight();
        var total = 4f * S;
        foreach (var (_, label) in options) total += ImGui.CalcTextSize(label).X + 2f * pad + 2f * S;
        var origin = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(origin, origin + new Vector2(total, height), U(P.Ink), 6f * S);
        dl.AddRect(origin, origin + new Vector2(total, height), U(P.Line), 6f * S, ImDrawFlags.None, 1f);
        var x = origin.X + 2f * S;
        ImGui.PushID(id);
        for (var i = 0; i < options.Length; i++)
        {
            var (option, label) = options[i];
            var w = ImGui.CalcTextSize(label).X + 2f * pad;
            ImGui.SetCursorScreenPos(new Vector2(x, origin.Y + 2f * S));
            ImGui.PushID(i);
            if (ImGui.InvisibleButton("##opt", new Vector2(w, height - 4f * S)) && !EqualityComparer<T>.Default.Equals(option, value))
            {
                value = option;
                changed = true;
            }

            ImGui.PopID();
            var selected = EqualityComparer<T>.Default.Equals(option, value);
            var min = new Vector2(x, origin.Y + 2f * S);
            var max = new Vector2(x + w, origin.Y + height - 2f * S);
            if (selected)
            {
                dl.AddRectFilled(min, max, U(P.Ink3), 4f * S);
                dl.AddLine(new Vector2(min.X + 4f * S, max.Y - 1.5f * S), new Vector2(max.X - 4f * S, max.Y - 1.5f * S), U(P.Signal), 2f * S);
            }

            var textColour = selected ? P.Paper : ImGui.IsItemHovered() ? P.Paper : P.Paper2;
            dl.AddText(new Vector2(x + pad, origin.Y + (height - ImGui.GetTextLineHeight()) / 2f), U(textColour), label);
            x += w + 2f * S;
        }

        ImGui.PopID();
        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(total, height));
        return changed;
    }

    /// A small tag in `colour`: a state, like "running" or "new".
    public static void Badge(string text, Vector4 colour)
    {
        var size = ImGui.CalcTextSize(text) + new Vector2(12f, 2f) * S;
        var pos = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(pos, pos + size, U(colour with { W = 0.14f }), 4f * S);
        dl.AddRect(pos, pos + size, U(colour with { W = 0.45f }), 4f * S, ImDrawFlags.None, 1f);
        dl.AddText(pos + new Vector2(6f, 1f) * S, U(colour), text);
        ImGui.Dummy(size);
    }

    // ---- icon buttons ------------------------------------------------------

    private static bool IconButton(string id, bool lit, Action<ImDrawListPtr, Vector2, Vector4> draw)
    {
        var size = new Vector2(30f, 30f) * S;
        var pos = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton("##" + id, size);
        var hovered = ImGui.IsItemHovered();
        var dl = ImGui.GetWindowDrawList();
        var colour = lit || hovered ? P.Paper : P.Paper2;
        dl.AddRectFilled(pos, pos + size, U(P.Ink2), 6f * S);
        dl.AddRect(pos, pos + size, U(lit ? P.Signal : hovered ? P.Paper3 : P.Line), 6f * S, ImDrawFlags.None, 1f);
        draw(dl, pos + size / 2f, colour);
        return clicked;
    }

    /// The settings button: a cog.
    public static bool Gear(bool open) => IconButton("gear", open, (dl, c, colour) =>
    {
        var col = U(colour);
        dl.AddCircle(c, 2.4f * S, col, 0, 1.4f * S);
        dl.AddCircle(c, 5f * S, col, 0, 1.4f * S);
        for (var i = 0; i < 8; i++)
        {
            var a = i * MathF.PI / 4f;
            var d = new Vector2(MathF.Cos(a), MathF.Sin(a));
            dl.AddLine(c + d * 5f * S, c + d * 7.5f * S, col, 1.4f * S);
        }
    });
}
