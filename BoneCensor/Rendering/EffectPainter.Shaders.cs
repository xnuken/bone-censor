using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using static BoneCensor.CensorMath;

namespace BoneCensor;

/// The looks drawn by shapes.hlsl's ps_screen from the game image: ASCII,
/// halftone, crystallize, swirl, frosted glass, thermal, sketch and CRT.
/// One quad a blob, worked out per pixel; they need the GPU path, and draw
/// as Pixelate where it can't be used.
internal sealed partial class EffectPainter
{
    private unsafe void Shade(ImDrawListPtr dl, in Blob b, in PaintTarget t, CensorEffect e)
    {
        if (!Screen(dl, out var tex))
        {
            // Not captured yet, or capture unavailable: still covered.
            Blur(dl, b, t, 8f, new Vector4(0f, 0f, 0f, 0.25f), 0.17f, e.Feather);
            return;
        }

        var vpPos = ImGuiHelpers.MainViewport.Pos;
        var vpSize = ImGuiHelpers.MainViewport.Size;
        if (vpSize.X < 1f || vpSize.Y < 1f) return;

        if (OnGpu(dl) || InPreview(dl))
        {
            var p = BlobParams(b, GpuShapes.Kind.Screen);
            p.ViewPos = vpPos;
            p.ViewSize = vpSize;
            p.Opacity = Math.Clamp(e.Opacity, 0f, 1f);
            p.Mode = e.Kind - EffectKind.Ascii;
            p.Time = (float)(Environment.TickCount64 % 3_600_000 / 1000.0);
            p.Frame = (nint)tex.Handle;
            ShaderSettings(ref p, t, e, vpPos);

            if (gpu.Queue(dl, p))
            {
                cost.PixelQuads++;
                return;
            }
        }

        // No GPU path (it failed, or the Debug tab turned it off): the nearest look
        // the CPU can draw.
        Pixelate(dl, b, t, e);
    }

    private static void ShaderSettings(ref GpuShapes.Params p, in PaintTarget t, CensorEffect e, Vector2 vpPos)
    {
        // The grid, for the kinds drawn in cells: on the screen, so
        // neighbouring blobs share cells, or pinned to the body.
        var angle = e.PinGrid ? t.BodyAngle : 0f;
        if (e.Kind == EffectKind.Halftone) angle += Radians(e.Angle);
        var (sin, cos) = MathF.SinCos(angle);
        p.GridOrigin = e.PinGrid ? t.Origin : vpPos;
        p.GridX = new Vector2(cos, sin);
        p.GridY = new Vector2(-sin, cos);

        switch (e.Kind)
        {
            case EffectKind.Ascii:
            case EffectKind.Halftone:
                p.Cell = MathF.Max(e.CellSize, e.Kind == EffectKind.Ascii ? 4f : 3f);
                p.Amount = Math.Clamp(e.Brightness, 0.1f, 8f);
                p.Mono = e.UseInk ? 1f : 0f;
                p.Colour = Clamp01(e.Ink);
                p.Back = Clamp01(e.Background);
                break;

            case EffectKind.Crystallize:
                p.Cell = MathF.Max(e.CellSize, 4f);
                p.Amount = Math.Clamp(e.Seams, 0f, 1f);
                break;

            case EffectKind.Swirl:
                // Centred on the region and as wide as this layer.
                p.GridOrigin = t.Origin;
                p.Cell = MathF.Max(t.Extent, 1f);
                p.Amount = Math.Clamp(e.Twist, -4f, 4f) * MathF.Tau;
                break;

            case EffectKind.Frosted:
                p.Cell = MathF.Max(e.CellSize, 1f);
                p.Amount = Math.Clamp(e.Spread, 0f, 64f);
                p.Colour = Clamp01(e.Frost);
                break;

            case EffectKind.Thermal:
                p.Cell = MathF.Max(e.CellSize, 1f);
                p.Amount = Math.Clamp(e.Brightness, 0.1f, 8f);
                break;

            case EffectKind.Sketch:
                p.Cell = Math.Clamp(e.LineWidth, 0.5f, 8f);
                p.Amount = Math.Clamp(e.EdgeGain, 0.1f, 20f);
                p.Colour = Clamp01(e.Ink);
                p.Back = Clamp01(e.Background);
                break;

            case EffectKind.Crt:
                p.Cell = MathF.Max(e.CellSize, 2f);
                p.Amount = Math.Clamp(e.Spread, 0f, 32f);
                break;
        }
    }

    /// The settings window's style preview, in the game window: the GPU can
    /// draw there too, so the preview shows the real look rather than the
    /// CPU's stand-in. Not in a window dragged out to its own viewport,
    /// whose display isn't the one BlobParams describes.
    private unsafe bool InPreview(ImDrawListPtr dl)
        => under?.Active != true &&
           dl.Handle == ImGui.GetWindowDrawList().Handle &&
           ImGui.GetWindowViewport().ID == ImGui.GetMainViewport().ID;

    private static Vector4 Clamp01(Vector4 v) => Vector4.Clamp(v, Vector4.Zero, Vector4.One);
}
