using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;

using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneCensor;

[Flags]
public enum RaceMask : ushort
{
    None = 0,
    Hyur = 1 << 0, Elezen = 1 << 1, Lalafell = 1 << 2, Miqote = 1 << 3,
    Roegadyn = 1 << 4, AuRa = 1 << 5, Hrothgar = 1 << 6, Viera = 1 << 7,
    All = 0xFF,
}

public enum GenderFilter { Any, MasculineOnly, FeminineOnly }

internal static class PlayerKey
{
    /// "Name@World" for players, the bare name for NPCs, null when nameless.
    /// Unlike GameObjectId this survives zoning and relogging.
    public static string? For(ICharacter chr)
    {
        var name = chr.Name.TextValue;
        if (string.IsNullOrEmpty(name)) return null;

        var world = chr is IPlayerCharacter pc ? pc.HomeWorld.ValueNullable?.Name.ExtractText() : null;
        return string.IsNullOrEmpty(world) ? name : $"{name}@{world}";
    }
}

/// A character's name and PlayerKey, decoded once and kept while the name
/// bytes in game memory and the home world still match. Both used to be
/// decoded for every character every frame. Draw thread only.
internal static unsafe class NameCache
{
    private sealed class Entry
    {
        public byte[] Raw = Array.Empty<byte>();
        public uint World;
        public string Name = string.Empty;
        public string? Key;
        public bool KeyRead;
    }

    private static readonly Dictionary<nint, Entry> Entries = new();

    public static string Name(ICharacter chr) => Get(chr).Name;

    /// PlayerKey.For, cached.
    public static string? Key(ICharacter chr)
    {
        var e = Get(chr);
        if (!e.KeyRead)
        {
            e.Key = PlayerKey.For(chr);
            e.KeyRead = true;
        }

        return e.Key;
    }

    private static Entry Get(ICharacter chr)
    {
        var go = (CSGameObject*)chr.Address;
        ReadOnlySpan<byte> raw = go->Name;
        var end = raw.IndexOf((byte)0);
        if (end >= 0) raw = raw[..end];

        var world = chr is IPlayerCharacter pc ? pc.HomeWorld.RowId : 0;
        if (Entries.TryGetValue(chr.Address, out var e) && e.World == world && raw.SequenceEqual(e.Raw)) return e;

        // Characters come and go; start over rather than track which left.
        if (Entries.Count > 2048) Entries.Clear();
        Entries[chr.Address] = e = new Entry { Raw = raw.ToArray(), World = world, Name = chr.Name.TextValue };
        return e;
    }
}

/// Public, not internal: CensorRule.OffsetFor takes one of these, and a public
/// method on a public class cannot expose an internal type (CS0051).
public readonly struct CharacterTraits
{
    public readonly byte Race, Gender, ModelType, Height, Tribe, Bust;
    public readonly bool Valid;

    /// 0 at slider 0, 1 at slider 100.
    public float BustNorm => Bust / 100f;
    public float HeightNorm => Height / 100f;

    public RaceMask Mask => Race is >= 1 and <= 8 ? (RaceMask)(1 << (Race - 1)) : RaceMask.None;

    /// Key for per-race offset overrides, e.g. "3:1" = feminine Lalafell.
    public string Key => $"{Race}:{Gender}";

    private CharacterTraits(ReadOnlySpan<byte> c)
    {
        Race      = c[0x00];
        Gender    = c[0x01];
        ModelType = c[0x02];
        Height    = c[0x03];
        Tribe     = c[0x04];
        Bust      = c[0x17];
        Valid     = true;
    }

    /// The appearance actually drawn. Sync services (LightLess, PlayerSync and
    /// the like) apply another player's Glamourer appearance to their model
    /// only, so the character's own data keeps the race and body they have
    /// on the server; the drawn human model has what's on screen. The
    /// character's data is the fallback while there's no model.
    /// Read in place: ICharacter.Customize copies the array on every call,
    /// and this runs for every character every frame.
    public static unsafe CharacterTraits Read(ICharacter chr)
    {
        if (chr.Address == nint.Zero) return default;

        var character = (CSCharacter*)chr.Address;
        var draw = character->GameObject.DrawObject;
        ReadOnlySpan<byte> c =
            draw != null && draw->Object.GetObjectType() == ObjectType.CharacterBase &&
            ((CharacterBase*)draw)->GetModelType() == CharacterBase.ModelType.Human
                ? ((Human*)draw)->Customize.Data
                : character->DrawData.CustomizeData.Data;
        return FromCustomize(c);
    }

    /// From the customize bytes; invalid when there are too few.
    internal static CharacterTraits FromCustomize(ReadOnlySpan<byte> c)
        => c.Length > 0x17 ? new CharacterTraits(c) : default;

    public bool Passes(Configuration cfg)
    {
        if (!Valid) return !cfg.SkipUnknownRace;
        if ((cfg.Races & Mask) == 0) return false;

        // 0 = masculine, 1 = feminine.
        if (cfg.Gender == GenderFilter.MasculineOnly && Gender != 0) return false;
        if (cfg.Gender == GenderFilter.FeminineOnly  && Gender != 1) return false;

        return Bust >= cfg.MinBust;
    }
}
