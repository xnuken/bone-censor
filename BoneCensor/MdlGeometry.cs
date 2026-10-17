using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text;
using Lumina.Data;
using Lumina.Data.Files;
using Lumina.Data.Parsing;

namespace BoneCensor;

/// Reads one .mdl through Lumina's MdlFile and exposes two things:
///
///   1. BoneBoxes  - the per-bone AABB the game ships in every model. This is
///                   the primary measurement. It needs nothing beyond a
///                   successful LoadFile().
///   2. Positions / ByBone - decoded vertices, optional. Only populated when
///                   the vertex buffers validate against the file length.
///
/// Lumina.Models.Models.Model is deliberately NOT used. MdlFile.LoadFile() is a
/// sequential walk that never reads vertex buffers, so that class seeks into
/// Data on its own and throws ArgumentOutOfRangeException on most character
/// models. Everything below either works off already-parsed header data or does
/// its own bounds-checked seeking.
internal sealed class MdlGeometry
{
    public readonly struct Box
    {
        public readonly Vector3 Min;
        public readonly Vector3 Max;

        public Box(Vector3 min, Vector3 max) { Min = min; Max = max; }

        public Vector3 Centre => (Min + Max) * 0.5f;
        public Vector3 Half => Vector3.Abs(Max - Min) * 0.5f;
        public bool Degenerate => Half.X + Half.Y + Half.Z < 1e-4f;
    }

    public readonly struct Weighted
    {
        public readonly int Index;
        public readonly float Weight;
        public Weighted(int index, float weight) { Index = index; Weight = weight; }
    }

    /// Bone name -> the model's own bounding box for that bone.
    public Dictionary<string, Box> BoneBoxes = new(StringComparer.Ordinal);

    /// Optional. Empty when vertex decoding was skipped or failed.
    public Vector3[] Positions = Array.Empty<Vector3>();
    public Dictionary<string, Weighted[]> ByBone = new(StringComparer.Ordinal);

    public bool HasVertices => Positions.Length > 0;

    public uint Version;
    public string Diagnostic = string.Empty;
    public string VertexNote = "not attempted";

    private const float MinWeight = 0.05f;
    private const int MaxVertices = 600_000;

    // Lumina.Data.Parsing.VertexUsage / VertexType, compared numerically so a
    // byte-vs-enum change in Lumina cannot break the build.
    private const byte UsagePosition = 0;
    private const byte UsageBlendWeights = 1;
    private const byte UsageBlendIndices = 2;

    private const byte TypeSingle3 = 2;
    private const byte TypeSingle4 = 3;
    private const byte TypeByte4 = 5;
    private const byte TypeByteFloat4 = 8;
    private const byte TypeHalf4 = 14;

    // Not in Lumina's enum. Dawntrail's 8-weight skinning stores weights and
    // indices as 8 bytes under this type; read it as 8 x byte.
    private const byte TypeUShort4 = 17;

    // =====================================================================

    public static bool TryLoad(string path, out MdlGeometry geo)
    {
        geo = new MdlGeometry();

        MdlFile? mdl;
        try
        {
            mdl = ReadMdl(path);
        }
        catch (Exception ex)
        {
            geo.Diagnostic = $"header parse failed: {ex.GetType().Name}: {ex.Message}";
            return false;
        }

        if (mdl == null)
        {
            geo.Diagnostic = "file missing or unreadable";
            return false;
        }

        geo.Version = mdl.FileHeader.Version;

        // ---- 1. bone boxes: the part that always works ------------------
        try
        {
            ReadBoneBoxes(mdl, geo);
        }
        catch (Exception ex)
        {
            geo.Diagnostic = $"bone box read failed: {ex.GetType().Name}: {ex.Message}";
            return false;
        }

        if (geo.BoneBoxes.Count == 0)
        {
            geo.Diagnostic = "parsed, but the model declares no bones";
            return false;
        }

        // ---- 2. vertices: best effort, never fatal ----------------------
        try
        {
            ReadVertices(mdl, geo);
        }
        catch (Exception ex)
        {
            geo.Positions = Array.Empty<Vector3>();
            geo.ByBone.Clear();
            geo.VertexNote = $"skipped ({ex.GetType().Name})";
        }

        var usable = 0;
        foreach (var b in geo.BoneBoxes.Values) if (!b.Degenerate) usable++;

        geo.Diagnostic = $"ok: {geo.BoneBoxes.Count} bone boxes ({usable} usable), " +
                         $"verts: {geo.VertexNote}, v{geo.Version:X}";
        return true;
    }

