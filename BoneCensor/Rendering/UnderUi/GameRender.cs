using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Hooking;
using FFXIVClientStructs.Interop;
using TerraFX.Interop.Windows;
using KernelContext = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Context;
using Win32 = TerraFX.Interop.Windows.Windows;

namespace BoneCensor;

/// A place in the game's own frame to draw, before its nameplates and UI,
/// taken from Hearthlight (its SceneHook and CommandInjector;
/// docs/ARCHITECTURE.md there, "Render-thread hook", has the reverse
/// engineering).
///
/// The game records each frame on its main thread into command lists that
/// its render thread executes later, sorted by key. Nothing on the render
/// thread is hooked: after the world is recorded (a hook on
/// Render::Manager::Render), `record` runs, on the main thread, with this
/// frame's camera and skeletons; then we push a Callback command (type 14)
/// into the root list. The render thread calls us there with the game's
/// immediate context and the tonemapped frame in RenderTargetManager+0x370.
///
/// Where, from Hearthlight's frame dumps (build 2026.11.25, list 30):
///   0xCDFFFFFF  tonemap into Final
///   0xCE000000  SetTarget [Final] + DepthStencil
///   0xCE000002  0-168 draws, as many as there are characters about:
///               the nameplates, drawn with depth
///   0xE0000000  SetTarget [Final]
///   0xE8000002  the UI, ~300 draws
/// Before the UI only (0xE8000000), the nameplates end up under the censor
/// (in game, 2026-12-17). So we go at 0xCE000001: after the game binds
/// Final with depth, before the nameplates. Nothing binds the target again
/// before their draws, so the game mustn't reset its state after us (the
/// callback flag Hearthlight uses; it lost every particle effect that way
/// at another key). Instead the callback puts back exactly what it found
/// (StateBlock), which also keeps the state the game caches true.
///
/// Verified on game build 2026.11.25 (Hearthlight). Any signature missing
/// after a patch leaves Ok false, and censoring stays on the overlay.
internal sealed unsafe class GameRender : IDisposable
{
    private sealed record Sig(string Id, string Pattern)
    {
        public nint Address;
    }

    /// Render::Manager::Render: records the world scene for one view. From
    /// SirenBrink/FFXIV-NativeDoF (MIT), as used by Lightwarden and Hearthlight.
    private static readonly Sig SceneRender = new(
        "scene.render",
        "40 53 57 41 54 41 55 48 83 EC 58 65 48 8B 04 25 58 00 00 00 4C 8B E9 8B 15 ?? ?? ?? ?? 48 8B 1D ?? ?? ?? ?? " +
        "4C 8B 24 D0 B8 ?? ?? ?? ?? 42 80 3C 20 00 75 05 E8 ?? ?? ?? ?? 41 80 BD 58 83 03 00 00");

    /// Kernel::Context::AllocateCommand(ctx, size): command memory, valid
    /// until the frame is executed.
    private static readonly Sig AllocateCommand = new("render.alloccmd", "4C 8B D1 4C 8D 42 0F");

    /// Kernel::Context::PushBackCommand(ctx, cmd), from a call site.
    private static readonly Sig PushBackCommand = new("render.pushcmd", "E8 ?? ?? ?? ?? 8B 6E 6C");

    [StructLayout(LayoutKind.Explicit, Size = 0x20)]
    private struct CallbackCommand
    {
        [FieldOffset(0x00)] public int Type;
        [FieldOffset(0x08)] public void* Function;
        [FieldOffset(0x10)] public nint Argument;
        [FieldOffset(0x18)] public uint Flags;
    }

    private const int CallbackType = 14;

    /// Bit 0: the game resets its D3D11 state around our call, which also
    /// re-syncs the state it caches with what we bound. Bit 1 it clears on
    /// all its own callbacks.
    private const uint FlagResetState = 1, FlagClear = 2;

    /// The frame's root command list: the world, the post-effects and the UI.
    private const int RootList = 30;

    /// Before the nameplates; see the class comment.
    private const uint BeforeNameplatesKey = 0xCE000001;

