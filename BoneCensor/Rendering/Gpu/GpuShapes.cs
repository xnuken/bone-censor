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

/// Blob fills drawn by pixel shaders (shapes.hlsl), one quad a blob, from
/// an ImGui draw callback. Pixelate, instead of a textured quad a cell
/// built on the CPU (up to thousands a region; 0.3 ms a region in a crowd);
/// feathered fills (box, noise), instead of a polygon a piece of the fade
/// (~70 us a blob), both 2026-12-16; noise, bars, Mosaic's grid and glitch
/// as one quad a blob instead of a polygon a stripe, line or band.
///
/// Queue adds the blob's parameters and a callback to the draw list; when
/// Dalamud renders the list, on the render thread, the callback draws it
/// with our shaders, and a ResetRenderState callback after it hands the
/// state back. Everything happens within the same frame: our Draw queues,
/// then ImGui renders. If the shaders can't be made, or a draw fails,
/// Queue returns false and the painter draws on the CPU as before.
internal sealed unsafe class GpuShapes : IDisposable
{
    public enum Kind { Pixelate, Fill, Solid, Screen, Noise, Bars, Grid, Glitch }

    /// Matches cbuffer Params in shapes.hlsl: 16-byte rows.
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
        public float FadeW, Opacity, Smooth, PxScale;
        public Vector4 Colour;
        public Vector2 UvAt, UvPerPx;
        public float Masked, MaskPad0, MaskPad1, MaskPad2;
        public float Mode, Amount, Time, Mono;
        public Vector4 Back;

