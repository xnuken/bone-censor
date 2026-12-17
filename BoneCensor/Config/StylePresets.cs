using System;
using System.Collections.Generic;
using System.Numerics;

namespace BoneCensor;

/// Ready-made styles to start from. Every one covers the whole region with
/// an opaque or blurring layer first, so none of them leaves skin showing.
internal static class StylePresets
{
    public readonly record struct Preset(string Name, string About, Func<List<CensorEffect>> Make);

    private static readonly Vector4 Black = new(0f, 0f, 0f, 1f);
    private static readonly Vector4 White = new(1f, 1f, 1f, 1f);

    public static readonly Preset[] All =
    {
        new("Soft blur", "A strong blur that fades out at the edge.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Blur, BlurStrength = 6f, Feather = 0.4f, Size = 1.15f },
        }),

        new("Black bars", "Blur with black bars across it that turn with the body.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Blur },
            new CensorEffect { Kind = EffectKind.Bars, Color = Black, Count = 3, Fill = 0.55f, FollowBody = true },
        }),

        new("Pixelated", "Real pixelation of the image underneath.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Pixelate, CellSize = 10f, Feather = 0.15f, Size = 1.1f },
        }),

        new("Pixels and a text wall", "Pixelation under drifting rows of CENSORED.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Pixelate, CellSize = 12f },
            new CensorEffect
            {
                Kind = EffectKind.Text, Wall = true, Text = "CENSORED", Rows = 6, Angle = -20f, Scroll = 0.05f,
                Color = White, OutlineColor = Black, OutlineWidth = 2f, Opacity = 0.9f,
            },
        }),

        new("Censored label", "A black box with CENSORED written on it.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Box, Color = Black },
            new CensorEffect
            {
                Kind = EffectKind.Text, Text = "CENSORED", Color = White, Scale = 0.9f,
                Shadow = true, ShadowColor = new Vector4(0f, 0f, 0f, 0.8f),
            },
        }),

        new("TV static", "Dark box with flickering noise and glitch bands.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Box, Color = new Vector4(0.08f, 0.08f, 0.08f, 1f) },
            new CensorEffect { Kind = EffectKind.Noise, Color = White, Opacity = 0.7f, Speed = 24f },
            new CensorEffect { Kind = EffectKind.Glitch, Count = 6, Opacity = 0.6f, Speed = 10f },
        }),

        new("Glitch", "Blur torn up by colour-split bands.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Blur, BlurStrength = 6f },
            new CensorEffect { Kind = EffectKind.Glitch, Count = 8, Opacity = 0.8f, Speed = 10f },
        }),

        new("ASCII art", "The image redrawn as text characters in its own colours.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Ascii, CellSize = 9f, Feather = 0.1f, Size = 1.1f },
        }),

        new("Terminal", "Green characters on black, like an old monitor.", () => new()
        {
            new CensorEffect
            {
                Kind = EffectKind.Ascii, CellSize = 8f, UseInk = true, Ink = new Vector4(0.35f, 1f, 0.45f, 1f),
                Brightness = 2f, Size = 1.1f,
            },
        }),

        new("Newsprint", "Black halftone dots on paper.", () => new()
        {
            CensorEffect.Create(EffectKind.Halftone),
        }),

        new("Stained glass", "The image broken into crystals with dark seams.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Crystallize, CellSize = 18f, Seams = 0.5f, Size = 1.1f },
        }),

        new("Frosted glass", "Rippled glass that scatters what's behind it.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Frosted, CellSize = 3f, Spread = 18f, Feather = 0.25f, Size = 1.15f },
        }),

        new("Thermal camera", "Heat colours in blocks.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Thermal, CellSize = 8f, Size = 1.1f },
        }),

        new("Old TV", "Big pixels, split colours and scanlines, with a little static.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Crt, CellSize = 7f, Spread = 5f, Size = 1.1f },
            new CensorEffect { Kind = EffectKind.Noise, Color = White, Opacity = 0.18f, Speed = 24f },
        }),

        new("Sticker", "A blur with an image on top - set the image in the sticker layer.", () => new()
        {
            new CensorEffect { Kind = EffectKind.Blur },
            new CensorEffect { Kind = EffectKind.Sticker, Color = new Vector4(1f, 0.45f, 0.7f, 1f), KeepAspect = true },
        }),
    };
}