    /// Sub-view E, before the UI's first command (0xE8000001).
    private const uint BeforeUiKey = 0xE8000000;

    // Render::Manager offsets its prologue reads: 3D drawing off, and the
    // sub-view (-1 for the main world view).
    private const int NoWorldOffset = 0x38358;
    private const int SubViewOffset = 0x3834C;

    private delegate void RenderDelegate(nint manager);

    private readonly Hook<RenderDelegate>? hook;
    private readonly delegate* unmanaged<KernelContext*, ulong, void*> allocate;
    private readonly delegate* unmanaged<KernelContext*, void*, void> pushBack;

    // The game keeps our function pointer until the frame executes, which
    // can be after we've unloaded. So the command points at a native stub
    // that is never freed: `if (*slot) jmp *slot; else ret`.
    private readonly byte* stub;
    private readonly nint* slot;

    [ThreadStatic] private static bool inside;
    private static Action<nint>? onRenderThread;
    private readonly Func<long> record;
    private static int inCallback;
    private static long executed, errors;

    private bool disposed;

    /// Whether the hook is in and commands can be pushed. False for good
    /// once recording or pushing a frame has thrown: the error is logged
    /// once and censoring goes back over the UI, instead of failing again
    /// every frame.
    public bool Ok { get; private set; }

    /// What the hook is doing, for the Debug tab.
    public string Status { get; private set; }

    /// Set from the framework thread: record and push each frame.
    public volatile bool Wanted;

    /// Under the nameplates too (0xCE000001), or only under the UI (0xE8000000).
    public volatile bool UnderNameplates = true;

    public long Pushed { get; private set; }
    public static long Executed => Interlocked.Read(ref executed);
    public static long Errors => Interlocked.Read(ref errors);

    /// `record` runs on the main thread once the world is recorded and
    /// returns a number for what it recorded, 0 for nothing; `draw` runs on
    /// the render thread at that frame's callback, with that number. The
    /// main thread can be recording the next frame by then. Neither may throw.
    public GameRender(Func<long> record, Action<nint> draw)
    {
        this.record = record;
        Status = "off";
        foreach (var sig in new[] { SceneRender, AllocateCommand, PushBackCommand })
        {
            try
            {
                sig.Address = Svc.Scanner.ScanText(sig.Pattern);
            }
            catch (Exception ex)
            {
                Status = $"off: {sig.Id} not found after a game update";
                Svc.Log.Warning($"[BoneCensor] {sig.Id} not found ({ex.Message}); censoring stays over the UI");
                return;
            }
        }

        allocate = (delegate* unmanaged<KernelContext*, ulong, void*>)AllocateCommand.Address;
        pushBack = (delegate* unmanaged<KernelContext*, void*, void>)PushBackCommand.Address;

        stub = CreateStub(out slot);
        if (stub == null)
        {
            Status = "off: couldn't allocate the callback stub";
            return;
        }

        onRenderThread = draw;
        Volatile.Write(ref *slot, (nint)(delegate* unmanaged<nint, void>)&OnRenderThread);

        try
        {
            hook = Svc.Interop.HookFromAddress<RenderDelegate>(SceneRender.Address, Detour);
            hook.Enable();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref *slot, 0);
            Status = "off: couldn't hook the renderer";
            Svc.Log.Warning(ex, "[BoneCensor] Couldn't hook Render::Manager::Render; censoring stays over the UI");
            return;
        }

