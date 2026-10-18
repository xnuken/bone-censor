using System;
using System.IO;
using System.Text;

namespace BoneCensor;

/// Minimal .mdl reader for the parts BoneCensor uses. Lumina's MdlFile fails
/// on most current character models (EndOfStream / negative counts), so this
/// walks the header itself and handles both bone table layouts: v5 (fixed
/// 64-entry tables) and v6 / Dawntrail (offset+count headers, packed indices).
///
/// Everything after the header (vertex and index buffers) is left in Data and
/// addressed through the offsets read here.
internal sealed class MdlParser
{
    public const uint Version5 = 0x01000005;
    public const uint Version6 = 0x01000006;

    public struct VertexElement { public byte Stream, Offset, Type, Usage; }

    public struct Mesh
    {
        public ushort VertexCount;
        public uint IndexCount;
        public ushort MaterialIndex, SubMeshIndex, SubMeshCount, BoneTableIndex;
        public uint StartIndex;
        public uint[] VertexBufferOffset;
        public byte[] VertexBufferStride;
    }

    public struct Submesh { public uint IndexOffset, IndexCount, AttributeIndexMask; }

    public struct Box { public float[] Min, Max; }

    public byte[] Data = Array.Empty<byte>();
    public uint Version;
    public uint[] VertexOffset = new uint[3];
    public uint[] IndexOffset = new uint[3];

    public VertexElement[][] VertexDeclarations = Array.Empty<VertexElement[]>();
    public byte[] Strings = Array.Empty<byte>();

    public ushort Lod0MeshIndex, Lod0MeshCount;
    public Mesh[] Meshes = Array.Empty<Mesh>();
    public uint[] AttributeNameOffsets = Array.Empty<uint>();
    public Submesh[] Submeshes = Array.Empty<Submesh>();
    public uint[] MaterialNameOffsets = Array.Empty<uint>();
    public uint[] BoneNameOffsets = Array.Empty<uint>();
    public ushort[][] BoneTables = Array.Empty<ushort[]>();
    public Box[] BoneBoundingBoxes = Array.Empty<Box>();

