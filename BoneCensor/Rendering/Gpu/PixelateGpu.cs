using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Bindings.ImGui;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;

namespace BoneCensor;

/// Pixelate drawn by a pixel shader: one quad a blob, from an ImGui draw
/// callback, instead of a textured quad a cell built on the CPU (up to
/// thousands a region; 0.3-0.4 ms a region in a crowd, 2026-12-16).
///
/// Queue adds the blob's parameters and a callback to the draw list; when
/// Dalamud renders the list, on the render thread, the callback draws it
/// with our shaders, and a ResetRenderState callback after it hands the
/// state back. Everything happens within the same frame: our Draw queues,
/// then ImGui renders. If the shaders can't be made, or a draw fails,
/// Queue returns false and the painter draws on the CPU as before.
internal sealed unsafe class PixelateGpu : IDisposable
{
    /// Matches cbuffer Params in pixelate.hlsl: 16-byte rows.
    [StructLayout(LayoutKind.Sequential)]
    public struct Params
    {
        public Vector2 DisplayPos, DisplaySize;
        public Vector2 QuadMin, QuadMax;
        public Vector2 ViewPos, ViewSize;
        public Vector2 BlobCentre, BlobHalf;
        public Vector2 GridOrigin, GridX;
        public Vector2 GridY;
        public float Cell, Rounding;
        public float FadeW, Opacity, Smooth, Pad;
        public nint Frame;        // SRV; not in the constant buffer, read before upload
    }

    // The constant buffer is Params up to Frame.
    private static readonly int ConstantBytes = (int)Marshal.OffsetOf<Params>(nameof(Params.Frame));

    // The callback is static (a function pointer), so the queue is too; one
    // painter draws, on one thread.
    private static Params[] queue = new Params[64];
    private static int queued;
    private static PixelateGpu? live;

    private ID3D11Device* device;
    private ID3D11DeviceContext* context;
    private ID3D11VertexShader* vs;
    private ID3D11PixelShader* ps;
    private ID3D11Buffer* constants;
    private ID3D11SamplerState* point;
    private bool ready, failed;

    /// Made, and not given up on: Queue will draw.
    public bool Usable => ready && !failed;

    /// Before any Queue in a frame.
    public void BeginFrame()
    {
        queued = 0;
        if (!ready && !failed) Init();
    }

