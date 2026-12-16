using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using CSFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace BoneCensor;

public enum OcclusionMode { Off, Backface, BackfaceAndWorld, Full }

internal sealed unsafe class Occlusion
{
    private readonly Configuration cfg;

    private int rayBudget;
    private int frameCount;
    private long lastSummaryLog;
    private int verboseThisFrame;
    private bool warnedNoCollision;

    // Camera is read once per frame, not once per region.
    private bool camOk;
    private Vector3 cam;

    // Reason strings are only built when something will show them.
    private bool keepReasons;

    private struct Vis { public int Frames; public bool Hidden; }

    private readonly Dictionary<(ulong Actor, Guid Rule), Vis> state = new();
    private readonly Dictionary<(ulong Actor, Guid Rule), string> reasons = new();
    private readonly List<(Vector3 Base, float Radius, float Height, ulong Id)> actors = new();

    public Occlusion(Configuration cfg) => this.cfg = cfg;

    // ================= live counters =================

    public struct Stats
    {
        public int Tested, Drawn, Hidden;
        public int NoCamera, Backface, WorldBlocked, ActorBlocked, BudgetOut, Pending;
        public int RaysCast, RayHits;

        public void Reset() => this = default;
    }

    public Stats Frame;          // current frame, complete by the time the UI draws
    public Stats Prev;           // previous frame, for when the renderer early-outs

    public string ReasonFor(ulong actor, Guid rule)
        => reasons.TryGetValue((actor, rule), out var r) ? r : string.Empty;

    // ================= frame lifecycle =================

    public void BeginFrame()
    {
        PruneStale();

        Prev = Frame;
        Frame.Reset();

        rayBudget = cfg.RaysPerFrame;
        verboseThisFrame = 0;
        actors.Clear();

        keepReasons = (cfg.DebugMarkers && cfg.DebugShowReasonText) || cfg.DebugVerboseOcclusion;
        if (!keepReasons && reasons.Count > 0) reasons.Clear();

        camOk = cfg.Occlusion != OcclusionMode.Off && CameraInfo.TryGet(out cam);

        if (cfg.Occlusion == OcclusionMode.Full)
        {
            // The local player is left out: in third person the camera sits
            // behind them, so every ray to someone in front would clip their
            // cylinder and hide that person's censors.
            var myId = Svc.Objects.LocalPlayer?.GameObjectId;

            foreach (var o in Svc.Objects)
            {
                if (o is not ICharacter c) continue;
                if (c.GameObjectId == myId) continue;
                if (c.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc
                                         or ObjectKind.EventNpc or ObjectKind.Cutscene)) continue;

                actors.Add((c.Position, MathF.Max(c.HitboxRadius * 0.45f, 0.22f), 1.9f, c.GameObjectId));
            }
        }