    public static MdlParser Parse(byte[] data)
    {
        var m = new MdlParser { Data = data };
        using var r = new BinaryReader(new MemoryStream(data, false));

        // ---- file header (0x44) ----------------------------------------
        m.Version = r.ReadUInt32();
        if (m.Version is not (Version5 or Version6))
            throw new InvalidDataException($"unsupported mdl version 0x{m.Version:X}");

        r.ReadUInt32();                                   // stack size
        r.ReadUInt32();                                   // runtime size
        var declCount = r.ReadUInt16();
        r.ReadUInt16();                                   // material count (again in model header)
        for (var i = 0; i < 3; i++) m.VertexOffset[i] = r.ReadUInt32();
        for (var i = 0; i < 3; i++) m.IndexOffset[i] = r.ReadUInt32();
        Skip(r, 4 * 3 + 4 * 3);                           // vertex/index buffer sizes
        Skip(r, 4);                                       // lod count, streaming, edge geometry, pad

        // ---- vertex declarations: 17 elements of 8 bytes each ------------
        m.VertexDeclarations = new VertexElement[declCount][];
        for (var d = 0; d < declCount; d++)
        {
            var els = new VertexElement[17];
            for (var e = 0; e < 17; e++)
            {
                els[e] = new VertexElement
                {
                    Stream = r.ReadByte(), Offset = r.ReadByte(), Type = r.ReadByte(), Usage = r.ReadByte(),
                };
                Skip(r, 4);                               // usage index + padding
            }

            m.VertexDeclarations[d] = els;
        }

        // ---- strings -----------------------------------------------------
        r.ReadUInt16();                                   // string count
        r.ReadUInt16();
        m.Strings = ReadBytes(r, r.ReadUInt32());

        // ---- model header (0x38) ---------------------------------------
        r.ReadSingle();                                   // radius
        var meshCount = r.ReadUInt16();
        var attributeCount = r.ReadUInt16();
        var submeshCount = r.ReadUInt16();
        var materialCount = r.ReadUInt16();
        var boneCount = r.ReadUInt16();
        var boneTableCount = r.ReadUInt16();
        var shapeCount = r.ReadUInt16();
        var shapeMeshCount = r.ReadUInt16();
        var shapeValueCount = r.ReadUInt16();
        r.ReadByte();                                     // lod count
        r.ReadByte();                                     // flags1
        var elementIdCount = r.ReadUInt16();
        var terrainShadowMeshCount = r.ReadByte();
        var flags2 = r.ReadByte();
        r.ReadSingle();                                   // model clip distance
        r.ReadSingle();                                   // shadow clip distance
        r.ReadUInt16();                                   // culling grid count
        var terrainShadowSubmeshCount = r.ReadUInt16();
        Skip(r, 4);                                       // flags3, bg change indices, unknown
        var boneTableArrayCountTotal = r.ReadUInt16();
        Skip(r, 2 + 2 + 6);                               // unknowns + padding

        Skip(r, elementIdCount * 32L);

        // ---- LODs: 3 x 60 bytes; only LOD0's mesh range is used ----------
        var lodStart = r.BaseStream.Position;
        m.Lod0MeshIndex = r.ReadUInt16();
        m.Lod0MeshCount = r.ReadUInt16();
        r.BaseStream.Position = lodStart + 3 * 60;

        if ((flags2 & 0x10) != 0) Skip(r, 3 * 40);        // extra LODs

        // ---- meshes (36 bytes) -------------------------------------------
        m.Meshes = new Mesh[meshCount];
        for (var i = 0; i < meshCount; i++)
        {
            var mesh = new Mesh { VertexCount = r.ReadUInt16() };
            r.ReadUInt16();
            mesh.IndexCount = r.ReadUInt32();
            mesh.MaterialIndex = r.ReadUInt16();
            mesh.SubMeshIndex = r.ReadUInt16();
            mesh.SubMeshCount = r.ReadUInt16();
            mesh.BoneTableIndex = r.ReadUInt16();
            mesh.StartIndex = r.ReadUInt32();
            mesh.VertexBufferOffset = new[] { r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32() };
            mesh.VertexBufferStride = new[] { r.ReadByte(), r.ReadByte(), r.ReadByte() };
            r.ReadByte();                                 // stream count
            m.Meshes[i] = mesh;
        }

        m.AttributeNameOffsets = ReadUInt32s(r, attributeCount);
        Skip(r, terrainShadowMeshCount * 20L);

        m.Submeshes = new Submesh[submeshCount];
        for (var i = 0; i < submeshCount; i++)
        {
            m.Submeshes[i] = new Submesh
            {
                IndexOffset = r.ReadUInt32(), IndexCount = r.ReadUInt32(), AttributeIndexMask = r.ReadUInt32(),
            };
            Skip(r, 4);                                   // bone start + count
        }

        Skip(r, terrainShadowSubmeshCount * 12L);

        m.MaterialNameOffsets = ReadUInt32s(r, materialCount);
        m.BoneNameOffsets = ReadUInt32s(r, boneCount);

        // ---- bone tables -------------------------------------------------
        m.BoneTables = new ushort[boneTableCount][];
        if (m.Version == Version5)
        {
            for (var t = 0; t < boneTableCount; t++)
            {
                var idx = new ushort[64];
                for (var k = 0; k < 64; k++) idx[k] = r.ReadUInt16();
                var count = r.ReadByte();
                Skip(r, 3);
                m.BoneTables[t] = idx.AsSpan(0, Math.Min(count, (byte)64)).ToArray();
            }
        }
        else
        {
            var heads = new (ushort Offset, ushort Count)[boneTableCount];
            for (var t = 0; t < boneTableCount; t++) heads[t] = (r.ReadUInt16(), r.ReadUInt16());

            // Each table's indices are padded to 4 bytes, and the total
            // counts that padding.
            var all = new ushort[boneTableArrayCountTotal];
            for (var k = 0; k < all.Length; k++) all[k] = r.ReadUInt16();
            if ((all.Length & 1) != 0) r.ReadUInt16();

            for (var t = 0; t < boneTableCount; t++)
            {
                // Offset is in 4-byte units from this table's own header entry.
                // In ushorts from the start of `all`: (t + off) * 2, minus the
                // headers in front of it.
                var (off, count) = heads[t];
                var start = (t + off) * 2 - boneTableCount * 2;
                if (start < 0 || start + count > all.Length)
                    throw new InvalidDataException($"bone table {t} runs outside the index array");
                m.BoneTables[t] = all.AsSpan(start, count).ToArray();
            }
        }

        // ---- shapes, submesh bone map, padding -----------------------------
        Skip(r, shapeCount * 16L + shapeMeshCount * 12L + shapeValueCount * 4L);
        Skip(r, r.ReadUInt32());                          // submesh bone map
        Skip(r, r.ReadByte());                            // padding

        // ---- bounding boxes ----------------------------------------------
        Skip(r, 4 * 32);                                  // model, model, water, fog
        m.BoneBoundingBoxes = new Box[boneCount];
        for (var i = 0; i < boneCount; i++)
        {
            m.BoneBoundingBoxes[i] = new Box
            {
                Min = new[] { r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle() },
                Max = new[] { r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle() },
            };
        }

        // The header must end at or before the vertex data, or we misread it.
        if (m.VertexOffset[0] != 0 && r.BaseStream.Position > m.VertexOffset[0])
            throw new InvalidDataException(
                $"header read to 0x{r.BaseStream.Position:X}, past vertex data at 0x{m.VertexOffset[0]:X}");

        return m;
    }

    public string StringAt(uint offset)
    {
        if (offset >= (uint)Strings.Length) return string.Empty;

        var start = (int)offset;
        var end = start;
        while (end < Strings.Length && Strings[end] != 0) end++;

        return end > start ? Encoding.UTF8.GetString(Strings, start, end - start) : string.Empty;
    }

    private static void Skip(BinaryReader r, long n)
    {
        if (n < 0 || r.BaseStream.Position + n > r.BaseStream.Length) throw new EndOfStreamException();
        r.BaseStream.Position += n;
    }

    private static byte[] ReadBytes(BinaryReader r, uint n)
    {
        if (r.BaseStream.Position + n > r.BaseStream.Length) throw new EndOfStreamException();
        return r.ReadBytes((int)n);
    }

    private static uint[] ReadUInt32s(BinaryReader r, int n)
    {
        var a = new uint[n];
        for (var i = 0; i < n; i++) a[i] = r.ReadUInt32();
        return a;
    }
}
