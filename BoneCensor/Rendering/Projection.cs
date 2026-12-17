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

    /// The game's view on screen, as of BeginFrame.
    public static Vector2 ViewMin => viewportPos;
    public static Vector2 ViewMax => viewportPos + size;

    // The frustum's left, right, bottom and top planes, normalised, facing in.
    private static readonly Vector4[] sides = new Vector4[4];

    /// Which camera the frame used, for the Debug tab.
    public static string Source { get; private set; } = "none";

    /// Once per frame, before anything projects. Takes the game camera's
    /// own matrices (its scene camera), which the frame is drawn with.
    /// Control.ViewProjectionMatrix is a copy a frame behind: the censor
    /// trailed by 8.5 px with it while the camera turned, 0.0 with this
    /// (measured in game, 2026-12-17).
    public static void BeginFrame()
    {
        var control = Control.Instance();
        var device = Device.Instance();
        valid = control != null && device != null;
        if (!valid)
        {
            Source = "none";
            return;
        }

        viewProj = control->ViewProjectionMatrix;
        if (TrySceneCamera(control, out var scene, out var why))
        {
            viewProj = scene;
            Source = "game camera";
        }
        else
        {
            Source = $"Control, a frame behind ({why})";
        }

        size = new Vector2(device->Width, device->Height);
        viewportPos = ImGuiHelpers.MainViewport.Pos;
        MakeSides();
    }

    /// The active game camera's view (its M44 isn't kept at 1, see
    /// CameraInfo) times its render camera's projection, if it agrees with
    /// Control's about where the player is (same side of the lens, within a
    /// fraction of the screen): a wrong offset after a patch then falls back
    /// instead of throwing every censor across the screen.
    private static bool TrySceneCamera(Control* control, out Matrix4x4 vp, out string why)
    {
        vp = default;
        var cm = CameraManager.Instance();
        var active = cm == null ? null : cm->GetActiveCamera();
        if (active == null)
        {
            why = "no active camera";
            return false;
        }

        var sc = &active->CameraBase.SceneCamera;
        if (sc->RenderCamera == null || sc->RenderCamera->IsOrtho)
        {
            why = "no render camera";
            return false;
        }

        var view = sc->ViewMatrix;
        view.M44 = 1f;
        vp = view * sc->RenderCamera->ProjectionMatrix;
        if (!float.IsFinite(vp.M11) || !float.IsFinite(vp.M44))
        {
            why = "camera unreadable";
            return false;
        }

        var player = control->LocalPlayer;
        if (player == null)
        {
            why = "no player to check against";
            return false;
        }

        var at = new Vector4((Vector3)((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)player)->Position + new Vector3(0f, 1f, 0f), 1f);
        var a = Vector4.Transform(at, control->ViewProjectionMatrix);
        var b = Vector4.Transform(at, vp);
        if (a.W < MinDepth || b.W < MinDepth)
        {
            // Player behind either lens (first person, or the camera
            // inside them): nothing to compare, but the depths must agree.
            if (MathF.Sign(a.W) == MathF.Sign(b.W) && MathF.Abs(a.W - b.W) < 0.5f) return Agree(out why);
            why = "disagrees with Control";
            return false;
        }

        var na = new Vector2(a.X, a.Y) / a.W;
        var nb = new Vector2(b.X, b.Y) / b.W;
        if (Vector2.Distance(na, nb) < 0.35f && MathF.Abs(a.W - b.W) < 1f + 0.3f * a.W) return Agree(out why);

        why = "disagrees with Control";
        return false;
    }

    private static bool Agree(out string why)
    {
        why = string.Empty;
        return true;
    }

    private static void MakeSides()
    {
        // Row vectors: clip = (world, 1) * viewProj, so clip.x is the dot
        // with the first column, and so on (Gribb & Hartmann).
        var m = viewProj;
        var cx = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var cy = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var cw = new Vector4(m.M14, m.M24, m.M34, m.M44);
        sides[0] = cw + cx;
        sides[1] = cw - cx;
        sides[2] = cw + cy;
        sides[3] = cw - cy;
        for (var i = 0; i < sides.Length; i++)
        {
            var len = new Vector3(sides[i].X, sides[i].Y, sides[i].Z).Length();
            if (len > 1e-8f) sides[i] /= len;
        }
    }

    /// False when the sphere lies wholly outside the view to one side. Such
    /// a sphere can still sit in front of the camera, beside the lens, and
    /// project to a circle hundreds of thousands of pixels wide that reaches
    /// back over the whole screen.
    public static bool InView(Vector3 centre, float radius)
    {
        if (!valid) return false;
        foreach (var p in sides)
            if (p.X * centre.X + p.Y * centre.Y + p.Z * centre.Z + p.W < -radius)
                return false;
        return true;
    }

    /// How far (metres) from a point 1.2 m above a character's feet any
    /// part of them, or a region on them, can reach, before their hitbox
    /// radius is added: past the tallest body with arms raised.
    public const float CharacterReach = 2.5f;

    /// False only when a character standing at `feet` is wholly out of
    /// view, so nothing of theirs can be on screen. True when the camera
    /// couldn't be read: then nothing is skipped.
    public static bool CharacterMayShow(Vector3 feet, float hitboxRadius)
        => !valid || InView(feet + new Vector3(0f, 1.2f, 0f), CharacterReach + MathF.Max(hitboxRadius, 0f));

    public static bool WorldToScreen(Vector3 world, out Vector2 screen, out float depth)
    {
        screen = default;
        depth = 0f;
        if (!valid) return false;

        return ClipToScreen(Vector4.Transform(new Vector4(world, 1f), viewProj), out screen, out depth);
    }

    /// The view-projection matrix as of BeginFrame, for transforming many
    /// points at once; ClipToScreen finishes each. Valid is false when the
    /// camera couldn't be read.
    public static bool Valid => valid;
    public static Matrix4x4 ViewProj => viewProj;

    /// A point already transformed by ViewProj, onto the screen.
    public static bool ClipToScreen(Vector4 p, out Vector2 screen, out float depth)
    {
        screen = default;
        depth = p.W;
        if (p.W < MinDepth) return false;

        screen = new Vector2(viewportPos.X + 0.5f * size.X * (p.X / p.W + 1f),
                             viewportPos.Y + 0.5f * size.Y * (1f - p.Y / p.W));
        return float.IsFinite(screen.X) && float.IsFinite(screen.Y);
    }

    /// ClipToScreen as screen = Centre + Half * (x / w, -y / w), for doing
    /// many points at once.
    public static Vector2 ScreenCentre => viewportPos + 0.5f * size;
    public static Vector2 ScreenHalf => 0.5f * size;

    /// A camera without the game, for tests.
    internal static void SetForTests(Matrix4x4 vp, Vector2 screenSize)
    {
        valid = true;
        viewProj = vp;
        size = screenSize;
        viewportPos = Vector2.Zero;
        MakeSides();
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
