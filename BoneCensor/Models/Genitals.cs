using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

/// What a character has between their legs. Values are fixed; append only.
[Flags]
public enum Genitalia : byte
{
    None = 0,
    Penis = 1 << 0,
    Vagina = 1 << 1,
}

/// "Only if they have": a region's or the Scope tab's condition on Genitalia.
/// Values are fixed so saved configs keep their meaning; append only.
public enum GenitalFilter { Any, Penis, Vagina }

/// Reads from a character's loaded models whether they have a penis, a
/// vagina or both, whatever their body type: a feminine body with Yet Another
/// Hotdog has a penis. Genital mods skin them to IVCS bones of their own, so
/// it's whether any visible part of a model is skinned to those. Without any,
/// as on a vanilla body, it goes by body type. Kept in memory per character
/// and checked again when the outfit or its visible parts change.
/// Draw thread only; the reading itself runs on a worker.
internal sealed unsafe class Genitals
{
    /// Checks reading models at once. They share the model cache with the
    /// automatic fit, so a crowd is worked through a few at a time.
    private const int MaxRunning = 2;

    /// How often a character's models are looked at again.
    private const long OutfitCheckMs = 2000;

    /// Characters not seen for this long are forgotten.
    private const long ForgetMs = 60_000;

    /// Vertices skinned to a part's bones before it counts. A stray few are
    /// a seam or a weight painting slip, not the part.
    private const int MinVertices = 20;

    /// The least weight a vertex has on the bones to count for them.
    private const float MinWeight = 0.3f;

    // IVCS bone name starts: the shaft, its flaccid physics and the testicles;
    // the vagina, the labia and the clitoris.
    private static readonly string[] PenisBones = { "iv_ochinko", "iv_funyachin", "iv_kougan" };
    private static readonly string[] VaginaBones = { "iv_omanko", "iv_inshin", "iv_kuritto" };

    private sealed class Character
    {
        public string Models = string.Empty;
        public long CheckedAt;
        public long SeenAt;
        public Task<Genitalia>? Task;
        public Genitalia Found;
    }

    private readonly Dictionary<ulong, Character> characters = new();
    private readonly List<Task> running = new(MaxRunning);
    private long now;

    public int Known
    {
        get
        {
            var n = 0;
            foreach (var c in characters.Values)
                if (c.Found != Genitalia.None) n++;
            return n;
        }
    }

    public int Running => running.Count;

    public void ForgetAll() => characters.Clear();

    /// Once per frame, before any For.
    public void BeginFrame()
    {
        now = Environment.TickCount64;
        running.RemoveAll(t => t.IsCompleted);
        if (characters.Count == 0) return;

        List<ulong>? stale = null;
        foreach (var (id, c) in characters)
            if (now - c.SeenAt > ForgetMs) (stale ??= new()).Add(id);
        if (stale != null)
            foreach (var id in stale) characters.Remove(id);
    }

    public static bool Matches(GenitalFilter filter, Genitalia g) => filter switch
    {
        GenitalFilter.Penis  => (g & Genitalia.Penis) != 0,
        GenitalFilter.Vagina => (g & Genitalia.Vagina) != 0,
        _                    => true,
    };

    /// By body type: 0 masculine, 1 feminine, anything else either.
    public static Genitalia ByBodyType(int gender) => gender switch
    {
        0 => Genitalia.Penis,
        1 => Genitalia.Vagina,
        _ => Genitalia.Penis | Genitalia.Vagina,
    };

