using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// Sliders that go back to their default on a right-click.
internal sealed partial class ConfigWindow
{
    /// What a new config starts with, for putting a slider back.
    private static readonly Configuration Defaults = new();

    /// What a new region starts with.
    private static readonly CensorRule RuleDefaults = new();

    private static readonly Dictionary<EffectKind, CensorEffect> layerDefaults = new();

    /// What a new layer of `e`'s kind starts with.
    private static CensorEffect Fresh(CensorEffect e)
    {
        if (!layerDefaults.TryGetValue(e.Kind, out var d)) layerDefaults[e.Kind] = d = CensorEffect.Create(e.Kind);
        return d;
    }

    // The last slider drawn that can be reset, and what to, for Tip's hint.
    private static Vector2 resetItem;
    private static int resetFrame = -1;
    private static string resetText = string.Empty;

    private static bool Slider(string label, ref float v, float min, float max, float reset, string format = "%.3f")
    {
        var changed = ImGui.SliderFloat(label, ref v, min, max, format);
        return Reset(ref v, reset, reset.ToString("0.###", CultureInfo.InvariantCulture)) | changed;
    }

    private static bool Slider(string label, ref int v, int min, int max, int reset, string format = "%d")
    {
        var changed = ImGui.SliderInt(label, ref v, min, max, format);
        return Reset(ref v, reset, reset.ToString(CultureInfo.InvariantCulture)) | changed;
    }

    private static bool Slider(string label, ref Vector2 v, float min, float max, Vector2 reset, string format = "%.3f")
    {
        var changed = ImGui.SliderFloat2(label, ref v, min, max, format);
        var text = string.Create(CultureInfo.InvariantCulture, $"{reset.X:0.###}, {reset.Y:0.###}");
        return Reset(ref v, reset, text) | changed;
    }

    /// Puts `v` back to `reset` when the slider just drawn is right-clicked.
    /// A locked (disabled) slider can't be clicked, so it stays.
    private static bool Reset<T>(ref T v, T reset, string text) where T : IEquatable<T>
    {
        resetItem = ImGui.GetItemRectMin();
        resetFrame = ImGui.GetFrameCount();
        resetText = text;

        if (!ImGui.IsItemClicked(ImGuiMouseButton.Right) || v.Equals(reset)) return false;
        v = reset;
        return true;
    }

    /// The hint Tip adds under a resettable slider's own text.
    private static string ResetHint()
        => resetFrame == ImGui.GetFrameCount() && resetItem == ImGui.GetItemRectMin()
            ? $"\n\nRight-click to reset ({resetText})."
            : string.Empty;
}