    // ---- bone boxes ------------------------------------------------------

    private static void ReadBoneBoxes(MdlFile mdl, MdlGeometry geo)
    {
        var names = mdl.BoneNameOffsets;
        var boxes = mdl.BoneBoundingBoxes;
        var strings = mdl.Strings ?? Array.Empty<byte>();

        if (names == null || boxes == null) return;

        var n = Math.Min(names.Length, boxes.Length);
        for (var i = 0; i < n; i++)
        {
            var name = StringAt(strings, names[i]);
            if (name.Length == 0) continue;

            var min = ToVec(boxes[i].Min);
            var max = ToVec(boxes[i].Max);

            if (!Finite(min) || !Finite(max)) continue;

            // Absurd values mean the walk desynced; drop them rather than
            // hand out a 900 m breast.
            if (Vector3.Abs(min).Length() > 100f || Vector3.Abs(max).Length() > 100f) continue;

            var box = new Box(Vector3.Min(min, max), Vector3.Max(min, max));

            // Several models can contribute the same bone; keep the union.
            geo.BoneBoxes[name] = geo.BoneBoxes.TryGetValue(name, out var prev)
                ? new Box(Vector3.Min(prev.Min, box.Min), Vector3.Max(prev.Max, box.Max))
                : box;
        }
    }

    /// Lumina exposes BoundingBoxStruct.Min/Max as float[4]. If your Lumina
    /// build declares them as Vector4 instead, replace this with
    /// `new Vector3(v.X, v.Y, v.Z)`.
    private static Vector3 ToVec(float[] v)
        => v == null || v.Length < 3 ? Vector3.Zero : new Vector3(v[0], v[1], v[2]);

    // ---- vertices --------------------------------------------------------

