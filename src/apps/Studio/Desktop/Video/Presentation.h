// D3D11VA owns the NV12 array. Convert its current slice directly into the
// shared BGRA texture that Avalonia imports once per picture size.
#define COBJMACROS
#include <initguid.h>
#include <d3d11.h>
#include <libavutil/hwcontext_d3d11va.h>

typedef struct {
    ID3D11VideoDevice *device;
    ID3D11VideoContext *context;
    ID3D11VideoProcessorEnumerator *formats;
    ID3D11VideoProcessor *processor;
    ID3D11Texture2D *texture;
    ID3D11VideoProcessorOutputView *target;
    IDXGIKeyedMutex *mutex;
    HANDLE handle;
    int width, height;
} Presentation;

static void clear_surface(Presentation *p)
{
    if (p->mutex) IDXGIKeyedMutex_Release(p->mutex);
    if (p->target) ID3D11VideoProcessorOutputView_Release(p->target);
    if (p->texture) ID3D11Texture2D_Release(p->texture);
    if (p->processor) ID3D11VideoProcessor_Release(p->processor);
    if (p->formats) ID3D11VideoProcessorEnumerator_Release(p->formats);
    if (p->context) ID3D11VideoContext_Release(p->context);
    if (p->device) ID3D11VideoDevice_Release(p->device);
    // GetSharedHandle returns a borrowed DXGI handle.
    *p = (Presentation){0};
}

#define CHECK(call) do { HRESULT hr_ = (call); if (FAILED(hr_)) return hr_; } while (0)
static HRESULT create_surface(Presentation *p, AVD3D11VADeviceContext *gpu, int w, int h)
{
    CHECK(ID3D11Device_QueryInterface(gpu->device, &IID_ID3D11VideoDevice, (void **)&p->device));
    CHECK(ID3D11DeviceContext_QueryInterface(gpu->device_context, &IID_ID3D11VideoContext, (void **)&p->context));
    D3D11_VIDEO_PROCESSOR_CONTENT_DESC info = {
        .InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
        .InputFrameRate = {30,1}, .OutputFrameRate = {30,1},
        .InputWidth = w, .InputHeight = h, .OutputWidth = w, .OutputHeight = h,
        .Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
    };
    CHECK(ID3D11VideoDevice_CreateVideoProcessorEnumerator(p->device, &info, &p->formats));
    CHECK(ID3D11VideoDevice_CreateVideoProcessor(p->device, p->formats, 0, &p->processor));
    D3D11_TEXTURE2D_DESC desc = {
        .Width = w, .Height = h, .MipLevels = 1, .ArraySize = 1,
        .Format = DXGI_FORMAT_B8G8R8A8_UNORM, .SampleDesc = {1,0},
        .BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
        .MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX
    };
    CHECK(ID3D11Device_CreateTexture2D(gpu->device, &desc, NULL, &p->texture));
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC output = {.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D};
    CHECK(ID3D11VideoDevice_CreateVideoProcessorOutputView(p->device, (ID3D11Resource *)p->texture,
        p->formats, &output, &p->target));
    CHECK(ID3D11Texture2D_QueryInterface(p->texture, &IID_IDXGIKeyedMutex, (void **)&p->mutex));
    IDXGIResource *resource = NULL;
    CHECK(ID3D11Texture2D_QueryInterface(p->texture, &IID_IDXGIResource, (void **)&resource));
    HRESULT hr = IDXGIResource_GetSharedHandle(resource, &p->handle);
    IDXGIResource_Release(resource);
    CHECK(hr);
    RECT visible = {0, 0, w, h};
    ID3D11VideoContext_VideoProcessorSetStreamSourceRect(p->context, p->processor, 0, TRUE, &visible);
    ID3D11VideoContext_VideoProcessorSetStreamAutoProcessingMode(p->context, p->processor, 0, FALSE);
    // The Host converts to limited-range BT.601.
    D3D11_VIDEO_PROCESSOR_COLOR_SPACE input = {0};
    ID3D11VideoContext_VideoProcessorSetStreamColorSpace(p->context, p->processor, 0, &input);
    p->width = w;
    p->height = h;
    return S_OK;
}

static HRESULT present_frame(Presentation *p, AVD3D11VADeviceContext *gpu, AVFrame *frame)
{
    if (p->width != frame->width || p->height != frame->height) {
        clear_surface(p);
        CHECK(create_surface(p, gpu, frame->width, frame->height));
    }
    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc = {.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D};
    desc.Texture2D.ArraySlice = (UINT)(uintptr_t)frame->data[1];
    ID3D11VideoProcessorInputView *view = NULL;
    CHECK(ID3D11VideoDevice_CreateVideoProcessorInputView(p->device, (ID3D11Resource *)frame->data[0],
        p->formats, &desc, &view));
    D3D11_VIDEO_PROCESSOR_STREAM stream = {.Enable = TRUE, .pInputSurface = view};
    HRESULT hr = IDXGIKeyedMutex_AcquireSync(p->mutex, 0, 1000);
    if (hr == S_OK) {
        hr = ID3D11VideoContext_VideoProcessorBlt(p->context, p->processor, p->target, 0, 1, &stream);
        HRESULT released = IDXGIKeyedMutex_ReleaseSync(p->mutex, 0);
        if (SUCCEEDED(hr)) hr = released;
    } else if (SUCCEEDED(hr)) hr = E_FAIL;
    ID3D11VideoProcessorInputView_Release(view);
    return hr;
}
#undef CHECK
