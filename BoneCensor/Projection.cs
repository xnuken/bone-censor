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

    // The camera as of BeginFrame. Every projection in a frame used to read
    // it again; the camera doesn't move during our drawing.
    private static bool valid;
    private static Matrix4x4 viewProj;
    private static Vector2 size;
    private static Vector2 viewportPos;

    /// Once per frame, before anything projects.
    public static void BeginFrame()
    {
        var control = Control.Instance();
        var device = Device.Instance();
        valid = control != null && device != null;
        if (!valid) return;

        viewProj = control->ViewProjectionMatrix;
        size = new Vector2(device->Width, device->Height);
        viewportPos = ImGuiHelpers.MainViewport.Pos;
    }

    public static bool WorldToScreen(Vector3 world, out Vector2 screen, out float depth)
    {
        screen = default;
        depth = 0f;
        if (!valid) return false;

        var p = Vector4.Transform(new Vector4(world, 1f), viewProj);
        depth = p.W;
        if (p.W < MinDepth) return false;

        screen = new Vector2(viewportPos.X + 0.5f * size.X * (p.X / p.W + 1f),
                             viewportPos.Y + 0.5f * size.Y * (1f - p.Y / p.W));
        return float.IsFinite(screen.X) && float.IsFinite(screen.Y);
    }

    /// World-space ray under a screen position, starting near the camera.
    public static bool TryScreenRay(Vector2 screen, out Vector3 origin, out Vector3 dir)
    {
        origin = dir = default;
        if (!valid) return false;

        var vp = viewProj;
        if (!Matrix4x4.Invert(vp, out var inv)) return false;

        var x = (screen.X - viewportPos.X) / (0.5f * size.X) - 1f;
        var y = 1f - (screen.Y - viewportPos.Y) / (0.5f * size.Y);

        // Two depths inside the frustum. Which one is nearer depends on
        // whether the projection uses reversed Z, so ask the matrix.
        if (!Unproject(inv, x, y, 0.1f, out var a) || !Unproject(inv, x, y, 0.9f, out var b)) return false;

        var wa = Vector4.Transform(new Vector4(a, 1f), vp).W;
        var wb = Vector4.Transform(new Vector4(b, 1f), vp).W;
        var (near, far) = wa < wb ? (a, b) : (b, a);

        var d = far - near;
        if (d.LengthSquared() < 1e-12f) return false;

        origin = near;
        dir = Vector3.Normalize(d);
        return true;
    }

    private static bool Unproject(Matrix4x4 inv, float x, float y, float z, out Vector3 world)
    {
        var p = Vector4.Transform(new Vector4(x, y, z, 1f), inv);
        world = MathF.Abs(p.W) > 1e-8f ? new Vector3(p.X, p.Y, p.Z) / p.W : default;
        return MathF.Abs(p.W) > 1e-8f && float.IsFinite(world.X) && float.IsFinite(world.Y) && float.IsFinite(world.Z);
    }
}
