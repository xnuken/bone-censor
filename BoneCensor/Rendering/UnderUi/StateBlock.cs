using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace BoneCensor;

/// The pipeline state our draws under the UI touch, saved before them and
/// put back after, so the game's next draw sees exactly what it set. From
/// Hearthlight (Engine/RenderPasses.cs), which runs passes mid-frame the
/// same way, plus what it left to the game's reset around callbacks: the
/// scissor, the vertex and index buffers, and the other shader stages.
/// Before the nameplates there is no reset (GameRender), so everything
/// UnderUi and GpuShapes bind must be here.
internal unsafe struct StateBlock
{
    // All the slots: our passes bind constant buffers and textures past the first few (the water's b6-b8, t15), and the
    // game's effect shaders keep their own there across draws. Saving only PS b0 and t0-t7 made every game particle effect
    // vanish once the splash draw cleared VS b8 (in game 2026-12-12).
    private const int Slots = 16;
    private const int CbSlots = 14;

    private ID3D11RenderTargetView* rtv0, rtv1, rtv2, rtv3;
    private ID3D11DepthStencilView* dsv;
    private D3D11_VIEWPORT viewport;
    private uint viewportCount;
    private ID3D11VertexShader* vs;
    private ID3D11PixelShader* ps;
    private ID3D11InputLayout* layout;
    private D3D_PRIMITIVE_TOPOLOGY topology;
    private ID3D11BlendState* blend;
    private fixed float blendFactor[4];
    private uint sampleMask;
    private ID3D11DepthStencilState* depth;
    private uint stencilRef;
    private ID3D11RasterizerState* raster;
    private fixed ulong psSrv[Slots];
    private fixed ulong psSampler[Slots];
    private fixed ulong psCb[CbSlots];
    private fixed ulong vsCb[CbSlots];
    private fixed ulong vsSrv[Slots];
    private fixed ulong gsCb[CbSlots];
    private RECT scissor;
    private uint scissorCount;
    private ID3D11Buffer* vb, ib;
    private uint vbStride, vbOffset, ibOffset;
    private DXGI_FORMAT ibFormat;
    private ID3D11GeometryShader* gs;
    private ID3D11HullShader* hs;
    private ID3D11DomainShader* ds;

    public void Save(ID3D11DeviceContext* ctx)
    {
        scissorCount = 1;
        fixed (RECT* scr = &scissor) fixed (uint* scn = &scissorCount) ctx->RSGetScissorRects(scn, scr);
        ID3D11Buffer* b0; uint stride, off;
        ctx->IAGetVertexBuffers(0, 1, &b0, &stride, &off);
        vb = b0; vbStride = stride; vbOffset = off;
        ID3D11Buffer* i0; DXGI_FORMAT fmt; uint ioff;
        ctx->IAGetIndexBuffer(&i0, &fmt, &ioff);
        ib = i0; ibFormat = fmt; ibOffset = ioff;
        ID3D11GeometryShader* g; ctx->GSGetShader(&g, null, null); gs = g;
        ID3D11HullShader* h; ctx->HSGetShader(&h, null, null); hs = h;
        ID3D11DomainShader* d0; ctx->DSGetShader(&d0, null, null); this.ds = d0;

        var rtvs = stackalloc ID3D11RenderTargetView*[4];
        ID3D11DepthStencilView* d;
        ctx->OMGetRenderTargets(4, rtvs, &d);
        rtv0 = rtvs[0]; rtv1 = rtvs[1]; rtv2 = rtvs[2]; rtv3 = rtvs[3]; dsv = d;

        viewportCount = 1;
        fixed (D3D11_VIEWPORT* v = &viewport) fixed (uint* n = &viewportCount) ctx->RSGetViewports(n, v);

        ID3D11VertexShader* v2; ctx->VSGetShader(&v2, null, null); vs = v2;
        ID3D11PixelShader* p2; ctx->PSGetShader(&p2, null, null); ps = p2;
        ID3D11InputLayout* il; ctx->IAGetInputLayout(&il); layout = il;
        D3D_PRIMITIVE_TOPOLOGY t; ctx->IAGetPrimitiveTopology(&t); topology = t;

        ID3D11BlendState* b; uint m;
        fixed (float* bf = blendFactor) ctx->OMGetBlendState(&b, bf, &m);
        blend = b; sampleMask = m;
        ID3D11DepthStencilState* ds; uint sr; ctx->OMGetDepthStencilState(&ds, &sr); depth = ds; stencilRef = sr;
        ID3D11RasterizerState* r; ctx->RSGetState(&r); raster = r;

        fixed (ulong* s = psSrv) ctx->PSGetShaderResources(0, Slots, (ID3D11ShaderResourceView**)s);
        fixed (ulong* s = psSampler) ctx->PSGetSamplers(0, Slots, (ID3D11SamplerState**)s);
        fixed (ulong* c = psCb) ctx->PSGetConstantBuffers(0, CbSlots, (ID3D11Buffer**)c);
        fixed (ulong* c = vsCb) ctx->VSGetConstantBuffers(0, CbSlots, (ID3D11Buffer**)c);
        fixed (ulong* v = vsSrv) ctx->VSGetShaderResources(0, Slots, (ID3D11ShaderResourceView**)v);
        fixed (ulong* c = gsCb) ctx->GSGetConstantBuffers(0, CbSlots, (ID3D11Buffer**)c);
    }

