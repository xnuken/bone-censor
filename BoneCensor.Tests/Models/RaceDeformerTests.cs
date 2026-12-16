using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using Xunit;

namespace BoneCensor.Tests;

// RaceDeformer's data is static: tests that set it mustn't run side by side.
[Collection("RaceDeformer")]
public class RaceDeformerTests
{
    /// A deformer file as the game lays it out: (race, parent race or -1,
    /// bone -> 3x4 row-major matrix) per race; the first is the root.
    private static byte[] Pbd(params (int Race, int Parent, Dictionary<string, float[]> Bones)[] races)
    {
        var n = races.Length;
        var blobs = new List<byte[]>();
        foreach (var (_, _, bones) in races)
        {
            if (bones.Count == 0) { blobs.Add(Array.Empty<byte>()); continue; }

            var names = new List<string>(bones.Keys);
            var head = 4 + names.Count * 2;
            var mat = head % 4 == 0 ? head : head + 4 - head % 4;
            var strings = mat + names.Count * 48;
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(names.Count);
            var at = strings;
            foreach (var name in names) { w.Write((ushort)at); at += name.Length + 1; }
            while (ms.Length < mat) w.Write((byte)0);
            foreach (var name in names) foreach (var f in bones[name]) w.Write(f);
            foreach (var name in names) { w.Write(Encoding.ASCII.GetBytes(name)); w.Write((byte)0); }
            while (ms.Length % 4 != 0) w.Write((byte)0);
            blobs.Add(ms.ToArray());
        }

        using var file = new MemoryStream();
        using var o = new BinaryWriter(file);
        o.Write(n);
        var offset = 4 + n * 12 + n * 8;
        for (var i = 0; i < n; i++)
        {
            o.Write((ushort)races[i].Race);
            o.Write((ushort)i);
            o.Write(blobs[i].Length == 0 ? 0 : offset);
            o.Write(1f);
            offset += blobs[i].Length;
        }

        for (var i = 0; i < n; i++)
        {
            var parent = Array.FindIndex(races, r => r.Race == races[i].Parent);
            o.Write((short)parent);
            o.Write((short)-1);
            o.Write((short)-1);
            o.Write((ushort)i);
        }

        foreach (var b in blobs) o.Write(b);
        return file.ToArray();
    }

    private static float[] Move(float x, float y, float z) => new[] { 1f, 0, 0, x, 0, 1f, 0, y, 0, 0, 1f, z };
    private static float[] Scale(float s) => new[] { s, 0, 0, 0, 0, s, 0, 0, 0, 0, s, 0 };

    private static void UseTree()
    {
        var data = Pbd(
            (101, -1, new()),
            (201, 101, new() { ["j_mune_l"] = Scale(2f), ["j_kosi"] = Scale(2f) }),
            (1401, 201, new() { ["j_mune_l"] = Move(0f, 0f, 0.1f), ["j_kosi"] = Move(0f, 0.5f, 0f) }));
        RaceDeformer.UseForTests(RaceDeformer.Parse(data), r => r is 101 or 201);
    }

    private static MdlGeometry Geometry(params (Vector3 Pos, string Bone)[] verts)
    {
        var geo = new MdlGeometry { Positions = new Vector3[verts.Length] };
        var byBone = new Dictionary<string, List<MdlGeometry.Weighted>>();
        for (var i = 0; i < verts.Length; i++)
        {
            geo.Positions[i] = verts[i].Pos;
            if (!byBone.TryGetValue(verts[i].Bone, out var list)) byBone[verts[i].Bone] = list = new();
            list.Add(new MdlGeometry.Weighted(i, 1f));
        }

        foreach (var (b, l) in byBone) geo.ByBone[b] = l.ToArray();
        return geo;
    }

    [Theory]
    [InlineData("chara/equipment/e0000/model/c0201e0000_top.mdl", 201)]
    [InlineData("chara/human/c1401/obj/face/f0001/model/c1401f0001_fac.mdl", 1401)]
    [InlineData(@"|1_2_3|C:\Mods\Bibo\c0201e6016_top.mdl", 201)]
    [InlineData("|1_2_3|/home/me/sync/0a1b2c3d4e.mdl", null)]
    public void ReadsTheRaceAModelWasMadeFor(string path, int? race) => Assert.Equal(race, RaceDeformer.RaceInPath(path));

    [Fact]
    public void UnnamedGearIsTheBorrowedBodysAndFacesAreTheirOwn()
    {
        UseTree();
        Assert.Equal(201, RaceDeformer.SourceFor("|x|/sync/abc.mdl", 1401, gear: true));
        Assert.Equal(1401, RaceDeformer.SourceFor("|x|/sync/abc.mdl", 1401, gear: false));
        Assert.Equal(101, RaceDeformer.SourceFor("|x|/sync/abc.mdl", 101, gear: true));
    }