    /// What the character has, read from their models once that's done.
    /// Until then, and when their models have none, by body type.
    public Genitalia For(ICharacter chr, in CharacterTraits traits)
    {
        var guess = ByBodyType(traits.Valid ? traits.Gender : -1);

        if (!characters.TryGetValue(chr.GameObjectId, out var c))
            characters[chr.GameObjectId] = c = new Character();
        c.SeenAt = now;

        if (c.CheckedAt == 0 || now - c.CheckedAt > OutfitCheckMs)
        {
            var models = Models(chr);
            if (models.Key != c.Models && (c.Task == null || c.Task.IsCompleted) && running.Count < MaxRunning)
            {
                // Checked again only once one can start, so nothing is missed.
                c.CheckedAt = now;
                c.Models = models.Key;
                c.Found = Genitalia.None;
                c.Task = models.Paths.Count == 0 ? null : Jobs.Run(Jobs.Kind.GenitalsRead, () => Read(models.Paths, models.Attributes));
                if (c.Task != null) running.Add(c.Task);
            }
            else if (models.Key == c.Models)
            {
                c.CheckedAt = now;
            }
        }

        if (c.Task is { IsCompleted: true } task)
        {
            c.Task = null;
            if (task.IsCompletedSuccessfully)
            {
                c.Found = task.Result;
                Svc.Log.Debug($"[BoneCensor] Genitals of {NameCache.Name(chr)}: " +
                              (c.Found == Genitalia.None ? "none in their models, going by body type"
                                                         : c.Found.ToString().ToLowerInvariant()));
            }
            else
            {
                Svc.Log.Debug(task.Exception!, $"[BoneCensor] Reading the genitals of {NameCache.Name(chr)} failed");
            }
        }

        return c.Found != Genitalia.None ? c.Found : guess;
    }

    /// Worker thread: which parts the visible vertices are skinned to.
    private static Genitalia Read(List<string> paths, List<uint> attributes)
    {
        var penis = 0;
        var vagina = 0;

        for (var m = 0; m < paths.Count; m++)
        {
            var geo = MeshExtents.LoadCached(paths[m]);
            if (geo == null || !geo.HasVertices) continue;

            var visible = geo.VertexAttributes;
            foreach (var (bone, weighted) in geo.ByBone)
            {
                var isPenis = StartsWithAny(bone, PenisBones);
                if (!isPenis && !StartsWithAny(bone, VaginaBones)) continue;

                var n = 0;
                foreach (var wv in weighted)
                {
                    if (wv.Weight < MinWeight) continue;
                    // A part the outfit hides, like a penis switched off by
                    // an attribute, doesn't count.
                    if (visible != null && !MeshCover.Visible(visible[wv.Index], attributes[m])) continue;
                    n++;
                }

                if (isPenis) penis += n;
                else vagina += n;
            }
        }

        return (penis >= MinVertices ? Genitalia.Penis : Genitalia.None) |
               (vagina >= MinVertices ? Genitalia.Vagina : Genitalia.None);
    }

    private static bool StartsWithAny(string bone, string[] starts)
    {
        foreach (var s in starts)
            if (bone.StartsWith(s, StringComparison.Ordinal)) return true;
        return false;
    }

    /// The character's models and which of their parts are switched on, and
    /// a key that changes with either.
    private static (string Key, List<string> Paths, List<uint> Attributes) Models(ICharacter chr)
    {
        var paths = new List<string>(8);
        var attributes = new List<uint>(8);

        var go = (CSGameObject*)chr.Address;
        if (go == null || go->DrawObject == null ||
            go->DrawObject->Object.GetObjectType() != ObjectType.CharacterBase)
            return (string.Empty, paths, attributes);

        var cb = (CharacterBase*)go->DrawObject;
        var key = new StringBuilder(256);
        for (var i = 0; i < cb->SlotCount; i++)
        {
            var model = cb->Models[i];
            if (model == null || model->ModelResourceHandle == null) continue;

            var path = model->ModelResourceHandle->ResourceHandle.FileName.ToString();
            if (string.IsNullOrWhiteSpace(path)) continue;

            paths.Add(path);
            attributes.Add(model->EnabledAttributeIndexMask);
            key.Append(path).Append('#').Append(model->EnabledAttributeIndexMask).Append('|');
        }

        return (key.ToString(), paths, attributes);
    }
}
