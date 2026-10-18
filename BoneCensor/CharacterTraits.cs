using System;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;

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

    public static CharacterTraits Read(ICharacter chr)
    {
        var c = chr.Customize;                 // 26-byte customize array
        return c is { Length: > 0x17 } ? new CharacterTraits(c) : default;
    }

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
