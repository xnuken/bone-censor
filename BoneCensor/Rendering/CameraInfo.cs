using System;
using System.Numerics;
using CtrlCameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace BoneCensor;

internal static unsafe class CameraInfo
{
    public enum Strategy { None, Direct, Transposed }

    private static Strategy strategy = Strategy.None;
    private static bool calibrated;
    private static long lastFailLog;

    // ---- public state, surfaced in Accuracy > Occlusion --------------------

    public static bool Calibrated => calibrated;
    public static Strategy Mode => strategy;
    public static string Status { get; private set; } = "not attempted yet";
    public static Vector3 Last { get; private set; }
    public static int Attempts { get; private set; }
    public static int Successes { get; private set; }

    // ---- main entry point ----------------------------------------------

    public static bool TryGet(out Vector3 pos)
    {
        pos = default;
        Attempts++;

        if (!TryRawView(out var vm, out var err))
        {
            Fail(err);
            return false;
        }

        // THE fixup. FFXIV does not keep 1.0 in M44; without this the matrix
        // inverts to a garbage translation and every plausibility check fails.
        vm.M44 = 1.0f;

        if (!calibrated)
        {
            if (TryExtract(vm, out var a))
            {
                strategy = Strategy.Direct;
            }
            else if (TryExtract(Matrix4x4.Transpose(vm), out a))
            {
                strategy = Strategy.Transposed;
            }
            else
            {
                Fail("inversion produced no plausible position (direct or transposed)");
                return false;
            }

            calibrated = true;
            pos = a;
            Last = a;
            Successes++;
            Status = $"calibrated ({strategy})";
            Svc.Log.Information(
                $"[BoneCensor] Camera calibrated: {strategy}, pos={a:F2}, " +
                $"dist to player={DistToPlayer(a):F2} m");
            return true;
        }

        var use = strategy == Strategy.Transposed ? Matrix4x4.Transpose(vm) : vm;

        if (!TryExtract(use, out pos))
        {
            // Something changed under us (zone, gpose, patch). Re-latch next frame.
            calibrated = false;
            Fail($"strategy {strategy} stopped yielding a plausible position; will recalibrate");
            return false;
        }

        Last = pos;
        Successes++;
        return true;
    }

    // ---- diagnostics ----------------------------------------------------

    /// Dumps everything to the log in one go. Wired to the UI button.
    public static void Diagnose()
    {
        Svc.Log.Information("---- BoneCensor camera diagnostics ----");

        var cm = CtrlCameraManager.Instance();
        Svc.Log.Information($"CameraManager.Instance() = 0x{(nint)cm:X}");
        if (cm == null) { Svc.Log.Information("---- end (no manager) ----"); return; }

        var active = cm->GetActiveCamera();
        Svc.Log.Information($"GetActiveCamera()        = 0x{(nint)active:X}");
        if (active == null) { Svc.Log.Information("---- end (no active camera) ----"); return; }

        Matrix4x4 raw = active->CameraBase.SceneCamera.ViewMatrix;
        Svc.Log.Information($"raw M44 = {raw.M44:F6}  (must be forced to 1.0 before inverting)");
        Svc.Log.Information($"raw row3 = {raw.M41:F3}, {raw.M42:F3}, {raw.M43:F3}, {raw.M44:F3}");

        var fixedUp = raw;
        fixedUp.M44 = 1.0f;

        LogCandidate("raw / direct",      raw);
        LogCandidate("raw / transposed",  Matrix4x4.Transpose(raw));
        LogCandidate("M44=1 / direct",    fixedUp);
        LogCandidate("M44=1 / transposed", Matrix4x4.Transpose(fixedUp));

        var me = Svc.Objects.LocalPlayer;
        Svc.Log.Information(me == null
            ? "LocalPlayer = null"
            : $"LocalPlayer at {me.Position:F2}");

        Svc.Log.Information($"state: calibrated={calibrated}, strategy={strategy}, " +
                            $"attempts={Attempts}, successes={Successes}, status='{Status}'");
        Svc.Log.Information("---- end camera diagnostics ----");
    }

    private static void LogCandidate(string label, Matrix4x4 m)
    {
        if (!Matrix4x4.Invert(m, out var inv))
        {
            Svc.Log.Information($"  {label,-18}: NOT INVERTIBLE");
            return;
        }

        var p = inv.Translation;
        var finite = float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
        Svc.Log.Information($"  {label,-18}: {p:F2}  finite={finite}  " +
                            $"distToPlayer={DistToPlayer(p):F2}  plausible={Plausible(p)}");
    }

    public static void Recalibrate()
    {
        calibrated = false;
        strategy = Strategy.None;
        Status = "recalibration requested";
        Svc.Log.Information("[BoneCensor] Camera recalibration requested.");
    }

    // ---- internals -------------------------------------------------------

    private static bool TryRawView(out Matrix4x4 vm, out string err)
    {
        vm = default;
        err = string.Empty;

        var cm = CtrlCameraManager.Instance();
        if (cm == null) { err = "CameraManager.Instance() == null"; return false; }

        var active = cm->GetActiveCamera();
        if (active == null) { err = "GetActiveCamera() == null"; return false; }

        // If your ClientStructs exposes SceneCamera directly on the returned
        // camera, this is equivalently `active->SceneCamera.ViewMatrix`.
        vm = active->CameraBase.SceneCamera.ViewMatrix;
        return true;
    }

    private static bool TryExtract(Matrix4x4 view, out Vector3 pos)
    {
        pos = default;
        if (!Matrix4x4.Invert(view, out var inv)) return false;

        pos = inv.Translation;
        if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z))
            return false;

        return Plausible(pos);
    }

    private static float DistToPlayer(Vector3 pos)
    {
        var me = Svc.Objects.LocalPlayer;
        return me == null ? float.NaN : Vector3.Distance(pos, me.Position);
    }

    private static bool Plausible(Vector3 pos)
    {
        if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z))
            return false;

        var me = Svc.Objects.LocalPlayer;
        if (me == null)
        {
            // No reference point (loading, lobby). Accept anything sane so we
            // don't latch 'failed' permanently.
            return MathF.Abs(pos.X) < 1e5f && MathF.Abs(pos.Y) < 1e5f && MathF.Abs(pos.Z) < 1e5f;
        }

        var d = Vector3.Distance(pos, me.Position);
        return d is > 0.01f and < 200f;    // free-cam and gpose can pull well back
    }

    /// Throttled: TryGet runs every frame, so raw logging would flood.
    private static void Fail(string reason)
    {
        Status = reason;

        var now = Environment.TickCount64;
        if (now - lastFailLog < 5000) return;
        lastFailLog = now;

        Svc.Log.Warning($"[BoneCensor] Camera unavailable: {reason}. " +
                        "Occlusion is failing closed (everything stays censored).");
    }
}
