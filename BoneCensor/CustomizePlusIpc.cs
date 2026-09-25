using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Ipc;
using Newtonsoft.Json.Linq;

namespace BoneCensor;

internal sealed class CustomizePlusIpc
{
    private readonly ICallGateSubscriber<(int, int)> version;
    private readonly ICallGateSubscriber<ushort, (int, Guid?)> activeId;
    private readonly ICallGateSubscriber<Guid, (int, string?)> byId;

    // objectIndex -> (profile guid, bone -> scaling), refreshed lazily.
    private readonly Dictionary<ushort, (Guid Id, Dictionary<string, Vector3> Bones, DateTime At)> cache = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);

    public string? LastJson { get; private set; }   // for /censor cpdump

    public CustomizePlusIpc()
    {
        version  = Svc.Pi.GetIpcSubscriber<(int, int)>("CustomizePlus.General.GetApiVersion");
        activeId = Svc.Pi.GetIpcSubscriber<ushort, (int, Guid?)>(
                       "CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        byId     = Svc.Pi.GetIpcSubscriber<Guid, (int, string?)>(
                       "CustomizePlus.Profile.GetByUniqueId");
    }

    public bool Available
    {
        get { try { return version.InvokeFunc().Item1 >= 6; } catch { return false; } }
    }

    /// Extra scale factor for a bone beyond what the pose already shows.
    /// Returns Vector3.One when C+ is absent or the bone is untouched.
    public Vector3 GetScaling(ushort objectIndex, string bone)
    {
        if (!TryGet(objectIndex, out var bones)) return Vector3.One;
        return bones.TryGetValue(bone, out var s) ? s : Vector3.One;
    }

    private bool TryGet(ushort idx, out Dictionary<string, Vector3> bones)
    {
        bones = null!;
        var now = DateTime.UtcNow;
        if (cache.TryGetValue(idx, out var e) && now - e.At < Ttl) { bones = e.Bones; return true; }

        try
        {
            var (ec, guid) = activeId.InvokeFunc(idx);
            if (ec != 0 || guid is null || guid == Guid.Empty)
            {
                cache[idx] = (Guid.Empty, new(), now);
                bones = cache[idx].Bones;
                return true;
            }

            if (cache.TryGetValue(idx, out var prev) && prev.Id == guid.Value)
            {
                cache[idx] = (prev.Id, prev.Bones, now);
                bones = prev.Bones;
                return true;
            }

            var (ec2, json) = byId.InvokeFunc(guid.Value);
            LastJson = json;
            var parsed = (ec2 == 0 && json != null) ? Parse(json) : new();
            cache[idx] = (guid.Value, parsed, now);
            bones = parsed;
            return true;
        }
        catch (Exception ex)
        {
            Svc.Log.Debug(ex, "C+ IPC unavailable");
            return false;
        }
    }

    /// Shape-tolerant: walks the whole tree looking for anything that pairs a
    /// bone-like name with a Scaling/X-Y-Z triple. Survives IPC schema changes.
    private static Dictionary<string, Vector3> Parse(string json)
    {
        var result = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        try
        {
            foreach (var tok in JToken.Parse(json).SelectTokens("$..*"))
            {
                if (tok is not JProperty p) continue;
                if (!p.Name.StartsWith("j_", StringComparison.Ordinal) &&
                    !p.Name.StartsWith("n_", StringComparison.Ordinal) &&
                    !p.Name.StartsWith("iv_", StringComparison.Ordinal)) continue;

                var sc = p.Value["Scaling"] ?? p.Value["scaling"];
                if (sc == null) continue;

                result[p.Name] = new Vector3(
                    sc.Value<float?>("X") ?? 1f,
                    sc.Value<float?>("Y") ?? 1f,
                    sc.Value<float?>("Z") ?? 1f);
            }
        }
        catch (Exception ex) { Svc.Log.Debug(ex, "C+ profile parse failed"); }
        return result;
    }
}