    private static void ReadVertices(MdlFile mdl, MdlGeometry geo)
    {
        var data = mdl.Data;
        if (data == null || data.Length == 0) { geo.VertexNote = "no raw data"; return; }

        var lods = mdl.Lods;
        if (lods == null || lods.Length == 0) { geo.VertexNote = "no LOD table"; return; }

        var vtxBase = mdl.FileHeader.VertexOffset[0];
        if (vtxBase == 0 || vtxBase >= (uint)data.Length)
        {
            geo.VertexNote = $"LOD0 vertex offset {vtxBase} outside a {data.Length} byte file";
            return;
        }

        var meshStart = (int)lods[0].MeshIndex;
        var meshCount = (int)lods[0].MeshCount;
        var meshes = mdl.Meshes;
        var decls = mdl.VertexDeclarations;

        if (meshes == null || decls == null || meshCount <= 0)
        {
            geo.VertexNote = "no LOD0 meshes";
            return;
        }

        meshStart = Math.Clamp(meshStart, 0, Math.Max(meshes.Length - 1, 0));
        var meshEnd = Math.Min(meshStart + meshCount, meshes.Length);

        var strings = mdl.Strings ?? Array.Empty<byte>();
        var boneNames = mdl.BoneNameOffsets ?? Array.Empty<uint>();

        var positions = new List<Vector3>(1 << 14);
        var byBone = new Dictionary<string, List<Weighted>>(StringComparer.Ordinal);
        var skipped = 0;
        var skinned = 0;
        Span<float> weights = stackalloc float[8];

        for (var mi = meshStart; mi < meshEnd; mi++)
        {
            var mesh = meshes[mi];
            var vertexCount = (int)mesh.VertexCount;
            if (vertexCount <= 0) { skipped++; continue; }
            if (mi >= decls.Length) { skipped++; continue; }

            var elements = decls[mi].VertexElements;
            if (elements == null) { skipped++; continue; }

            byte posStream = 0, posOffset = 0, posType = 0;
            byte wStream = 0, wOffset = 0, wType = 0;
            byte iStream = 0, iOffset = 0, iType = 0;
            bool hasPos = false, hasW = false, hasI = false;

            foreach (var el in elements)
            {
                var stream = (byte)el.Stream;
                if (stream == 255) break;

                switch ((byte)el.Usage)
                {
                    case UsagePosition when !hasPos:
                        posStream = stream; posOffset = (byte)el.Offset; posType = (byte)el.Type; hasPos = true;
                        break;
                    case UsageBlendWeights when !hasW:
                        wStream = stream; wOffset = (byte)el.Offset; wType = (byte)el.Type; hasW = true;
                        break;
                    case UsageBlendIndices when !hasI:
                        iStream = stream; iOffset = (byte)el.Offset; iType = (byte)el.Type; hasI = true;
                        break;
                }
            }

            if (!hasPos) { skipped++; continue; }
            if (posStream >= mesh.VertexBufferStride.Length) { skipped++; continue; }

            // Every byte we will touch must be inside the file.
            if (!RangeOk(data, vtxBase, mesh, posStream, vertexCount)) { skipped++; continue; }

            var wOk = hasW && wStream < mesh.VertexBufferStride.Length
                           && RangeOk(data, vtxBase, mesh, wStream, vertexCount);
            var iOk = hasI && iStream < mesh.VertexBufferStride.Length
                           && RangeOk(data, vtxBase, mesh, iStream, vertexCount);

            // Resolve the mesh's bone palette once. 255 means unskinned.
            string[]? palette = null;
            if (wOk && iOk && mesh.BoneTableIndex != 255 &&
                mdl.BoneTables != null && mesh.BoneTableIndex < mdl.BoneTables.Length)
            {
                var table = mdl.BoneTables[mesh.BoneTableIndex].BoneIndex;
                if (table != null)
                {
                    palette = new string[table.Length];
                    for (var b = 0; b < table.Length; b++)
                        palette[b] = table[b] < boneNames.Length
                            ? StringAt(strings, boneNames[table[b]])
                            : string.Empty;

                    skinned++;
                }
            }

            var posBase = (int)(vtxBase + mesh.VertexBufferOffset[posStream]);
            var posStride = mesh.VertexBufferStride[posStream];
            var wBase = wOk ? (int)(vtxBase + mesh.VertexBufferOffset[wStream]) : 0;
            var wStride = wOk ? mesh.VertexBufferStride[wStream] : 0;
            var iBase = iOk ? (int)(vtxBase + mesh.VertexBufferOffset[iStream]) : 0;
            var iStride = iOk ? mesh.VertexBufferStride[iStream] : 0;

            for (var v = 0; v < vertexCount; v++)
            {
                if (positions.Count >= MaxVertices)
                {
                    geo.VertexNote = $"capped at {MaxVertices}";
                    Finish(geo, positions, byBone);
                    return;
                }

                if (!TryPosition(data, posBase + v * posStride + posOffset, posType, out var p)) break;
                if (!Finite(p)) continue;

                var index = positions.Count;
                positions.Add(p);

                if (palette == null) continue;

                var wAt = wBase + v * wStride + wOffset;
                var iAt = iBase + v * iStride + iOffset;
                if (!TryWeights(data, wAt, wType, weights, out var wCount)) continue;

                // Byte4 (and anything unrecognised) is 4 indices, UShort4 is 8.
                var slots = Math.Min(wCount, iType == TypeUShort4 ? 8 : 4);

                for (var s = 0; s < slots; s++)
                {
                    var weight = weights[s];
                    if (weight < MinWeight) continue;

                    var slot = iAt + s;
                    if (slot >= data.Length) break;

                    var bi = data[slot];
                    if (bi >= palette.Length) continue;

                    var name = palette[bi];
                    if (name.Length == 0) continue;

                    if (!byBone.TryGetValue(name, out var list))
                        byBone[name] = list = new List<Weighted>(256);

                    list.Add(new Weighted(index, weight));
                }
            }
        }

        if (positions.Count == 0)
        {
            geo.VertexNote = $"none decoded ({skipped} meshes skipped)";
            return;
        }

        var extent = 0f;
        foreach (var q in positions)
            extent = MathF.Max(extent, MathF.Max(MathF.Abs(q.X), MathF.Max(MathF.Abs(q.Y), MathF.Abs(q.Z))));

        if (extent is < 0.01f or > 40f)
        {
            geo.VertexNote = $"rejected, extent {extent:F2} m is implausible";
            return;
        }

        geo.VertexNote = $"{positions.Count} verts, {skinned} skinned meshes, " +
                         $"{byBone.Count} bones, extent {extent:F2} m";
        Finish(geo, positions, byBone);
    }

    private static void Finish(MdlGeometry geo, List<Vector3> positions,
                               Dictionary<string, List<Weighted>> byBone)
    {
        geo.Positions = positions.ToArray();
        geo.ByBone = new Dictionary<string, Weighted[]>(byBone.Count, StringComparer.Ordinal);
        foreach (var (k, list) in byBone) geo.ByBone[k] = list.ToArray();
    }