        Ok = true;
        Status = "ready";
    }

    /// Two pages: code (read+execute), then the slot (read+write). rcx, the
    /// command's Argument, is left alone, so the jump is a tail call.
    private static byte* CreateStub(out nint* slotPtr)
    {
        const int page = 0x1000;
        var mem = (byte*)Win32.VirtualAlloc(null, 2 * page, MEM.MEM_COMMIT | MEM.MEM_RESERVE, PAGE.PAGE_READWRITE);
        slotPtr = null;
        if (mem == null) return null;
        slotPtr = (nint*)(mem + page);

        var code = new List<byte> { 0x48, 0xB8 };                     // mov rax, imm64 (&slot)
        code.AddRange(BitConverter.GetBytes((ulong)slotPtr));
        code.AddRange(new byte[]
        {
            0x48, 0x8B, 0x00,                                         // mov rax, [rax]
            0x48, 0x85, 0xC0,                                         // test rax, rax
            0x74, 0x02,                                               // jz ret
            0xFF, 0xE0,                                               // jmp rax
            0xC3,                                                     // ret
        });
        for (var i = 0; i < code.Count; i++) mem[i] = code[i];

        uint old;
        if (!Win32.VirtualProtect(mem, page, PAGE.PAGE_EXECUTE_READ, &old))
        {
            slotPtr = null;
            return null;
        }

        Win32.FlushInstructionCache(Win32.GetCurrentProcess(), mem, page);
        return mem;
    }

    private void Detour(nint manager)
    {
        // Reflections and other sub-views re-enter; only the outermost main
        // world view gets the push.
        var world = !inside && *(byte*)(manager + NoWorldOffset) == 0 && *(int*)(manager + SubViewOffset) == -1;
        var outer = !inside;
        inside = true;
        try
        {
            hook!.Original(manager);
        }
        finally
        {
            if (outer) inside = false;
        }

        if (!world || !Wanted || disposed) return;
        try
        {
            var frame = record();
            if (frame != 0) Push((nint)frame);
        }
        catch (Exception ex)
        {
            Wanted = false;
            Ok = false;
            Status = "off: drawing a frame failed, see the log";
            Svc.Log.Error(ex, "[BoneCensor] Couldn't add our draw to the game's frame; censoring goes back over the UI");
        }
    }

    /// Records the callback into the root list, with the same
    /// save/set/restore the game does around its own.
    private void Push(nint frame)
    {
        var tls = ThreadLocals.ThreadLocalInstance();
        if (tls == null || !tls->IsInitialized) return;
        var ctx = tls->GraphicsKernelContext;
        if (ctx == null) return;

        var savedKey = ctx->SortKey;
        var savedView = ctx->ViewIndex;
        try
        {
            var underNameplates = UnderNameplates;
            ctx->ViewIndex = RootList;
            ctx->SortKey = underNameplates ? BeforeNameplatesKey : BeforeUiKey;

            var cmd = (CallbackCommand*)allocate(ctx, (ulong)sizeof(CallbackCommand));
            if (cmd == null) return;   // allocator full this frame; the game skips its own then too

            cmd->Type = CallbackType;
            cmd->Function = stub;
            cmd->Argument = frame;
            cmd->Flags = underNameplates ? cmd->Flags & ~(FlagClear | FlagResetState)
                                         : (cmd->Flags & ~FlagClear) | FlagResetState;
            pushBack(ctx, cmd);
            Pushed++;
        }
        finally
        {
            ctx->SortKey = savedKey;
            ctx->ViewIndex = savedView;
        }
    }

    /// From the stub, on the game's render thread. Nothing may escape.
    [UnmanagedCallersOnly]
    private static void OnRenderThread(nint argument)
    {
        Interlocked.Increment(ref inCallback);
        try
        {
            Interlocked.Increment(ref executed);
            onRenderThread?.Invoke(argument);
        }
        catch
        {
            Interlocked.Increment(ref errors);
        }
        finally
        {
            Interlocked.Decrement(ref inCallback);
        }
    }

    /// Clears the stub's slot so commands still queued return without
    /// entering our code, then waits for one already running. The stub's
    /// pages are leaked on purpose: the game may still call them.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Wanted = false;
        hook?.Dispose();
        if (slot == null) return;

        Volatile.Write(ref *slot, 0);
        Thread.Sleep(20);
        var until = Environment.TickCount64 + 2000;
        while (Volatile.Read(ref inCallback) > 0 && Environment.TickCount64 < until) Thread.Sleep(1);
        if (Volatile.Read(ref inCallback) > 0)
            Svc.Log.Warning("[BoneCensor] A render-thread draw was still running at unload");
        onRenderThread = null;
    }
}