    /// Adds a pixelated blob to `dl`. False when it can't be drawn on the
    /// GPU; the caller then draws it on the CPU.
    public bool Queue(ImDrawListPtr dl, in Params p)
    {
        if (!Usable || p.Frame == 0) return false;

        if (queued == queue.Length) Array.Resize(ref queue, queue.Length * 2);
        var index = queued++;
        queue[index] = p;

        // The renderer calls the callback as unmanaged code with (list, cmd).
        var cb = (delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&Draw;
        ImGuiNative.AddCallback(dl, (delegate*<ImDrawList*, ImDrawCmd*, void>)cb, (void*)(nint)index);
        ImGui.AddCallback(dl, ImDrawCallbackEnum.ResetRenderState);
        return true;
    }

    [UnmanagedCallersOnly]
    private static void Draw(ImDrawList* list, ImDrawCmd* cmd)
    {
        var self = live;
        if (self == null || !self.Usable) return;

        try
        {
            var index = (int)(nint)cmd->UserCallbackData;
            if ((uint)index >= (uint)queued) return;
            self.DrawOne(in queue[index], cmd->ClipRect);
        }
        catch (Exception ex)
        {
            // An exception must not leave an unmanaged callback.
            self.failed = true;
            Svc.Log.Error(ex, "[BoneCensor] Pixelate shader failed; drawing on the CPU from now on");
        }
    }

    private void DrawOne(in Params p, Vector4 clip)
    {
        var ctx = context;

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map((ID3D11Resource*)constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED) return;
        fixed (Params* src = &p) Buffer.MemoryCopy(src, mapped.pData, ConstantBytes, ConstantBytes);
        ctx->Unmap((ID3D11Resource*)constants, 0);

        // The draw command's clip rect, in render target pixels.
        var scissor = new RECT((int)(clip.X - p.DisplayPos.X), (int)(clip.Y - p.DisplayPos.Y),
                               (int)(clip.Z - p.DisplayPos.X), (int)(clip.W - p.DisplayPos.Y));
        if (scissor.left >= scissor.right || scissor.top >= scissor.bottom) return;
        ctx->RSSetScissorRects(1, &scissor);

        // Dalamud's blend (straight alpha), rasteriser (scissored) and
        // viewport stay; the rest is ours until ResetRenderState.
        ctx->IASetInputLayout(null);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        ctx->VSSetShader(vs, null, 0);
        ctx->PSSetShader(ps, null, 0);
        var cb = constants;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var srv = (ID3D11ShaderResourceView*)p.Frame;
        ctx->PSSetShaderResources(0, 1, &srv);
        var s = point;
        ctx->PSSetSamplers(0, 1, &s);
        ctx->Draw(4, 0);
    }

    private void Init()
    {
        try
        {
            var handle = Svc.Pi.UiBuilder.DeviceHandle;
            if (handle == 0) return;                     // not up yet; try next frame

            device = (ID3D11Device*)handle;
            device->AddRef();
            ID3D11DeviceContext* ctx;
            device->GetImmediateContext(&ctx);
            context = ctx;

            var src = ReadShader();
            var vsCode = Compile(src, "vs_main", "vs_4_0");
            var psCode = Compile(src, "ps_main", "ps_4_0");

            ID3D11VertexShader* v;
            fixed (byte* c = vsCode) Check(device->CreateVertexShader(c, (nuint)vsCode.Length, null, &v));
            vs = v;
            ID3D11PixelShader* f;
            fixed (byte* c = psCode) Check(device->CreatePixelShader(c, (nuint)psCode.Length, null, &f));
            ps = f;

            var bd = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)((ConstantBytes + 15) & ~15),
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            ID3D11Buffer* b;
            Check(device->CreateBuffer(&bd, null, &b));
            constants = b;

            var sd = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                MaxLOD = float.MaxValue,
            };
            ID3D11SamplerState* smp;
            Check(device->CreateSamplerState(&sd, &smp));
            point = smp;

            ready = true;
            live = this;
            Svc.Log.Information("[BoneCensor] Pixelate shader ready");
        }
        catch (Exception ex)
        {
            failed = true;
            Svc.Log.Warning(ex, "[BoneCensor] Pixelate shader unavailable; drawing on the CPU");
        }
    }

    private static byte[] ReadShader()
    {
        using var s = typeof(PixelateGpu).Assembly.GetManifestResourceStream("BoneCensor.pixelate.hlsl")
                      ?? throw new FileNotFoundException("pixelate.hlsl isn't embedded");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    private static byte[] Compile(byte[] src, string entry, string target)
    {
        var name = Encoding.ASCII.GetBytes("pixelate.hlsl\0");
        var ep = Encoding.ASCII.GetBytes(entry + "\0");
        var tg = Encoding.ASCII.GetBytes(target + "\0");
        const uint optimizationLevel3 = 1u << 15;

        ID3DBlob* code = null, errors = null;
        HRESULT hr;
        fixed (byte* pSrc = src, pName = name, pEp = ep, pTg = tg)
            hr = D3DCompile(pSrc, (nuint)src.Length, (sbyte*)pName, null, null, (sbyte*)pEp, (sbyte*)pTg,
                            optimizationLevel3, 0, &code, &errors);

        try
        {
            if (hr.FAILED)
            {
                var msg = errors != null
                    ? Encoding.ASCII.GetString((byte*)errors->GetBufferPointer(), (int)errors->GetBufferSize())
                    : $"HRESULT 0x{hr.Value:X8}";
                throw new InvalidOperationException($"pixelate.hlsl {entry}: {msg}");
            }

            return new ReadOnlySpan<byte>(code->GetBufferPointer(), (int)code->GetBufferSize()).ToArray();
        }
        finally
        {
            if (code != null) code->Release();
            if (errors != null) errors->Release();
        }
    }

    private static void Check(HRESULT hr)
    {
        if (hr.FAILED) Marshal.ThrowExceptionForHR(hr.Value);
    }

    public void Dispose()
    {
        // Unload happens between frames: no draw list still holds our callback.
        if (live == this) live = null;
        ready = false;
        if (vs != null) { vs->Release(); vs = null; }
        if (ps != null) { ps->Release(); ps = null; }
        if (constants != null) { constants->Release(); constants = null; }
        if (point != null) { point->Release(); point = null; }
        if (context != null) { context->Release(); context = null; }
        if (device != null) { device->Release(); device = null; }
    }
}