        // Not in the constant buffer:
        public nint Frame;        // SRV: the frame capture, or the fill's texture
        public Kind Kind;
    }

    /// An ImGui colour (ABGR bytes) as straight RGBA.
    public static Vector4 Rgba(uint col)
        => new((col & 0xFF) / 255f, ((col >> 8) & 0xFF) / 255f, ((col >> 16) & 0xFF) / 255f, (col >> 24) / 255f);

    // The constant buffer is Params up to Frame.
    private static readonly int ConstantBytes = (int)Marshal.OffsetOf<Params>(nameof(Params.Frame));

    // The callback is static (a function pointer), so the queue is too; one
    // painter draws, on one thread.
    private static Params[] queue = new Params[64];
    private static int queued;
    private static GpuShapes? live;

    private ID3D11Device* device;
    private ID3D11DeviceContext* context;
    private ID3D11VertexShader* vs;
    private ID3D11PixelShader* psPixelate;
    private ID3D11PixelShader* psFill;
    private ID3D11PixelShader* psSolid;
    private ID3D11PixelShader* psScreen;
    private ID3D11PixelShader* psNoise;
    private ID3D11PixelShader* psBars;
    private ID3D11PixelShader* psGrid;
    private ID3D11PixelShader* psGlitch;
    private ID3D11SamplerState* linear;
    private ID3D11ShaderResourceView* glyphs;
    private ID3D11Buffer* constants;
    private ID3D11SamplerState* point;
    private bool ready, failed;

    /// The Debug tab can turn the GPU path off, to compare it with the CPU's.
    public static bool Enabled = true;

    /// Made, and not given up on: Queue will draw.
    public bool Usable => ready && !failed && Enabled;

    /// For the Debug tab: what the GPU path is doing.
    public string Status => failed ? "failed, see the log" : !ready ? "not made yet" : Enabled ? "on" : "off";

    /// The callback Queue puts in a draw list, so UnderUi can find its blobs.
    public static nint Callback => (nint)(delegate* unmanaged<ImDrawList*, ImDrawCmd*, void>)&Draw;

    /// The blob a callback queued this frame drew, for UnderUi's copy.
    public bool TryGetQueued(int index, out Params p)
    {
        p = (uint)index < (uint)queued ? queue[index] : default;
        return (uint)index < (uint)queued;
    }

    /// Before any Queue in a frame.
    public void BeginFrame()
    {
        queued = 0;
        if (!ready && !failed) Init();
    }

    /// Adds a blob to `dl`. False when it can't be drawn on the GPU; the
    /// caller then draws it on the CPU.
    public bool Queue(ImDrawListPtr dl, in Params p)
    {
        if (!Usable || (p.Frame == 0 && !Untextured(p.Kind))) return false;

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
            ref readonly var p = ref queue[index];
            var clip = cmd->ClipRect;
            // The draw command's clip rect, in render target pixels.
            var scissor = new RECT((int)(clip.X - p.DisplayPos.X), (int)(clip.Y - p.DisplayPos.Y),
                                   (int)(clip.Z - p.DisplayPos.X), (int)(clip.W - p.DisplayPos.Y));
            self.DrawOn(self.context, p, scissor);
        }
        catch (Exception ex)
        {
            // An exception must not leave an unmanaged callback.
            self.failed = true;
            Svc.Log.Error(ex, "[BoneCensor] Shape shaders failed; drawing on the CPU from now on");
        }
    }

    /// One blob on `ctx`, cut to `scissor` (render target pixels). Dalamud's
    /// renderer, or UnderUi's, has set the blend, rasteriser and viewport.
    public void DrawOn(ID3D11DeviceContext* ctx, in Params p, RECT scissor)
    {
        if (!Usable) return;

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map((ID3D11Resource*)constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED) return;
        fixed (Params* src = &p) Buffer.MemoryCopy(src, mapped.pData, ConstantBytes, ConstantBytes);
        ctx->Unmap((ID3D11Resource*)constants, 0);

        if (scissor.left >= scissor.right || scissor.top >= scissor.bottom) return;
        ctx->RSSetScissorRects(1, &scissor);

        // Dalamud's blend (straight alpha), rasteriser (scissored) and
        // viewport stay; the rest is ours until ResetRenderState.
        ctx->IASetInputLayout(null);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        ctx->VSSetShader(vs, null, 0);
        ctx->PSSetShader(p.Kind switch
        {
            Kind.Pixelate => psPixelate, Kind.Fill => psFill, Kind.Screen => psScreen, Kind.Noise => psNoise,
            Kind.Bars => psBars, Kind.Grid => psGrid, Kind.Glitch => psGlitch, _ => psSolid,
        }, null, 0);
        var cb = constants;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        if (!Untextured(p.Kind))
        {
            var srv = (ID3D11ShaderResourceView*)p.Frame;
            ctx->PSSetShaderResources(0, 1, &srv);
        }
        if (p.Kind == Kind.Pixelate)
        {
            // Fills keep Dalamud's sampler, to look as ImGui draws them.
            var s = point;
            ctx->PSSetSamplers(0, 1, &s);
        }
        else if (p.Kind == Kind.Screen)
        {
            // Linear and clamped: swirl and glass look between pixels, and
            // glyphs scale smoothly. t2 stays bound after; it's ours and
            // nothing draws into it.
            var s = linear;
            ctx->PSSetSamplers(0, 1, &s);
            var g = glyphs;
            ctx->PSSetShaderResources(2, 1, &g);
        }

        ctx->Draw(4, 0);
    }

    private ID3D11PixelShader* Pixel(byte[] src, string entry)
    {
        var code = Compile(src, "shapes.hlsl", entry, "ps_4_0");
        ID3D11PixelShader* f;
        fixed (byte* c = code) Check(device->CreatePixelShader(c, (nuint)code.Length, null, &f));
        return f;
    }

    private static bool Untextured(Kind k) => k is Kind.Solid or Kind.Noise or Kind.Bars or Kind.Grid or Kind.Glitch;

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
            var vsCode = Compile(src, "shapes.hlsl", "vs_main", "vs_4_0");
            var pixelateCode = Compile(src, "shapes.hlsl", "ps_pixelate", "ps_4_0");
            var fillCode = Compile(src, "shapes.hlsl", "ps_fill", "ps_4_0");
            var solidCode = Compile(src, "shapes.hlsl", "ps_solid", "ps_4_0");
            var screenCode = Compile(src, "shapes.hlsl", "ps_screen", "ps_4_0");
            var noiseCode = Compile(src, "shapes.hlsl", "ps_noise", "ps_4_0");

            ID3D11VertexShader* v;
            fixed (byte* c = vsCode) Check(device->CreateVertexShader(c, (nuint)vsCode.Length, null, &v));
            vs = v;
            ID3D11PixelShader* f;
            fixed (byte* c = pixelateCode) Check(device->CreatePixelShader(c, (nuint)pixelateCode.Length, null, &f));
            psPixelate = f;
            fixed (byte* c = fillCode) Check(device->CreatePixelShader(c, (nuint)fillCode.Length, null, &f));
            psFill = f;
            fixed (byte* c = solidCode) Check(device->CreatePixelShader(c, (nuint)solidCode.Length, null, &f));
            psSolid = f;
            fixed (byte* c = screenCode) Check(device->CreatePixelShader(c, (nuint)screenCode.Length, null, &f));
            psScreen = f;
            fixed (byte* c = noiseCode) Check(device->CreatePixelShader(c, (nuint)noiseCode.Length, null, &f));
            psNoise = f;
            psBars = Pixel(src, "ps_bars");
            psGrid = Pixel(src, "ps_grid");
            psGlitch = Pixel(src, "ps_glitch");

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

            sd.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
            Check(device->CreateSamplerState(&sd, &smp));
            linear = smp;

            glyphs = MakeGlyphs(device);

            ready = true;
            live = this;
            Svc.Log.Information("[BoneCensor] Shape shaders ready");
        }
        catch (Exception ex)
        {
            failed = true;
            Svc.Log.Warning(ex, "[BoneCensor] Shape shaders unavailable; drawing on the CPU");
        }
    }

    /// AsciiGlyphs as an immutable R8 texture.
    private static ID3D11ShaderResourceView* MakeGlyphs(ID3D11Device* device)
    {
        var atlas = AsciiGlyphs.Atlas();
        var d = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)AsciiGlyphs.AtlasWidth,
            Height = AsciiGlyphs.Size,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };

        ID3D11Texture2D* t;
        fixed (byte* data = atlas)
        {
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = data, SysMemPitch = (uint)AsciiGlyphs.AtlasWidth };
            Check(device->CreateTexture2D(&d, &init, &t));
        }

        try
        {
            ID3D11ShaderResourceView* v;
            Check(device->CreateShaderResourceView((ID3D11Resource*)t, null, &v));
            return v;
        }
        finally
        {
            t->Release();
        }
    }

    private static byte[] ReadShader()
    {
        using var s = typeof(GpuShapes).Assembly.GetManifestResourceStream("BoneCensor.shapes.hlsl")
                      ?? throw new FileNotFoundException("shapes.hlsl isn't embedded");
        using var m = new MemoryStream();
        s.CopyTo(m);

        // d3dcompiler rejects a byte order mark ("1:1: unexpected invalid
        // token"); editors and scripts add one easily.
        var bytes = m.ToArray();
        return bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes;
    }

    public static byte[] Compile(byte[] src, string file, string entry, string target)
    {
        var name = Encoding.ASCII.GetBytes(file + "\0");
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
                throw new InvalidOperationException($"{file} {entry}: {msg}");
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
        if (psPixelate != null) { psPixelate->Release(); psPixelate = null; }
        if (psFill != null) { psFill->Release(); psFill = null; }
        if (psSolid != null) { psSolid->Release(); psSolid = null; }
        if (psScreen != null) { psScreen->Release(); psScreen = null; }
        if (psNoise != null) { psNoise->Release(); psNoise = null; }
        if (psBars != null) { psBars->Release(); psBars = null; }
        if (psGrid != null) { psGrid->Release(); psGrid = null; }
        if (psGlitch != null) { psGlitch->Release(); psGlitch = null; }
        if (linear != null) { linear->Release(); linear = null; }
        if (glyphs != null) { glyphs->Release(); glyphs = null; }
        if (constants != null) { constants->Release(); constants = null; }
        if (point != null) { point->Release(); point = null; }
        if (context != null) { context->Release(); context = null; }
        if (device != null) { device->Release(); device = null; }
    }
}