    private static bool RangeOk(byte[] data, uint vtxBase, MdlStructs.MeshStruct mesh,
                                int stream, int vertexCount)
    {
        var stride = mesh.VertexBufferStride[stream];
        if (stride is < 4 or > 64) return false;

        var start = (long)vtxBase + mesh.VertexBufferOffset[stream];
        var end = start + (long)stride * vertexCount;
        return start >= 0 && end <= data.Length;
    }

    private static bool TryPosition(byte[] d, int at, byte type, out Vector3 p)
    {
        p = default;

        switch (type)
        {
            case TypeSingle3:
            case TypeSingle4:
                if (at < 0 || at + 12 > d.Length) return false;
                p = new Vector3(BitConverter.ToSingle(d, at),
                                BitConverter.ToSingle(d, at + 4),
                                BitConverter.ToSingle(d, at + 8));
                return true;

            case TypeHalf4:
                if (at < 0 || at + 6 > d.Length) return false;
                p = new Vector3((float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(d, at)),
                                (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(d, at + 2)),
                                (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(d, at + 4)));
                return true;

            default:
                // Normalised short formats need a scale/bias we have no verified
                // source for. Refuse rather than invent numbers.
                return false;
        }
    }

    /// Fills `w` and returns how many weights the vertex carries (4 or 8).
    private static bool TryWeights(byte[] d, int at, byte type, Span<float> w, out int count)
    {
        count = 0;

        switch (type)
        {
            case TypeByteFloat4:
            case TypeUShort4:
                count = type == TypeUShort4 ? 8 : 4;
                if (at < 0 || at + count > d.Length) return false;
                for (var i = 0; i < count; i++) w[i] = d[at + i] / 255f;
                return true;

            case TypeSingle4:
                if (at < 0 || at + 16 > d.Length) return false;
                for (var i = 0; i < 4; i++) w[i] = BitConverter.ToSingle(d, at + i * 4);
                count = 4;
                return true;

            default:
                return false;
        }
    }

    private static bool Finite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // ---- file access -----------------------------------------------------

    private static MdlFile? ReadMdl(string path)
    {
        if (!Path.IsPathRooted(path))
        {
            // Every sqpack read failed inside LoadFile in testing, so if the
            // typed call throws, retry on the raw bytes: FileResource and
            // MdlFile take different construction paths to the same reader.
            try
            {
                return Svc.Data.GetFile<MdlFile>(path);
            }
            catch (Exception ex)
            {
                Svc.Log.Debug($"[BoneCensor] GetFile<MdlFile> failed ({ex.GetType().Name}), " +
                              "retrying from raw sqpack bytes.");

                var raw = Svc.Data.GetFile(path);
                return raw?.Data is { Length: > 0 } bytes ? FromBytes(bytes) : null;
            }
        }

        return File.Exists(path) ? FromBytes(File.ReadAllBytes(path)) : null;
    }

    /// FileResource.LoadFile() only reads Data and Reader, both of which are
    /// `public { get; internal set; }`, so populating those two is enough.
    private static MdlFile? FromBytes(byte[] bytes)
    {
        var mdl = new MdlFile();

        if (!SetMember(mdl, "Data", bytes) ||
            !SetMember(mdl, "Reader", new LuminaBinaryReader(bytes)))
        {
            Svc.Log.Error("[BoneCensor] Could not populate FileResource - Lumina layout changed.");
            return null;
        }

        mdl.LoadFile();
        return mdl;
    }

    private static bool SetMember(FileResource target, string name, object value)
    {
        var t = typeof(FileResource);

        var setter = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                      ?.GetSetMethod(nonPublic: true);

        if (setter != null) { setter.Invoke(target, new[] { value }); return true; }

        var field = t.GetField($"<{name}>k__BackingField",
            BindingFlags.NonPublic | BindingFlags.Instance);

        if (field == null) return false;

        field.SetValue(target, value);
        return true;
    }

    private static string StringAt(byte[] strings, uint offset)
    {
        if (offset >= (uint)strings.Length) return string.Empty;

        var start = (int)offset;
        var end = start;
        while (end < strings.Length && strings[end] != 0) end++;

        return end > start ? Encoding.UTF8.GetString(strings, start, end - start) : string.Empty;
    }
}
