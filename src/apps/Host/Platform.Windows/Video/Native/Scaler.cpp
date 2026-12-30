#define NOMINMAX
#include <cstring>
#include <d3d11.h>
#include <memory>
#include <windows.h>
#include <wrl/client.h>
#include "ScaleNv12Cs.h"

using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport) HRESULT __cdecl
#define CHECK(expr)                                                                                                    \
    do                                                                                                                 \
    {                                                                                                                  \
        HRESULT hr_ = (expr);                                                                                          \
        if (FAILED(hr_))                                                                                               \
            return hr_;                                                                                                \
    } while (0)

struct ScaleParams
{
    UINT dstW;
    UINT dstH;
    float invDstW;
    float invDstH;
    float tapX;
    float tapY;
    UINT multiTap;
    UINT pad;
};
static_assert(sizeof(ScaleParams) == 32);

struct Scaler
{
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11ComputeShader> shader;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11Texture2D> target;
    ComPtr<ID3D11Texture2D> staging;
    ComPtr<ID3D11UnorderedAccessView> uav;
    ComPtr<ID3D11Texture2D> lastInput;
    ComPtr<ID3D11ShaderResourceView> srv;
    int dstW = 0, dstH = 0, nv12H = 0;

    HRESULT open(ID3D11Device *dev, ID3D11DeviceContext *ctx, int srcW, int srcH, int dw, int dh)
    {
        if (!dev || !ctx || srcW <= 0 || srcH <= 0 || dw <= 0 || dh <= 0 || ((dw | dh) & 1))
            return E_INVALIDARG;
        if (dev->GetFeatureLevel() < D3D_FEATURE_LEVEL_11_0)
            return E_NOTIMPL;
        device = dev;
        context = ctx;
        dstW = dw;
        dstH = dh;
        nv12H = dh * 3 / 2;

        CHECK(device->CreateComputeShader(g_ScaleNv12Cs, sizeof(g_ScaleNv12Cs), nullptr, &shader));

        D3D11_SAMPLER_DESC samp{};
        samp.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        samp.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
        samp.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
        samp.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        samp.MaxLOD = D3D11_FLOAT32_MAX;
        CHECK(device->CreateSamplerState(&samp, &sampler));

        ScaleParams params{};
        params.dstW = static_cast<UINT>(dw);
        params.dstH = static_cast<UINT>(dh);
        params.invDstW = 1.0f / static_cast<float>(dw);
        params.invDstH = 1.0f / static_cast<float>(dh);
        params.tapX = 0.25f / static_cast<float>(dw);
        params.tapY = 0.25f / static_cast<float>(dh);
        params.multiTap = 0u;

        D3D11_BUFFER_DESC cbDesc{};
        cbDesc.ByteWidth = sizeof(ScaleParams);
        cbDesc.Usage = D3D11_USAGE_IMMUTABLE;
        cbDesc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        D3D11_SUBRESOURCE_DATA cbData{&params, 0, 0};
        CHECK(device->CreateBuffer(&cbDesc, &cbData, &constants));

        D3D11_TEXTURE2D_DESC texDesc{};
        texDesc.Width = static_cast<UINT>(dw);
        texDesc.Height = static_cast<UINT>(nv12H);
        texDesc.MipLevels = 1;
        texDesc.ArraySize = 1;
        texDesc.Format = DXGI_FORMAT_R8_UNORM;
        texDesc.SampleDesc = {1, 0};
        texDesc.Usage = D3D11_USAGE_DEFAULT;
        texDesc.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        CHECK(device->CreateTexture2D(&texDesc, nullptr, &target));

        D3D11_UNORDERED_ACCESS_VIEW_DESC uavDesc{};
        uavDesc.Format = DXGI_FORMAT_R8_UNORM;
        uavDesc.ViewDimension = D3D11_UAV_DIMENSION_TEXTURE2D;
        CHECK(device->CreateUnorderedAccessView(target.Get(), &uavDesc, &uav));

        texDesc.Usage = D3D11_USAGE_STAGING;
        texDesc.BindFlags = 0;
        texDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        CHECK(device->CreateTexture2D(&texDesc, nullptr, &staging));
        return S_OK;
    }

