using System;
using System.Numerics;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

namespace BoneCensor;

/// Same maths as IGameGui.WorldToScreen, but also hands back the view depth
/// (clip W). Dalamud divides by W and only rejects W <= 0, so a point a few
/// centimetres in front of the lens lands thousands of pixels off-centre and
/// anything sized from it swallows the whole screen.
internal static unsafe class Projection
{
    /// Closer than this to the camera plane, screen positions are meaningless.
    public const float MinDepth = 0.05f;

    public static bool WorldToScreen(Vector3 world, out Vector2 screen, out float depth)
    {
        screen = default;
        depth = 0f;

        var control = Control.Instance();
        var device = Device.Instance();
        if (control == null || device == null) return false;

        var p = Vector4.Transform(new Vector4(world, 1f), control->ViewProjectionMatrix);
        depth = p.W;
        if (p.W < MinDepth) return false;

        var vp = ImGuiHelpers.MainViewport.Pos;
        screen = new Vector2(vp.X + 0.5f * device->Width * (p.X / p.W + 1f),
                             vp.Y + 0.5f * device->Height * (1f - p.Y / p.W));
        return float.IsFinite(screen.X) && float.IsFinite(screen.Y);
    }
}