    [Fact]
    public void ReshapesThroughEachRaceInOrder()
    {
        UseTree();
        var geo = Geometry((new Vector3(0.1f, 1.2f, 0.1f), "j_mune_l"), (new Vector3(0f, 1f, 0f), "iv_c_mune_l"));
        string? Parent(string b) => b == "iv_c_mune_l" ? "j_mune_l" : null;

        // A Midlander woman's model on an Au Ra woman: her deformer only.
        var none = new Dictionary<string, BoneXf>();
        var auRa = RaceDeformer.Reshape(geo, "c0201e0000_top.mdl", true, 1401, none, Parent, out var note);
        Assert.Equal(new Vector3(0.1f, 1.2f, 0.2f), auRa.Positions[0]);
        Assert.Contains("c0201", note);

        // A mod bone takes its parent's matrix.
        Assert.Equal(new Vector3(0f, 1f, 0.1f), auRa.Positions[1]);

        // From the root: Midlander woman's (scale) first, then Au Ra's (move).
        var fromRoot = RaceDeformer.Reshape(geo, "c0101e0000_top.mdl", true, 1401, none, Parent, out _);
        Assert.Equal(new Vector3(0.2f, 2.4f, 0.3f), fromRoot.Positions[0]);

        // Nothing to do on the model's own race; the original is kept.
        Assert.Same(geo, RaceDeformer.Reshape(geo, "c1401f0001_fac.mdl", false, 1401, none, Parent, out _));
        Assert.Equal(new Vector3(0.1f, 1.2f, 0.1f), geo.Positions[0]);
    }

    [Fact]
    public void NoWayBetweenRacesLeavesItAlone()
    {
        UseTree();
        var geo = Geometry((Vector3.One, "j_kosi"));
        Assert.Same(geo, RaceDeformer.Reshape(geo, "c1401e0000_top.mdl", true, 201, new Dictionary<string, BoneXf>(),
                                              _ => null, out var note));
        Assert.Contains("no deformer", note);
    }

    [Fact]
    public void BoxFitTurnsIntoTheBonesSpace()
    {
        // A box 10 cm along the bone's own X, the bone turned 90 degrees
        // about Y in the model: in the model that's along -Z.
        var geo = new MdlGeometry();
        geo.BoneBoxes["j_mune_l"] = new MdlGeometry.Box(new Vector3(0.08f, -0.05f, -0.03f), new Vector3(0.12f, 0.05f, 0.03f));
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var cfg = new Configuration { FitBoxShrink = 1f };
        var dir = Vector3.Transform(Vector3.UnitX, rot);

        Assert.True(MeshExtents.TryFitBox(new() { ("x.mdl", geo) }, "j_mune_l", cfg, new Vector3(0f, 1.2f, 0f), rot, dir,
                                          out var reach, out var radius, out _));
        Assert.Equal(0.12f, reach, 3);
        Assert.InRange(radius, 0.05f, 0.06f);
    }

    /// Two joints, each a ring of 8 vertices blended half and half between
    /// a bone and its parent, centred at `at1` and `at2`.
    private static MdlGeometry Joints(Vector3 at1, Vector3 at2)
    {
        var geo = new MdlGeometry { Positions = new Vector3[16] };
        var a = new List<MdlGeometry.Weighted>();
        var b = new List<MdlGeometry.Weighted>();
        var c = new List<MdlGeometry.Weighted>();
        for (var i = 0; i < 8; i++)
        {
            var ring = new Vector3(MathF.Cos(i * MathF.PI / 4f), 0f, MathF.Sin(i * MathF.PI / 4f)) * 0.05f;
            geo.Positions[i] = at1 + ring;
            geo.Positions[8 + i] = at2 + ring;
            a.Add(new(i, 0.5f));
            b.Add(new(i, 0.5f));
            b.Add(new(8 + i, 0.5f));
            c.Add(new(8 + i, 0.5f));
        }

        geo.ByBone["j_kosi"] = a.ToArray();
        geo.ByBone["j_sebo_a"] = b.ToArray();
        geo.ByBone["j_sebo_b"] = c.ToArray();
        return geo;
    }

    [Fact]
    public void HashedGearIsMeasuredForTheRaceItWasMadeFor()
    {
        // Au Ra's deformer moves j_mune and j_kosi; give the spine one too.
        var data = Pbd(
            (101, -1, new()),
            (201, 101, new()),
            (1401, 201, new() { ["j_kosi"] = Move(0f, 0.1f, 0f) }));
        RaceDeformer.UseForTests(RaceDeformer.Parse(data), r => r is 101 or 201);

        // The wearer's (Au Ra's) skeleton.
        var bind = new Dictionary<string, BoneXf>
        {
            ["j_sebo_a"] = new(new Vector3(0f, 1.0f, 0f), Quaternion.Identity, Vector3.One, Vector3.One),
            ["j_sebo_b"] = new(new Vector3(0f, 1.3f, 0f), Quaternion.Identity, Vector3.One, Vector3.One),
        };
        string? Parent(string b) => b switch { "j_sebo_b" => "j_sebo_a", "j_sebo_a" => "j_kosi", _ => null };

        // Made for the Midlander body: its joints sit 10 cm low until reshaped.
        var borrowed = Joints(new Vector3(0f, 0.9f, 0f), new Vector3(0f, 1.2f, 0f));
        var shaped = RaceDeformer.Reshape(borrowed, "|x|/sync/a1b2.mdl", true, 1401, bind, Parent, out var note);
        Assert.NotSame(borrowed, shaped);
        Assert.Contains("reshaped from c0201", note);
        Assert.Equal(0f, RaceDeformer.JointError(shaped, shaped.Positions, bind, Parent), 3);

        // Made for Au Ra already: left as it is.
        var own = Joints(new Vector3(0f, 1.0f, 0f), new Vector3(0f, 1.3f, 0f));
        Assert.Same(own, RaceDeformer.Reshape(own, "|x|/sync/c3d4.mdl", true, 1401, bind, Parent, out note));
        Assert.Contains("own race c1401", note);
    }
}