    public void Restore(ID3D11DeviceContext* ctx)
    {
        fixed (RECT* scr = &scissor) ctx->RSSetScissorRects(scissorCount, scr);
        var b0 = vb; var stride = vbStride; var off = vbOffset;
        ctx->IASetVertexBuffers(0, 1, &b0, &stride, &off);
        ctx->IASetIndexBuffer(ib, ibFormat, ibOffset);
        ctx->GSSetShader(gs, null, 0);
        ctx->HSSetShader(hs, null, 0);
        ctx->DSSetShader(this.ds, null, 0);
        Release(vb); Release(ib); Release(gs); Release(hs); Release(this.ds);

        var rtvs = stackalloc ID3D11RenderTargetView*[4] { rtv0, rtv1, rtv2, rtv3 };
        ctx->OMSetRenderTargets(4, rtvs, dsv);
        fixed (D3D11_VIEWPORT* v = &viewport) ctx->RSSetViewports(viewportCount, v);
        ctx->VSSetShader(vs, null, 0);
        ctx->PSSetShader(ps, null, 0);
        ctx->IASetInputLayout(layout);
        ctx->IASetPrimitiveTopology(topology);
        fixed (float* bf = blendFactor) ctx->OMSetBlendState(blend, bf, sampleMask);
        ctx->OMSetDepthStencilState(depth, stencilRef);
        ctx->RSSetState(raster);
        fixed (ulong* s = psSrv) ctx->PSSetShaderResources(0, Slots, (ID3D11ShaderResourceView**)s);
        fixed (ulong* s = psSampler) ctx->PSSetSamplers(0, Slots, (ID3D11SamplerState**)s);
        fixed (ulong* c = psCb) ctx->PSSetConstantBuffers(0, CbSlots, (ID3D11Buffer**)c);
        fixed (ulong* c = vsCb) ctx->VSSetConstantBuffers(0, CbSlots, (ID3D11Buffer**)c);
        fixed (ulong* v = vsSrv) ctx->VSSetShaderResources(0, Slots, (ID3D11ShaderResourceView**)v);
        fixed (ulong* c = gsCb) ctx->GSSetConstantBuffers(0, CbSlots, (ID3D11Buffer**)c);

        // The Get* calls above AddRef'd everything they returned.
        Release(rtv0); Release(rtv1); Release(rtv2); Release(rtv3); Release(dsv);
        Release(vs); Release(ps); Release(layout); Release(blend); Release(depth); Release(raster);
        for (var i = 0; i < Slots; i++) { Release((IUnknown*)psSrv[i]); Release((IUnknown*)psSampler[i]); Release((IUnknown*)vsSrv[i]); }
        for (var i = 0; i < CbSlots; i++) { Release((IUnknown*)psCb[i]); Release((IUnknown*)vsCb[i]); Release((IUnknown*)gsCb[i]); }
        this = default;
    }

    private static void Release<T>(T* p) where T : unmanaged
    {
        if (p != null) ((IUnknown*)p)->Release();
    }

    private static void Release(IUnknown* p)
    {
        if (p != null) p->Release();
    }
}
