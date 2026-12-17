using System;
using System.Numerics;
using Xunit;

namespace BoneCensor.Tests;

public class ArmDepthTests
{
    /// A camera at (3, 1.6, -4) looking about, as a view matrix.
    private static readonly Matrix4x4 View =
        Matrix4x4.CreateLookAt(new Vector3(3f, 1.6f, -4f), new Vector3(0.5f, 1.2f, 0.3f), Vector3.UnitY);

    /// The game's kind: reversed and infinite, depth = near / view depth.
    private static Matrix4x4 ReversedInfinite(float near)
    {
        var m = Matrix4x4.CreatePerspectiveFieldOfView(1.0f, 16f / 9f, near, 1000f);
        m.M33 = 0f;
        m.M43 = near;
        return m;
    }

    public static TheoryData<string> Cameras => new() { "reversed infinite", "standard" };

    [Theory]
    [MemberData(nameof(Cameras))]
    public void DepthBufferValueFollowsFromViewDepth(string kind)
    {
        var proj = kind == "standard"
            ? Matrix4x4.CreatePerspectiveFieldOfView(1.0f, 16f / 9f, 0.1f, 1000f)
            : ReversedInfinite(0.1f);
        UnderUi.DepthLine(View * proj, out var a, out var b);

        var rnd = new Random(5);
        for (var i = 0; i < 50; i++)
        {
            var p = new Vector4(rnd.NextSingle() * 6f - 3f, rnd.NextSingle() * 3f, rnd.NextSingle() * 6f - 3f, 1f);
            var clip = Vector4.Transform(p, View * proj);
            if (clip.W < 0.2f) continue;

            var d = clip.Z / clip.W;
            Assert.Equal(d, a + b / clip.W, 4);

            // What the arm shader does: view depth back from the depth buffer.
            Assert.Equal(clip.W, b / (d - a), clip.W * 1e-3f);
        }

        if (kind != "standard")
        {
            Assert.Equal(0f, a, 5);
            Assert.Equal(0.1f, b, 5);
        }
    }
}