    HRESULT dispatch(ID3D11Texture2D *src)
    {
        if (!src)
            return E_INVALIDARG;
        if (lastInput.Get() != src)
        {
            srv.Reset();
            lastInput.Reset();
            D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc{};
            srvDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            srvDesc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            srvDesc.Texture2D.MipLevels = 1;
            CHECK(device->CreateShaderResourceView(src, &srvDesc, &srv));
            lastInput = src;
        }

        ID3D11ShaderResourceView *srvs[] = {srv.Get()};
        ID3D11UnorderedAccessView *uavs[] = {uav.Get()};
        ID3D11SamplerState *samps[] = {sampler.Get()};
        ID3D11Buffer *cbs[] = {constants.Get()};

        context->CSSetShader(shader.Get(), nullptr, 0);
        context->CSSetConstantBuffers(0, 1, cbs);
        context->CSSetSamplers(0, 1, samps);
        context->CSSetShaderResources(0, 1, srvs);
        context->CSSetUnorderedAccessViews(0, 1, uavs, nullptr);
        context->Dispatch((static_cast<UINT>(dstW / 2) + 7) / 8, (static_cast<UINT>(dstH / 2) + 7) / 8, 1);

        // Unbind SRV so caller can release the DXGI desktop texture immediately before CPU readback.
        ID3D11ShaderResourceView *nullSrv[] = {nullptr};
        ID3D11UnorderedAccessView *nullUav[] = {nullptr};
        context->CSSetShaderResources(0, 1, nullSrv);
        context->CSSetUnorderedAccessViews(0, 1, nullUav, nullptr);

        context->CopyResource(staging.Get(), target.Get());
        context->Flush();
        return S_OK;
    }

    HRESULT readback(BYTE *dest, int capacity)
    {
        if (!dest || capacity < dstW * nv12H)
            return E_INVALIDARG;
        D3D11_MAPPED_SUBRESOURCE mapped{};
        CHECK(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
        const BYTE *srcBase = static_cast<const BYTE *>(mapped.pData);
        const UINT pitch = mapped.RowPitch;
        if (pitch == static_cast<UINT>(dstW))
        {
            memcpy(dest, srcBase, static_cast<size_t>(dstW) * nv12H);
        }
        else
        {
            for (int y = 0; y < nv12H; y++)
                memcpy(dest + static_cast<size_t>(y) * dstW, srcBase + static_cast<size_t>(y) * pitch, dstW);
        }
        context->Unmap(staging.Get(), 0);
        return S_OK;
    }

    void clearInputCache()
    {
        srv.Reset();
        lastInput.Reset();
    }
};

API OpenScaler(ID3D11Device *device, ID3D11DeviceContext *context, int srcW, int srcH, int dstW, int dstH, Scaler **out)
{
    if (!out)
        return E_INVALIDARG;
    auto s = std::make_unique<Scaler>();
    CHECK(s->open(device, context, srcW, srcH, dstW, dstH));
    *out = s.release();
    return S_OK;
}

API DispatchScaler(Scaler *scaler, ID3D11Texture2D *source, int transientInput)
{
    if (!scaler)
        return E_INVALIDARG;
    HRESULT hr = scaler->dispatch(source);
    if (transientInput)
        scaler->clearInputCache();
    return hr;
}

API ReadbackScaler(Scaler *scaler, BYTE *dest, int capacity)
{
    if (!scaler)
        return E_INVALIDARG;
    return scaler->readback(dest, capacity);
}

API ScaleToNv12(Scaler *scaler, ID3D11Texture2D *source, BYTE *dest, int capacity, int transientInput)
{
    if (!scaler)
        return E_INVALIDARG;
    HRESULT hr = scaler->dispatch(source);
    if (transientInput)
        scaler->clearInputCache();
    if (FAILED(hr))
        return hr;
    return scaler->readback(dest, capacity);
}

API CloseScaler(Scaler *scaler)
{
    delete scaler;
    return S_OK;
}
