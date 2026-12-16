using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

// Projection's camera is static: tests that set it mustn't run side by side.
[Collection("Projection")]
public class ProjectionTests
{
    // Camera 2 m up at the origin, looking down -Z (System.Numerics' forward).
    private static void Camera()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 2, 0), new Vector3(0, 2, -1), Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 200f);
        Projection.SetForTests(view * proj, new Vector2(1920, 1080));
    }

    [Fact]
    public void CharacterInFrontMayShow()
    {
        Camera();
        Assert.True(Projection.CharacterMayShow(new Vector3(0, 0, -10), 0.5f));
    }

    [Fact]
    public void CharacterBehindTheCameraIsSkipped()
    {
        Camera();
        Assert.False(Projection.CharacterMayShow(new Vector3(0, 0, 10), 0.5f));
    }

    [Fact]
    public void CharacterFarToTheSideIsSkipped()
    {
        Camera();
        Assert.False(Projection.CharacterMayShow(new Vector3(-60, 0, -10), 0.5f));
    }

    [Fact]
    public void CharacterJustOutsideTheEdgeMayStillShow()
    {
        // Feet just past the left edge of the view: an arm can still reach in.
        Camera();
        var halfWidthAt10 = 10f * System.MathF.Tan(0.5f) * 16f / 9f;
        Assert.True(Projection.CharacterMayShow(new Vector3(-halfWidthAt10 - 1f, 0, -10), 0.5f));
    }

    [Fact]
    public void CharacterRightBesideTheCameraMayShow()
    {
        // Standing next to the camera, mostly behind its plane: their front
        // can still fill the view.
        Camera();
        Assert.True(Projection.CharacterMayShow(new Vector3(0.5f, 0, 0.5f), 0.5f));
    }
}
