using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text;
using Lumina.Data;
using Lumina.Data.Files;
using LuminaMesh = Lumina.Models.Models.Mesh;
using LuminaModel = Lumina.Models.Models.Model;

namespace BoneCensor;

/// Loads one .mdl through Lumina and flattens the highest LOD into a vertex
/// cloud plus a bone-name -> weighted-vertex map.
///
/// The previous hand-rolled parser is gone. Lumina's MdlFile is version-aware
/// and tracks game patches; hardcoding struct sizes here was what broke on
/// every single model, vanilla and modded alike.
internal sealed class MdlGeometry
{
    public readonly struct Weighted
    {
        public readonly int Index;
        public readonly float Weight;
        public Weighted(int index, float weight) { Index = index; Weight = weight; }
    }

    /// Model-space (bind pose) positions of every usable vertex.
    public Vector3[] Positions = Array.Empty<Vector3>();

    /// Bone name -> vertices skinned to it, with weights. Only entries at or
    /// above MinWeight are kept; the UI threshold filters further at query time.
    public Dictionary<string, Weighted[]> ByBone = new(StringComparer.Ordinal);

    public string Diagnostic = string.Empty;
    public uint Version;
    public int MeshesUsed;
    public int SkinnedMeshes;
    public float Extent;

    private const float MinWeight = 0.05f;
    private const int MaxVertices = 600_000;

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
            geo.Diagnostic = $"read/parse failed: {ex.GetType().Name}: {ex.Message}";
            return false;
        }

        if (mdl == null)
        {
            geo.Diagnostic = "file missing or unreadable";
            return false;
        }

        geo.Version = mdl.FileHeader.Version;

        LuminaModel model;
        try
        {
            // No lod argument: the default is the highest. Materials are not
            // touched here -- Lumina only resolves those in Model.Update(GameData),
            // so a file loaded straight off disk is fine.
            model = new LuminaModel(mdl);
        }
        catch (Exception ex)
        {
            geo.Diagnostic = $"Lumina model build failed: {ex.GetType().Name}: {ex.Message}";
            return false;
        }

        var meshes = model.Meshes;
        if (meshes == null || meshes.Length == 0)
        {
            geo.Diagnostic = "model contains no meshes";
            return false;
        }

        var strings = mdl.Strings ?? Array.Empty<byte>();
        var boneNameOffsets = mdl.BoneNameOffsets ?? Array.Empty<uint>();

        var positions = new List<Vector3>(1 << 14);
        var byBone = new Dictionary<string, List<Weighted>>(StringComparer.Ordinal);

        foreach (var mesh in meshes)
        {
            if (mesh?.Vertices == null || mesh.Vertices.Length == 0) continue;
            if (!IsMainMesh(mesh)) continue;

            geo.MeshesUsed++;

            // Local blend index -> bone name, resolved once per mesh.
            // BoneTable is null when MeshStruct.BoneTableIndex was 255 (unskinned).
            var palette = mesh.BoneTable;
            string[]? names = null;

            if (palette != null && palette.Length > 0)
            {
                geo.SkinnedMeshes++;
                names = new string[palette.Length];
                for (var i = 0; i < palette.Length; i++)
                    names[i] = palette[i] < boneNameOffsets.Length
                        ? StringAt(strings, boneNameOffsets[palette[i]])
                        : string.Empty;
            }

            foreach (var v in mesh.Vertices)
            {
                if (!v.Position.HasValue) continue;

                var p = v.Position.Value;
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;

                if (positions.Count >= MaxVertices)
                {
                    geo.Diagnostic = $"vertex cap {MaxVertices} reached";
                    return false;
                }

                var index = positions.Count;
                positions.Add(new Vector3(p.X, p.Y, p.Z));

                if (names == null || v.BlendIndices == null || !v.BlendWeights.HasValue) continue;

                var w = v.BlendWeights.Value;
                var slots = Math.Min(v.BlendIndices.Length, 4);   // Vertex exposes 4 weights

                for (var s = 0; s < slots; s++)
                {
                    var weight = s switch { 0 => w.X, 1 => w.Y, 2 => w.Z, _ => w.W };
                    if (weight < MinWeight) continue;

                    var bi = v.BlendIndices[s];
                    if (bi >= names.Length) continue;

                    var name = names[bi];
                    if (name.Length == 0) continue;

                    if (!byBone.TryGetValue(name, out var list))
                        byBone[name] = list = new List<Weighted>(256);

                    list.Add(new Weighted(index, weight));
                }
            }
        }

        if (positions.Count == 0)
        {
            geo.Diagnostic = "no decodable vertices";
            return false;
        }

        // A character part sits within a couple of metres of its own origin.
        var extent = 0f;
        foreach (var q in positions)
            extent = MathF.Max(extent,
                MathF.Max(MathF.Abs(q.X), MathF.Max(MathF.Abs(q.Y), MathF.Abs(q.Z))));

        if (extent is < 0.01f or > 40f)
        {
            geo.Diagnostic = $"model extent {extent:F2} m is implausible";
            return false;
        }

        geo.Extent = extent;
        geo.Positions = positions.ToArray();

        geo.ByBone = new Dictionary<string, Weighted[]>(byBone.Count, StringComparer.Ordinal);
        foreach (var (k, list) in byBone) geo.ByBone[k] = list.ToArray();

        geo.Diagnostic = $"ok: {geo.Positions.Length} verts, {geo.MeshesUsed} meshes " +
                         $"({geo.SkinnedMeshes} skinned), {geo.ByBone.Count} bones, " +
                         $"extent {extent:F2} m, v{geo.Version:X}";
        return true;
    }

    /// True if this mesh is a normal renderable mesh rather than a shadow,
    /// water or glass variant. Compared by name on purpose: whether MeshType
    /// sits in the namespace or nests inside Mesh differs between Lumina
    /// revisions, and this runs once per mesh so the cost is irrelevant.
    private static bool IsMainMesh(LuminaMesh mesh)
    {
        var types = mesh.Types;
        if (types == null || types.Length == 0) return true;      // unknown: keep it

        foreach (var t in types)
            if (string.Equals(t.ToString(), "Main", StringComparison.Ordinal))
                return true;

        return false;
    }

    // ---- file access ----------------------------------------------------

    /// Rooted path == Penumbra redirected this to a loose file on disk.
    /// Anything else is a game path and comes out of the sqpack.
    private static MdlFile? ReadMdl(string path)
    {
        if (!Path.IsPathRooted(path))
            return Svc.Data.GetFile<MdlFile>(path);

        if (!File.Exists(path)) return null;

        // Lumina's own disk loader has historically thrown on models because it
        // leaves FileInfo unset. Try it anyway in case this build is fixed.
        try
        {
            var viaApi = Svc.Data.GameData.GetFileFromDisk<MdlFile>(path);
            if (viaApi?.Meshes != null) return viaApi;
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[BoneCensor] GetFileFromDisk failed ({ex.GetType().Name}), " +
                          "building MdlFile manually.");
        }

        return FromBytes(File.ReadAllBytes(path));
    }

    /// FileResource.LoadFile() is public and only reads Data and Reader, so the
    /// whole disk-loading problem reduces to populating those two members.
    private static MdlFile? FromBytes(byte[] bytes)
    {
        var mdl = new MdlFile();

        if (!SetMember(mdl, "Data", bytes))
        {
            Svc.Log.Error("[BoneCensor] Could not set FileResource.Data - Lumina layout changed.");
            return null;
        }

        if (!SetMember(mdl, "Reader", new LuminaBinaryReader(new MemoryStream(bytes))))
        {
            Svc.Log.Error("[BoneCensor] Could not set FileResource.Reader - Lumina layout changed.");
            return null;
        }

        mdl.LoadFile();
        return mdl;
    }

    /// Properties are `public { get; internal set; }`, so go through the
    /// non-public setter, and fall back to the compiler's backing field.
    private static bool SetMember(FileResource target, string name, object value)
    {
        var t = typeof(FileResource);

        var prop = t.GetProperty(name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        var setter = prop?.GetSetMethod(nonPublic: true);
        if (setter != null)
        {
            setter.Invoke(target, new[] { value });
            return true;
        }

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
