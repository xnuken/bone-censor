using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace BoneCensor;

/// Reads one .mdl (through MdlParser) and exposes two things:
///
///   1. BoneBoxes  - the per-bone AABB the game ships in every model. Needs
///                   nothing beyond the header.
///   2. Positions / ByBone / Meshes - decoded LOD0 vertices, optional. Only
///                   populated when the vertex buffers validate against the
///                   file length.
///
/// Lumina's MdlFile is deliberately NOT used: it throws on most current
/// character models. Everything below works off MdlParser's header data and
/// does its own bounds-checked reads of the vertex and index buffers.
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

    /// Per vertex: first UV set, NaN where the mesh has none. Body mods keep
    /// the vanilla texture layout, so a UV names the same spot of skin on
    /// every body that wears the same textures.
    public Vector2[] Uvs = Array.Empty<Vector2>();

    /// One LOD0 mesh's run of vertices in Positions, and its material slot.
    public readonly record struct MeshRange(int Start, int Count, ushort Material);

    /// Per decoded mesh, in order; vertices of one mesh are contiguous.
    public MeshRange[] Meshes = Array.Empty<MeshRange>();

    /// Per vertex: index into BoneNames of the bone with the largest weight,
    /// or -1 when the mesh is unskinned.
    public short[] DominantBone = Array.Empty<short>();
    public string[] BoneNames = Array.Empty<string>();

    /// Per vertex: attribute mask of the submesh that draws it, or -1 when no
    /// submesh references it. Null when the index buffers didn't validate,
    /// in which case visibility is unknown.
    public long[]? VertexAttributes;

    /// Attribute names in mask bit order (bit i = AttributeNames[i]).
    public string[] AttributeNames = Array.Empty<string>();

    /// LOD0 triangles as Positions indices, 3 per triangle, with each
    /// triangle's submesh attribute mask and material slot. Empty when
    /// VertexAttributes is null.
    public int[] Triangles = Array.Empty<int>();
    public uint[] TriangleAttributes = Array.Empty<uint>();
    public ushort[] TriangleMaterial = Array.Empty<ushort>();

    private sealed class TriangleLists
    {
        public readonly List<int> Index = new(1 << 15);
        public readonly List<uint> Mask = new(1 << 13);
        public readonly List<ushort> Material = new(1 << 13);
    }

    /// A copy with other vertex positions (see RaceDeformer); everything
    /// else is shared, so neither may be changed afterwards.
    public MdlGeometry WithPositions(Vector3[] positions, string note)
    {
        var copy = (MdlGeometry)MemberwiseClone();
        copy.Positions = positions;
        copy.Diagnostic = $"{Diagnostic}, {note}";
        return copy;
    }

    public uint Version;
    public string Diagnostic = string.Empty;
    public string VertexNote = "not attempted";

    private const float MinWeight = 0.05f;
    private const int MaxVertices = 600_000;

    // Vertex element usage / type codes, as the .mdl stores them.
    private const byte UsagePosition = 0;
    private const byte UsageBlendWeights = 1;
    private const byte UsageBlendIndices = 2;
    private const byte UsageUv = 4;

    private const byte TypeSingle2 = 1;
    private const byte TypeSingle3 = 2;
    private const byte TypeSingle4 = 3;
    private const byte TypeByte4 = 5;
    private const byte TypeByteFloat4 = 8;
    private const byte TypeHalf2 = 13;
    private const byte TypeHalf4 = 14;

    // Dawntrail's 8-weight skinning stores weights and
    // indices as 8 bytes under this type; read it as 8 x byte.
    private const byte TypeUShort4 = 17;

    // =====================================================================

    public static bool TryLoad(string path, out MdlGeometry geo)
    {
        geo = new MdlGeometry();

        MdlParser? mdl;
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

        geo.Version = mdl.Version;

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
            geo.Uvs = Array.Empty<Vector2>();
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

    private static void ReadBoneBoxes(MdlParser mdl, MdlGeometry geo)
    {
        var names = mdl.BoneNameOffsets;
        var boxes = mdl.BoneBoundingBoxes;
        var strings = mdl.Strings;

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

    private static Vector3 ToVec(float[] v)
        => v == null || v.Length < 3 ? Vector3.Zero : new Vector3(v[0], v[1], v[2]);

    // ---- vertices --------------------------------------------------------

    private static void ReadVertices(MdlParser mdl, MdlGeometry geo)
    {
        var data = mdl.Data;
        if (data.Length == 0) { geo.VertexNote = "no raw data"; return; }

        var vtxBase = mdl.VertexOffset[0];
        if (vtxBase == 0 || vtxBase >= (uint)data.Length)
        {
            geo.VertexNote = $"LOD0 vertex offset {vtxBase} outside a {data.Length} byte file";
            return;
        }

        var meshStart = (int)mdl.Lod0MeshIndex;
        var meshCount = (int)mdl.Lod0MeshCount;
        var meshes = mdl.Meshes;
        var decls = mdl.VertexDeclarations;

        if (meshCount <= 0)
        {
            geo.VertexNote = "no LOD0 meshes";
            return;
        }

        meshStart = Math.Clamp(meshStart, 0, Math.Max(meshes.Length - 1, 0));
        var meshEnd = Math.Min(meshStart + meshCount, meshes.Length);

        var strings = mdl.Strings;
        var boneNames = mdl.BoneNameOffsets;

        var positions = new List<Vector3>(1 << 14);
        var uvs = new List<Vector2>(1 << 14);
        var byBone = new Dictionary<string, List<Weighted>>(StringComparer.Ordinal);
        var dominant = new List<short>(1 << 14);
        var attrs = new List<long>(1 << 14);
        var ranges = new List<MeshRange>();
        var boneIndex = new Dictionary<string, short>(StringComparer.Ordinal);
        var attrsOk = true;
        var tris = new TriangleLists();
        var skipped = 0;
        var skinned = 0;
        Span<float> weights = stackalloc float[8];

        for (var mi = meshStart; mi < meshEnd; mi++)
        {
            var mesh = meshes[mi];
            var vertexCount = (int)mesh.VertexCount;
            if (vertexCount <= 0) { skipped++; continue; }
            if (mi >= decls.Length) { skipped++; continue; }

            var elements = decls[mi];

            byte posStream = 0, posOffset = 0, posType = 0;
            byte wStream = 0, wOffset = 0, wType = 0;
            byte iStream = 0, iOffset = 0, iType = 0;
            byte uStream = 0, uOffset = 0, uType = 0;
            bool hasPos = false, hasW = false, hasI = false, hasUv = false;

            foreach (var el in elements)
            {
                var stream = el.Stream;
                if (stream == 255) break;

                switch (el.Usage)
                {
                    case UsagePosition when !hasPos:
                        posStream = stream; posOffset = el.Offset; posType = el.Type; hasPos = true;
                        break;
                    case UsageBlendWeights when !hasW:
                        wStream = stream; wOffset = el.Offset; wType = el.Type; hasW = true;
                        break;
                    case UsageBlendIndices when !hasI:
                        iStream = stream; iOffset = el.Offset; iType = el.Type; hasI = true;
                        break;
                    case UsageUv when !hasUv:
                        uStream = stream; uOffset = el.Offset; uType = el.Type; hasUv = true;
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
            var uOk = hasUv && uStream < mesh.VertexBufferStride.Length
                            && RangeOk(data, vtxBase, mesh, uStream, vertexCount);

            // Resolve the mesh's bone palette once. 255 means unskinned.
            string[]? palette = null;
            if (wOk && iOk && mesh.BoneTableIndex != 255 && mesh.BoneTableIndex < mdl.BoneTables.Length)
            {
                var table = mdl.BoneTables[mesh.BoneTableIndex];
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
            var uBase = uOk ? (int)(vtxBase + mesh.VertexBufferOffset[uStream]) : 0;
            var uStride = uOk ? mesh.VertexBufferStride[uStream] : 0;

            // Mesh-local vertex -> index in positions, -1 where skipped. The
            // index buffer speaks mesh-local indices.
            var localToGlobal = new int[vertexCount];
            Array.Fill(localToGlobal, -1);
            var rangeStart = positions.Count;

            for (var v = 0; v < vertexCount; v++)
            {
                if (positions.Count >= MaxVertices)
                {
                    geo.VertexNote = $"capped at {MaxVertices}";
                    ranges.Add(new MeshRange(rangeStart, positions.Count - rangeStart, mesh.MaterialIndex));
                    attrsOk &= MarkSubmeshes(mdl, data, mesh, localToGlobal, attrs, tris);
                    Finish(geo, mdl, positions, uvs, byBone, dominant, boneIndex, ranges, attrsOk ? attrs : null, tris);
                    return;
                }

                if (!TryPosition(data, posBase + v * posStride + posOffset, posType, out var p)) break;
                if (!Finite(p)) continue;

                var index = positions.Count;
                localToGlobal[v] = index;
                positions.Add(p);
                uvs.Add(uOk && TryUv(data, uBase + v * uStride + uOffset, uType, out var uv) ? uv : new Vector2(float.NaN));
                dominant.Add(-1);
                attrs.Add(-1);

                if (palette == null) continue;

                var wAt = wBase + v * wStride + wOffset;
                var iAt = iBase + v * iStride + iOffset;
                if (!TryWeights(data, wAt, wType, weights, out var wCount)) continue;

                // Byte4 (and anything unrecognised) is 4 indices, UShort4 is 8.
                var slots = Math.Min(wCount, iType == TypeUShort4 ? 8 : 4);
                var bestWeight = 0f;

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

                    if (weight <= bestWeight) continue;
                    bestWeight = weight;
                    if (!boneIndex.TryGetValue(name, out var nameIdx))
                        boneIndex[name] = nameIdx = (short)boneIndex.Count;
                    dominant[index] = nameIdx;
                }
            }

            ranges.Add(new MeshRange(rangeStart, positions.Count - rangeStart, mesh.MaterialIndex));
            attrsOk &= MarkSubmeshes(mdl, data, mesh, localToGlobal, attrs, tris);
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
                         $"{byBone.Count} bones, extent {extent:F2} m" +
                         (attrsOk ? string.Empty : ", submesh visibility unknown");
        Finish(geo, mdl, positions, uvs, byBone, dominant, boneIndex, ranges, attrsOk ? attrs : null, tris);
    }

    private static void Finish(MdlGeometry geo, MdlParser mdl, List<Vector3> positions, List<Vector2> uvs,
                               Dictionary<string, List<Weighted>> byBone, List<short> dominant,
                               Dictionary<string, short> boneIndex, List<MeshRange> ranges, List<long>? attrs,
                               TriangleLists tris)
    {
        geo.Positions = positions.ToArray();
        geo.Uvs = uvs.ToArray();
        geo.ByBone = new Dictionary<string, Weighted[]>(byBone.Count, StringComparer.Ordinal);
        foreach (var (k, list) in byBone) geo.ByBone[k] = list.ToArray();

        geo.DominantBone = dominant.ToArray();
        geo.BoneNames = new string[boneIndex.Count];
        foreach (var (name, i) in boneIndex) geo.BoneNames[i] = name;

        geo.Meshes = ranges.ToArray();
        geo.VertexAttributes = attrs?.ToArray();

        if (attrs != null)
        {
            geo.Triangles = tris.Index.ToArray();
            geo.TriangleAttributes = tris.Mask.ToArray();
            geo.TriangleMaterial = tris.Material.ToArray();
        }

        var strings = mdl.Strings;
        var attrNames = mdl.AttributeNameOffsets;
        geo.AttributeNames = new string[attrNames.Length];
        for (var i = 0; i < attrNames.Length; i++) geo.AttributeNames[i] = StringAt(strings, attrNames[i]);
    }

    /// Walks the mesh's submeshes through the LOD0 index buffer and records,
    /// per vertex, the attribute mask of the first submesh that draws it. The
    /// game hides a submesh when any attribute in its mask is switched off
    /// (e.g. body parts under boots), so this is what makes "is this skin or
    /// cloth actually on screen" answerable. False when the indices don't
    /// line up with the vertices, which means the layout is not understood.
    private static bool MarkSubmeshes(MdlParser mdl, byte[] data, MdlParser.Mesh mesh,
                                      int[] localToGlobal, List<long> attrs, TriangleLists tris)
    {
        var subs = mdl.Submeshes;
        var ibBase = (long)mdl.IndexOffset[0];
        var bad = 0L;
        var total = 0L;

        void Mark(long firstIndex, long count, uint mask)
        {
            var start = ibBase + firstIndex * 2;
            var end = start + count * 2;
            if (start < 0 || end > data.Length) { bad += count; total += count; return; }

            Span<int> tri = stackalloc int[3];
            var corner = 0;

            for (var at = start; at < end; at += 2)
            {
                total++;
                var vi = BitConverter.ToUInt16(data, (int)at);
                var g = vi < localToGlobal.Length ? localToGlobal[vi] : -1;
                if (vi >= localToGlobal.Length) bad++;
                if (g >= 0 && attrs[g] < 0) attrs[g] = mask;

                tri[corner++] = g;
                if (corner < 3) continue;
                corner = 0;

                // Skipped vertices drop the triangle; the rest still count.
                if (tri[0] < 0 || tri[1] < 0 || tri[2] < 0) continue;
                tris.Index.Add(tri[0]);
                tris.Index.Add(tri[1]);
                tris.Index.Add(tri[2]);
                tris.Mask.Add(mask);
                tris.Material.Add(mesh.MaterialIndex);
            }
        }

        if (mesh.SubMeshCount == 0)
        {
            Mark(mesh.StartIndex, mesh.IndexCount, 0);
        }
        else
        {
            var end = Math.Min(mesh.SubMeshIndex + mesh.SubMeshCount, subs.Length);
            for (var si = (int)mesh.SubMeshIndex; si < end; si++)
            {
                // Submesh ranges index the whole LOD buffer, so they must sit
                // inside their mesh's range; if not, the layout is misread.
                var sm = subs[si];
                if (sm.IndexOffset < mesh.StartIndex ||
                    (long)sm.IndexOffset + sm.IndexCount > (long)mesh.StartIndex + mesh.IndexCount)
                    return false;

                Mark(sm.IndexOffset, sm.IndexCount, sm.AttributeIndexMask);
            }
        }

        return total > 0 && bad * 100 <= total;
    }

    private static bool RangeOk(byte[] data, uint vtxBase, MdlParser.Mesh mesh,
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

    private static bool TryUv(byte[] d, int at, byte type, out Vector2 uv)
    {
        uv = new Vector2(float.NaN);

        switch (type)
        {
            case TypeSingle2:
            case TypeSingle3:
            case TypeSingle4:
                if (at < 0 || at + 8 > d.Length) return false;
                uv = new Vector2(BitConverter.ToSingle(d, at), BitConverter.ToSingle(d, at + 4));
                return true;

            case TypeHalf2:
            case TypeHalf4:
                if (at < 0 || at + 4 > d.Length) return false;
                uv = new Vector2((float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(d, at)),
                                 (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(d, at + 2)));
                return true;

            default:
                return false;
        }
    }

    /// Fills `w` and returns how many weights the vertex carries (4 or 8).
    private static bool TryWeights(byte[] d, int at, byte type, Span<float> w, out int count)
    {
        count = 0;

        switch (type)
        {
            // Current models store weights as plain Byte4 (type 5), older
            // ones as ByteFloat4; both are 0..255 per weight.
            case TypeByte4:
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

    /// Penumbra names redirected resources "|collection_hash|real/path.mdl";
    /// the part after the second bar is the file actually loaded.
    public static string StripResourcePrefix(string path)
    {
        if (path.Length == 0 || path[0] != '|') return path;
        var end = path.IndexOf('|', 1);
        return end > 0 ? path[(end + 1)..] : path;
    }

    private static MdlParser? ReadMdl(string path)
    {
        path = StripResourcePrefix(path);

        // Raw bytes either way: from sqpack for game paths, from disk for
        // files a mod redirected to.
        var bytes = Path.IsPathRooted(path)
            ? File.Exists(path) ? File.ReadAllBytes(path) : null
            : Svc.Data.GetFile(path)?.Data;

        return bytes is { Length: > 0 } ? MdlParser.Parse(bytes) : null;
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
