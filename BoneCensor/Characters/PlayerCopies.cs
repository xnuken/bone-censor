using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;

using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace BoneCensor;

/// The game shows players in cutscenes through copies that aren't player
/// objects, and group pose adds copies of its own. A copy carries its
/// player's name and appearance, so it is matched back to them by both.
/// Draw thread only.
internal sealed unsafe class PlayerCopies
{
    private readonly Dictionary<(string Name, ulong Look), ICharacter> players = new();
    private bool listed;
    private (string Name, ulong Look) me;

    /// Once per frame, before any lookup.
    public void BeginFrame(ICharacter local)
    {
        players.Clear();
        listed = false;
        me = (NameCache.Name(local), Look(local));
    }

    /// The player `chr` is or stands in for; null for everyone else.
    public ICharacter? PlayerFor(ICharacter chr)
    {
        if (chr.ObjectKind == ObjectKind.Pc) return chr;

        var name = NameCache.Name(chr);
        if (name.Length == 0) return null;

        if (!listed)
        {
            listed = true;
            foreach (var o in Svc.Objects)
                if (o is ICharacter { ObjectKind: ObjectKind.Pc } pc)
                    players.TryAdd((NameCache.Name(pc), Look(pc)), pc);
        }

        return players.TryGetValue((name, Look(chr)), out var player) ? player : null;
    }

    /// Whether `chr` is the local player or a copy of them.
    public bool IsMe(ICharacter chr, ulong myId)
        => chr.GameObjectId == myId || (NameCache.Name(chr) == me.Name && Look(chr) == me.Look);

    /// The character's own appearance data, not the drawn model's: a copy
    /// carries its player's data as is, while a sync service may dress the
    /// two models differently.
    private static ulong Look(ICharacter chr) => Look(((CSCharacter*)chr.Address)->DrawData.CustomizeData.Data);

    /// FNV-1a over the appearance bytes.
    internal static ulong Look(ReadOnlySpan<byte> customize)
    {
        var h = 14695981039346656037UL;
        foreach (var b in customize)
        {
            h ^= b;
            h *= 1099511628211UL;
        }

        return h;
    }
}
