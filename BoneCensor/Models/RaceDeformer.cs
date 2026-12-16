using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// The game's racial bone deformer (chara/xls/boneDeformer/human.pbd).
///
/// Most races have no models of their own: a Miqo'te, Au Ra or Viera woman
/// wears the Midlander woman's (c0201), an Elezen or Roegadyn man the
/// Midlander man's (c0101), and body mods ship those two only. The game
/// reshapes such a model on the fly with one matrix per bone, from the race
/// the model was made for to the wearer's. A model's vertices are therefore
/// in the bind pose of the race in its file name, not of the character
/// wearing it: up to ~5 cm off for Miqo'te and Au Ra and ~20-30 cm for
/// Elezen, Roegadyn women and Hrothgar. Anything that pins vertices to the
/// wearer's skeleton (fits, mesh cover) has to reshape them first.
///
/// File layout: int count; count x (ushort race, ushort link, int offset,
/// float); count x link (short parent, short firstChild, short nextSibling,
/// ushort deformer). Each race's deformer at its offset: int bones; bones x
/// ushort name offset (from the deformer's start); padding to 4; bones x
/// 3x4 row-major float matrix, translation in the last column. A deformer
/// takes its parent race's model space to its own (checked against
/// Highlander men's own models, which match Midlander ones reshaped).
internal static class RaceDeformer
{
    internal sealed class Race
    {
        public int Parent = -1;
        public readonly Dictionary<string, Matrix4x4> Bones = new(StringComparer.Ordinal);
    }

    private static Dictionary<int, Race>? races;
    private static readonly object Gate = new();

    // Race code -> whether vanilla body models exist for it.
    private static readonly ConcurrentDictionary<int, bool> OwnModels = new();

    /// The race code (e.g. 1401, Au Ra woman) of the human model drawn for
    /// `chr`, which sync plugins may have changed from their own; 0 when it
    /// isn't a human model. Framework thread.
    public static unsafe int WearerOf(ICharacter chr)
    {
        var go = (CSGameObject*)chr.Address;
        if (go == null || go->DrawObject == null) return 0;
        if (go->DrawObject->Object.GetObjectType() != ObjectType.CharacterBase) return 0;
        var cb = (CharacterBase*)go->DrawObject;
        return cb->GetModelType() == CharacterBase.ModelType.Human ? ((Human*)cb)->RaceSexId : 0;
    }

    /// Parses the deformer file; for tests and for loading from game data.
    internal static Dictionary<int, Race> Parse(byte[] d)
    {
        var result = new Dictionary<int, Race>();
        if (d.Length < 4) return result;

        var n = BitConverter.ToInt32(d, 0);
        if (n <= 0 || 4 + n * 20 > d.Length) return result;

        var ids = new int[n];
        var offsets = new int[n];
        for (var i = 0; i < n; i++)
        {
            var o = 4 + i * 12;
            ids[i] = BitConverter.ToUInt16(d, o);
            offsets[i] = BitConverter.ToInt32(d, o + 4);
            result[ids[i]] = new Race();
        }

        // Links: each names a deformer and its parent link.
        var links = 4 + n * 12;
        var linkRace = new int[n];
        for (var i = 0; i < n; i++)
        {
            var def = BitConverter.ToUInt16(d, links + i * 8 + 6);
            linkRace[i] = def < n ? ids[def] : -1;
        }

        for (var i = 0; i < n; i++)
        {
            var parent = BitConverter.ToInt16(d, links + i * 8);
            if (linkRace[i] >= 0 && parent >= 0 && parent < n && linkRace[parent] >= 0)
                result[linkRace[i]].Parent = linkRace[parent];
        }

        for (var i = 0; i < n; i++)
        {
            var at = offsets[i];
            if (at <= 0 || at + 4 > d.Length) continue;     // the root has none

            var count = BitConverter.ToInt32(d, at);
            var mat = at + 4 + count * 2;
            if (mat % 4 != 0) mat += 4 - mat % 4;
            if (count <= 0 || mat + count * 48 > d.Length) continue;

            var bones = result[ids[i]].Bones;
            for (var b = 0; b < count; b++)
            {
                var name = at + BitConverter.ToUInt16(d, at + 4 + b * 2);
                var end = name;
                while (end < d.Length && d[end] != 0) end++;
                if (end <= name || end >= d.Length) continue;

                var m = new float[12];
                for (var k = 0; k < 12; k++) m[k] = BitConverter.ToSingle(d, mat + b * 48 + k * 4);

                // Row-major 3x4 -> System.Numerics' row-vector layout.
                bones[Encoding.ASCII.GetString(d, name, end - name)] = new Matrix4x4(
                    m[0], m[4], m[8], 0f,
                    m[1], m[5], m[9], 0f,
                    m[2], m[6], m[10], 0f,
                    m[3], m[7], m[11], 1f);
            }
        }

        return result;
    }