        LogSummaryIfDue();
    }

    private void PruneStale()
    {
        if (++frameCount % 600 != 0) return;      // ~every 10 s at 60 fps

        var live = new HashSet<ulong>();
        foreach (var o in Svc.Objects)
            if (o is ICharacter c) live.Add(c.GameObjectId);

        var rules = new HashSet<Guid>();
        foreach (var r in cfg.Rules) rules.Add(r.Id);

        foreach (var k in new List<(ulong, Guid)>(state.Keys))
        {
            // A blanket rule's copies keep state under Ids of their own.
            if (live.Contains(k.Item1) && rules.Contains(RuleSides.SourceOf(k.Item2))) continue;
            state.Remove(k);
            reasons.Remove(k);
        }
    }

    public void ForgetAll()
    {
        state.Clear();
        reasons.Clear();
    }

    // ================= public query =================

    /// True if the region should be censored. Fails closed: uncertain -> true.
    public bool ShouldDraw(ulong actorId, Guid ruleId, Vector3 point, Vector3 normal, float radius)
    {
        Frame.Tested++;
        var key = (actorId, ruleId);

        if (cfg.Occlusion == OcclusionMode.Off)
        {
            Frame.Drawn++;
            if (keepReasons) reasons[key] = "off";
            return true;
        }

        if (!camOk)
        {
            Frame.NoCamera++;
            Frame.Drawn++;
            if (keepReasons) reasons[key] = "no-cam";
            return true;
        }

        var visible = IsVisible(actorId, cam, point, normal, radius, out var why);

        state.TryGetValue(key, out var v);
        if (visible)
        {
            v.Frames = 0;                       // reveal instantly
            v.Hidden = false;
        }
        else if (++v.Frames >= cfg.HideAfterFrames)
        {
            v.Hidden = true;
        }

        state[key] = v;

        var draw = !v.Hidden;

        if (draw)
        {
            Frame.Drawn++;
            if (!visible) Frame.Pending++;
        }
        else
        {
            Frame.Hidden++;
        }

        if (keepReasons)
            reasons[key] = !draw ? why : visible ? "ok" : $"{why} {v.Frames}/{cfg.HideAfterFrames}";

        if (cfg.DebugVerboseOcclusion && verboseThisFrame < 8)
        {
            verboseThisFrame++;
            Svc.Log.Debug($"[BoneCensor] occl actor={actorId:X} rule={ruleId.ToString()[..8]} " +
                          $"draw={draw} why={reasons[key]} " +
                          $"pt={point:F2} nrm={Vector3.Normalize(normal):F2} r={radius:F3} " +
                          $"cam={cam:F2}");
        }

        return draw;
    }

    // ================= tests =================

    private bool IsVisible(ulong actorId, Vector3 cam, Vector3 point, Vector3 normal,
                           float radius, out string why)
    {
        why = "ok";

        var delta = point - cam;
        var dist = delta.Length();
        if (dist < 0.1f) return true;
        var dir = delta / dist;

        // --- Test 1: backface -------------------------------------------
        if (normal.LengthSquared() > 1e-6f)
        {
            var bias = MathF.Min(radius / dist, 0.5f) + cfg.BackfaceSlack;
            if (Vector3.Dot(Vector3.Normalize(normal), -dir) < -bias)
            {
                Frame.Backface++;
                why = "backface";
                return false;
            }
        }

        if (cfg.Occlusion == OcclusionMode.Backface) return true;

        // --- Tests 2 & 3: visible if ANY sample is unblocked -------------
        Span<Vector3> samples = stackalloc Vector3[5];
        var n = BuildSamples(samples, point, radius, dir);

        var sawActor = false;
        var sawWall = false;

        for (var i = 0; i < n; i++)
        {
            var p = samples[i];

            if (cfg.Occlusion == OcclusionMode.Full && BlockedByActor(cam, p, actorId))
            {
                sawActor = true;
                continue;
            }

            if (rayBudget <= 0)
            {
                Frame.BudgetOut++;
                why = "budget";
                return true;                     // out of budget -> censor
            }

            rayBudget--;
            Frame.RaysCast++;

            if (WorldBlocked(cam, p)) { sawWall = true; continue; }

            return true;
        }

        if (sawWall) { Frame.WorldBlocked++; why = "wall"; }
        else if (sawActor) { Frame.ActorBlocked++; why = "actor"; }
        else { why = "blocked"; }

        return false;
    }

    /// Centre plus four points spread across the sphere's camera-facing side.
    private static int BuildSamples(Span<Vector3> dst, Vector3 c, float r, Vector3 viewDir)
    {
        dst[0] = c;

        var up = MathF.Abs(viewDir.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
        var t1 = Vector3.Normalize(Vector3.Cross(viewDir, up));
        var t2 = Vector3.Normalize(Vector3.Cross(viewDir, t1));
        var s = r * 0.7f;

        dst[1] = c + t1 * s;
        dst[2] = c - t1 * s;
        dst[3] = c + t2 * s;
        dst[4] = c - t2 * s;
        return 5;
    }

    // ================= world geometry =================

    private bool WorldBlocked(Vector3 from, Vector3 to)
    {
        var delta = to - from;
        var dist = delta.Length();
        if (dist < 0.2f) return false;
        var dir = delta / dist;

        // Stop short of the surface so the character's own collision volume
        // cannot report itself as an occluder.
        var maxDist = dist - cfg.RayEpsilon;
        if (maxDist <= 0.1f) return false;

        var fw = CSFramework.Instance();
        if (fw == null) { WarnNoCollision("Framework.Instance() == null"); return false; }

        var coll = fw->BGCollisionModule;
        if (coll == null) { WarnNoCollision("BGCollisionModule == null"); return false; }

        var hit = default(RaycastHit);
        var flags = stackalloc int[3];     // all zero = plain ray, no material filter
        var origin = from;

        if (!coll->RaycastMaterialFilter(&hit, &origin, &dir, maxDist, cfg.RayLayerMask, flags))
            return false;

        var blocked = hit.Distance > 0.05f && hit.Distance < maxDist;
        if (blocked) Frame.RayHits++;
        return blocked;
    }

    private void WarnNoCollision(string reason)
    {
        if (warnedNoCollision) return;
        warnedNoCollision = true;
        Svc.Log.Warning($"[BoneCensor] World occlusion disabled: {reason}. " +
                        "Only the backface test will run.");
    }

    // ================= other characters =================

    private bool BlockedByActor(Vector3 from, Vector3 to, ulong selfId)
    {
        foreach (var (b, rad, h, id) in actors)
        {
            if (id == selfId) continue;
            if (SegmentHitsCylinder(from, to, b, rad, h)) return true;
        }

        return false;
    }

    /// Infinite-cylinder test clamped to a height band. Deliberately generous.
    private static bool SegmentHitsCylinder(Vector3 a, Vector3 b, Vector3 baseP, float r, float h)
    {
        var d = b - a;
        var m = new Vector2(a.X - baseP.X, a.Z - baseP.Z);
        var n = new Vector2(d.X, d.Z);

        var nn = Vector2.Dot(n, n);
        if (nn < 1e-6f) return false;

        var t = Math.Clamp(-Vector2.Dot(m, n) / nn, 0f, 1f);
        if ((m + n * t).LengthSquared() > r * r) return false;

        var y = a.Y + d.Y * t;
        return y >= baseP.Y - 0.1f && y <= baseP.Y + h;
    }

    // ================= logging =================

    private void LogSummaryIfDue()
    {
        if (!cfg.DebugLogging) return;

        var now = Environment.TickCount64;
        var interval = (long)(MathF.Max(cfg.DebugLogInterval, 0.25f) * 1000f);
        if (now - lastSummaryLog < interval) return;
        lastSummaryLog = now;

        var s = Prev;
        Svc.Log.Information(
            $"[BoneCensor] occl mode={cfg.Occlusion} cam={CameraInfo.Status} | " +
            $"tested={s.Tested} drawn={s.Drawn} hidden={s.Hidden} | " +
            $"nocam={s.NoCamera} backface={s.Backface} wall={s.WorldBlocked} " +
            $"actor={s.ActorBlocked} budget={s.BudgetOut} pending={s.Pending} | " +
            $"rays={s.RaysCast} hits={s.RayHits} | tracked={state.Count}");
    }

    /// One-shot dump for the UI button.
    public void Diagnose()
    {
        Svc.Log.Information("---- BoneCensor occlusion diagnostics ----");
        Svc.Log.Information($"mode={cfg.Occlusion} slack={cfg.BackfaceSlack:F2} " +
                            $"eps={cfg.RayEpsilon:F2} hideAfter={cfg.HideAfterFrames} " +
                            $"raysPerFrame={cfg.RaysPerFrame} layerMask={cfg.RayLayerMask}");

        var s = Frame.Tested > 0 ? Frame : Prev;
        Svc.Log.Information($"last frame: tested={s.Tested} drawn={s.Drawn} hidden={s.Hidden} " +
                            $"nocam={s.NoCamera} backface={s.Backface} wall={s.WorldBlocked} " +
                            $"actor={s.ActorBlocked} budget={s.BudgetOut} pending={s.Pending} " +
                            $"rays={s.RaysCast} hits={s.RayHits}");
        Svc.Log.Information($"tracked regions={state.Count}, actor capsules={actors.Count}");

        if (!keepReasons)
            Svc.Log.Information("  (per-region reasons are only kept while debug markers + verdict text " +
                                "or verbose logging are on)");

        var shown = 0;
        foreach (var (k, r) in reasons)
        {
            if (shown++ >= 20) break;
            Svc.Log.Information($"  actor={k.Actor:X} rule={k.Rule.ToString()[..8]} -> {r}");
        }

        Svc.Log.Information("---- end occlusion diagnostics ----");
        CameraInfo.Diagnose();
    }
}
