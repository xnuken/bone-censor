using System.IO;
using Xunit;

namespace BoneCensor.Tests;

public class ShaderSourceTests
{
    private static string Repo()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BoneCensor.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    // d3dcompiler fails on a byte order mark at 1:1, and the shapes then
    // silently draw on the CPU (2026-12-16).
    [Fact]
    public void ShapesShaderHasNoByteOrderMark()
    {
        var bytes = File.ReadAllBytes(Path.Combine(Repo(), "BoneCensor", "Rendering", "Gpu", "shapes.hlsl"));
        Assert.False(bytes is [0xEF, 0xBB, 0xBF, ..], "shapes.hlsl starts with a UTF-8 byte order mark");
    }
}