    private static Dictionary<int, Race> Races
    {
        get
        {
            lock (Gate)
            {
                if (races != null) return races;
                try
                {
                    var data = Svc.Data.GetFile("chara/xls/boneDeformer/human.pbd")?.Data;
                    races = data != null ? Parse(data) : new();
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "[BoneCensor] Racial deformer unreadable; models are measured unreshaped.");
                    races = new();
                }

                return races;
            }
        }
    }

    /// For tests: use this deformer data instead of the game's.
    internal static void UseForTests(Dictionary<int, Race> parsed, Func<int, bool> ownModels)
    {
        lock (Gate) races = parsed;
        OwnModels.Clear();
        ownModelsOverride = ownModels;
    }

    private static Func<int, bool>? ownModelsOverride;

    private static readonly Regex CodeInName = new(@"(?:^|[/\\_])c(\d{4})[a-z]\d{4}", RegexOptions.Compiled);
    private static readonly Regex CodeInFolder = new(@"chara/human/c(\d{4})/", RegexOptions.Compiled);

    /// The race code a model was made for, from its path ("c0201e0000_top.mdl");
    /// null when the name doesn't say, as with synced players' hashed files.
    public static int? RaceInPath(string path)
    {
        path = MdlGeometry.StripResourcePrefix(path).Replace('\\', '/');
        var file = path[(path.LastIndexOf('/') + 1)..];
        var m = CodeInName.Match(file);
        if (!m.Success) m = CodeInFolder.Match(path);
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    /// Human model slots below this are gear (head to rings); hair, face and
    /// tail or ears come after, and are always the wearer's own race's.
    public const int FirstOwnRaceSlot = 10;

    /// The race the model at `path` was made for, on a character of race
    /// `wearer`: its file name's, or else for gear the nearest race up the
    /// deformer's tree from the wearer that has models of its own, which is
    /// what the game falls back to and what body mods are made for.
    public static int SourceFor(string path, int wearer, bool gear)
    {
        if (RaceInPath(path) is { } named) return named;
        if (!gear) return wearer;

        var all = Races;
        for (var r = wearer; r > 0 && all.TryGetValue(r, out var race); r = race.Parent)
            if (HasOwnModels(r)) return r;
        return wearer;
    }

    private static bool HasOwnModels(int race)
        => OwnModels.GetOrAdd(race, r => ownModelsOverride?.Invoke(r) ??
                                         Svc.Data.FileExists($"chara/equipment/e0000/model/c{r:D4}e0000_top.mdl"));

    /// The races whose deformers take `source`'s models to `wearer`, the
    /// wearer's own last; empty when nothing is to be done, null when
    /// `source` isn't above `wearer` in the tree (no known way between).
    private static List<Race>? Chain(int source, int wearer)
    {
        var chain = new List<Race>(2);
        if (source == wearer) return chain;

        var all = Races;
        for (var r = wearer; all.TryGetValue(r, out var race); r = race.Parent)
        {
            if (r == source) { chain.Reverse(); return chain; }
            chain.Add(race);
            if (race.Parent < 0) break;
        }

        return null;
    }

    /// `geo` reshaped for a wearer of race `wearer`, or `geo` itself when
    /// it needs nothing (or there's no known way to reshape it). Each
    /// vertex moves by its bones' matrices blended by weight; a bone the
    /// deformer doesn't list (IVCS and other mod bones) takes its nearest
    /// listed ancestor's, through `parentOf`. Bone boxes are bone-local and
    /// stay as they are.
    ///
    /// A file named for its race is taken at its word. A gear file whose
    /// name says nothing (synced players' hashed files) may have been made
    /// for the borrowed body or for the wearer's own race, so each race up
    /// the tree is tried and the one whose joints land on the wearer's
    /// skeleton (`bind`) wins; see JointError. The note says which, and how
    /// far its joints sit from the bones, to check it by.
    public static MdlGeometry Reshape(MdlGeometry geo, string path, bool gear, int wearer,
                                      IReadOnlyDictionary<string, BoneXf> bind, Func<string, string?> parentOf,
                                      out string note)
    {
        note = string.Empty;
        if (wearer <= 0 || !geo.HasVertices) return geo;

        var source = SourceFor(path, wearer, gear);
        var guessed = gear && RaceInPath(path) == null;
        var tried = string.Empty;
        var positions = Deform(geo, source, wearer, parentOf);

        if (guessed && bind.Count > 0)
        {
            var best = (Source: source, Positions: positions, Error: JointError(geo, positions ?? geo.Positions, bind, parentOf));
            var scores = new List<string>();
            for (var r = wearer; Races.TryGetValue(r, out var race); r = race.Parent)
            {
                var p = r == source ? positions : Deform(geo, r, wearer, parentOf);
                var e = r == source ? best.Error : JointError(geo, p ?? geo.Positions, bind, parentOf);
                scores.Add($"c{r:D4} {Cm(e)}");

                // A clear win only: joints sit a few cm from where the
                // bone is drawn anyway, and races a cm apart are the same.
                if (float.IsFinite(e) && (!float.IsFinite(best.Error) || e < best.Error - 0.01f))
                    best = (r, p, e);
                if (race.Parent < 0) break;
            }

            source = best.Source;
            positions = best.Positions;
            tried = $", picked by joints ({string.Join(", ", scores)})";
        }

        if (positions == null)
        {
            note = Chain(source, wearer) == null ? $"c{source:D4} model on c{wearer:D4}: no deformer between them" : string.Empty;
            if (note.Length == 0 && guessed && tried.Length > 0) note = $"own race c{wearer:D4}{tried}";
            return geo;
        }

        var error = bind.Count > 0 ? JointError(geo, positions, bind, parentOf) : float.NaN;
        note = $"reshaped from c{source:D4} for c{wearer:D4}" +
               (tried.Length > 0 ? tried : float.IsFinite(error) ? $", joints {Cm(error)} from the bones" : string.Empty);
        return geo.WithPositions(positions, note);
    }

    private static string Cm(float metres) => float.IsFinite(metres) ? $"{metres * 100f:0.0} cm" : "n/a";

    /// The positions reshaped from `source` to `wearer`; null when there's
    /// nothing to do or no known way between them.
    private static Vector3[]? Deform(MdlGeometry geo, int source, int wearer, Func<string, string?> parentOf)
    {
        var chain = Chain(source, wearer);
        if (chain == null || chain.Count == 0) return null;

        // One matrix per bone, the chain's in order.
        var perBone = new Dictionary<string, Matrix4x4>(geo.ByBone.Count, StringComparer.Ordinal);
        foreach (var bone in geo.ByBone.Keys)
        {
            var m = Matrix4x4.Identity;
            foreach (var race in chain) m *= MatrixFor(race, bone, parentOf);
            perBone[bone] = m;
        }

        var sum = new Vector3[geo.Positions.Length];
        var weight = new float[geo.Positions.Length];
        foreach (var (bone, list) in geo.ByBone)
        {
            var m = perBone[bone];
            foreach (var wv in list)
            {
                sum[wv.Index] += Vector3.Transform(geo.Positions[wv.Index], m) * wv.Weight;
                weight[wv.Index] += wv.Weight;
            }
        }

        var moved = new Vector3[geo.Positions.Length];
        for (var i = 0; i < moved.Length; i++)
            moved[i] = weight[i] > 1e-4f ? sum[i] / weight[i] : geo.Positions[i];
        return moved;
    }

    /// How far the model's joints sit from the skeleton's bones. Where a
    /// bone's skin blends into its parent's, the vertices weighted to both
    /// ring the joint, so their centroid is about where the bone is. The
    /// median over every such joint, in metres; NaN with fewer than two.
    /// A model on the wrong race's proportions sits several cm off.
    internal static float JointError(MdlGeometry geo, Vector3[] positions, IReadOnlyDictionary<string, BoneXf> bind,
                                     Func<string, string?> parentOf)
    {
        const float Blend = 0.25f;
        var parentWeight = new float[positions.Length];
        var errors = new List<float>();

        foreach (var (bone, list) in geo.ByBone)
        {
            if (parentOf(bone) is not { } parent || !geo.ByBone.TryGetValue(parent, out var parentList)) continue;
            if (!bind.TryGetValue(bone, out var b)) continue;

            foreach (var wv in parentList) parentWeight[wv.Index] = wv.Weight;
            var sum = Vector3.Zero;
            var k = 0;
            foreach (var wv in list)
            {
                if (wv.Weight < Blend || parentWeight[wv.Index] < Blend) continue;
                sum += positions[wv.Index];
                k++;
            }

            foreach (var wv in parentList) parentWeight[wv.Index] = 0f;
            if (k >= 8) errors.Add(Vector3.Distance(sum / k, b.Pos));
        }

        if (errors.Count < 2) return float.NaN;
        errors.Sort();
        return errors[errors.Count / 2];
    }

    private static Matrix4x4 MatrixFor(Race race, string bone, Func<string, string?> parentOf)
    {
        string? b = bone;
        for (var guard = 0; b != null && guard < 64; guard++, b = parentOf(b))
            if (race.Bones.TryGetValue(b, out var m)) return m;
        return Matrix4x4.Identity;
    }
}
