#define NOMINMAX
#include <algorithm>
#include <atomic>
#include <codecapi.h>
#include <cstring>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <memory>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mutex>
#include <vector>
#include <windows.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport) HRESULT __cdecl
#define CHECK(expr)                                                                                                    \
    do                                                                                                                 \
    {                                                                                                                  \
        HRESULT hr_ = (expr);                                                                                          \
        if (FAILED(hr_))                                                                                               \
            return hr_;                                                                                                \
    } while (0)

#ifndef UNISON_WIN7
API VideoAdapter(UINT index, UINT *id, WCHAR *name, int capacity)
{
    ComPtr<IDXGIFactory1> factory;
    CHECK(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
    ComPtr<IDXGIAdapter1> gpu;
    HRESULT hr = factory->EnumAdapters1(index, &gpu);
    if (hr == DXGI_ERROR_NOT_FOUND)
        return S_FALSE;
    CHECK(hr);
    DXGI_ADAPTER_DESC1 desc{};
    CHECK(gpu->GetDesc1(&desc));
    *id = desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE ? 0 : (desc.VendorId << 16) | desc.DeviceId;
    return wcscpy_s(name, capacity, desc.Description) ? E_INVALIDARG : S_OK;
}
#endif

class EventPump final : public IMFAsyncCallback
{
    std::atomic<ULONG> refs{1};
    std::mutex lock;
    std::mutex callback;
    ComPtr<IMFMediaEventGenerator> source;
    HANDLE signal = nullptr;
    int needInput = 0;
    int haveOutput = 0;
    HRESULT failure = S_OK;
    bool stopped = false;

  public:
    EventPump() { signal = CreateEventW(nullptr, FALSE, FALSE, nullptr); }
    ~EventPump()
    {
        if (signal)
            CloseHandle(signal);
    }
    bool valid() const { return signal != nullptr; }

    HRESULT start(IMFMediaEventGenerator *gen)
    {
        std::lock_guard<std::mutex> guard(lock);
        source = gen;
        return gen->BeginGetEvent(this, nullptr);
    }

    // Keep callbacks out of media type negotiation. A failed pump has stopped
    // requesting events and cannot be made healthy by resetting its counters.
    std::unique_lock<std::mutex> suspendCallbacks() { return std::unique_lock<std::mutex>(callback); }

    HRESULT clear()
    {
        std::lock_guard<std::mutex> guard(lock);
        if (stopped || !source || haveOutput != 0)
            return E_UNEXPECTED;
        if (FAILED(failure))
            return failure;
        needInput = 0;
        return S_OK;
    }

    void stop()
    {
        // Drain EndGetEvent, rearming and local COM releases before the
        // transform is flushed. Later queued callbacks see stopped.
        std::lock_guard<std::mutex> pending(callback);
        std::lock_guard<std::mutex> guard(lock);
        stopped = true;
        source.Reset();
        if (signal)
            SetEvent(signal);
    }

    STDMETHODIMP QueryInterface(REFIID riid, void **ppv) override
    {
        if (!ppv)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IMFAsyncCallback)
        {
            *ppv = static_cast<IMFAsyncCallback *>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return refs.fetch_add(1, std::memory_order_relaxed) + 1; }
    STDMETHODIMP_(ULONG) Release() override
    {
        ULONG n = refs.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (n == 0)
            delete this;
        return n;
    }

    STDMETHODIMP GetParameters(DWORD *flags, DWORD *queue) override
    {
        *flags = 0;
#ifdef UNISON_WIN7
        *queue = MFASYNC_CALLBACK_QUEUE_STANDARD;
#else
        *queue = MFASYNC_CALLBACK_QUEUE_MULTITHREADED;
#endif
        return S_OK;
    }

    STDMETHODIMP Invoke(IMFAsyncResult *result) override
    {
        std::lock_guard<std::mutex> pending(callback);
        ComPtr<IMFMediaEventGenerator> gen;
        {
            std::lock_guard<std::mutex> guard(lock);
            if (stopped || !source)
                return S_OK;
            gen = source;
        }
        ComPtr<IMFMediaEvent> e;
        HRESULT hr = gen->EndGetEvent(result, &e);
        MediaEventType type = MEUnknown;
        HRESULT status = S_OK;
        if (SUCCEEDED(hr) && e)
        {
            hr = e->GetType(&type);
            if (SUCCEEDED(hr))
                hr = e->GetStatus(&status);
        }
        bool arm = false;
        {
            std::lock_guard<std::mutex> guard(lock);
            if (!stopped)
            {
                if (FAILED(hr))
                    failure = hr;
                else if (FAILED(status))
                    failure = status;
                else
                {
                    if (type == METransformNeedInput)
                        needInput++;
                    else if (type == METransformHaveOutput)
                        haveOutput++;
                    arm = true;
                }
                SetEvent(signal);
            }
        }
        if (arm)
        {
            HRESULT next = gen->BeginGetEvent(this, nullptr);
            if (FAILED(next))
            {
                std::lock_guard<std::mutex> guard(lock);
                if (!stopped && SUCCEEDED(failure))
                    failure = next;
                SetEvent(signal);
            }
        }
        return S_OK;
    }

    HRESULT waitInput(ULONGLONG deadline)
    {
        for (;;)
        {
            {
                std::lock_guard<std::mutex> guard(lock);
                if (FAILED(failure))
                    return failure;
                if (haveOutput > 0)
                    return E_UNEXPECTED;
                if (needInput > 0)
                {
                    needInput--;
                    return S_OK;
                }
            }
            ULONGLONG now = GetTickCount64();
            if (now >= deadline)
                return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            WaitForSingleObject(signal, static_cast<DWORD>(deadline - now));
        }
    }

    HRESULT waitOutput(ULONGLONG deadline)
    {
        for (;;)
        {
            {
                std::lock_guard<std::mutex> guard(lock);
                if (FAILED(failure))
                    return failure;
                if (haveOutput > 0)
                {
                    haveOutput--;
                    return S_OK;
                }
            }
            ULONGLONG now = GetTickCount64();
            if (now >= deadline)
                return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            WaitForSingleObject(signal, static_cast<DWORD>(deadline - now));
        }
    }
};

struct Codec
{
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<ICodecAPI> controls;
    ComPtr<IMFActivate> active;
    ComPtr<EventPump> pump;
    std::vector<ComPtr<IMFSample>> inPool;
    std::vector<ComPtr<IMFSample>> outPool;
    DWORD inPoolSize = 0, outPoolSize = 0;
    UINT32 width, height, fps, rate;
    bool streaming = false;
    bool forceKey = false;
    ~Codec() { release(); }
    void release()
    {
        if (pump)
            pump->stop();
        // Release streaming resources before shutting down the hardware transform.
        if (transform && streaming)
        {
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        }
        events.Reset();
        controls.Reset();
        transform.Reset();
        if (active)
            active->ShutdownObject();
        active.Reset();
        pump.Reset();
        inPool.clear();
        outPool.clear();
        inPoolSize = outPoolSize = 0;
        streaming = false;
        forceKey = false;
    }

    HRESULT set(const GUID &key, ULONG value)
    {
        VARIANT v{};
        v.vt = VT_UI4;
        v.ulVal = value;
        return controls->SetValue(&key, &v);
    }
    HRESULT format(IMFMediaType **out, GUID subtype)
    {
        ComPtr<IMFMediaType> type;
        CHECK(MFCreateMediaType(&type));
        CHECK(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        CHECK(type->SetGUID(MF_MT_SUBTYPE, subtype));
        CHECK(MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, width, height));
        CHECK(MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, fps, 1));
        CHECK(MFSetAttributeRatio(type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
        CHECK(type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        *out = type.Detach();
        return S_OK;
    }
    HRESULT outputType()
    {
        for (DWORD i = 0;; i++)
        {
            ComPtr<IMFMediaType> type;
            CHECK(transform->GetOutputAvailableType(0, i, &type));
            GUID sub{};
            if (SUCCEEDED(type->GetGUID(MF_MT_SUBTYPE, &sub)) && sub == MFVideoFormat_H264)
            {
                CHECK(transform->SetOutputType(0, type.Get(), 0));
                return S_OK;
            }
        }
    }
    static std::mutex &clsidLock()
    {
        static std::mutex m;
        return m;
    }
    static bool &hasAutoClsid()
    {
        static bool has = false;
        return has;
    }
    static GUID &autoClsid()
    {
        static GUID id{};
        return id;
    }
    HRESULT configureClsid(const GUID &clsid, IMFMediaType *h264, IMFMediaType *nv12)
    {
        CHECK(CoCreateInstance(clsid, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)));
        ComPtr<IMFAttributes> attrs;
        CHECK(transform->GetAttributes(&attrs));
        CHECK(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
        CHECK(transform.As(&events));
        return configureEncoder(h264, nv12);
    }
    HRESULT start(UINT32 adapter)
    {
        ComPtr<IMFMediaType> h264, nv12;
        CHECK(format(&h264, MFVideoFormat_H264));
        CHECK(format(&nv12, MFVideoFormat_NV12));
        if (!adapter)
        {
            GUID cached{};
            bool useCached = false;
            {
                std::lock_guard<std::mutex> guard(clsidLock());
                if (hasAutoClsid())
                {
                    cached = autoClsid();
                    useCached = true;
                }
            }
            if (useCached)
            {
                if (SUCCEEDED(configureClsid(cached, h264.Get(), nv12.Get())))
                    return S_OK;
                release();
                std::lock_guard<std::mutex> guard(clsidLock());
                hasAutoClsid() = false;
            }
        }
        IMFActivate **list = nullptr;
        UINT32 count = 0;
        MFT_REGISTER_TYPE_INFO in = {MFMediaType_Video, MFVideoFormat_NV12},
                               out = {MFMediaType_Video, MFVideoFormat_H264};
        constexpr UINT flags = MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER;
        if (adapter)
        {
#ifdef UNISON_WIN7
            return E_NOTIMPL; // Windows 7 has no MFTEnum2 adapter selection.
#else
            ComPtr<IDXGIFactory1> factory;
            CHECK(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
            ComPtr<IMFAttributes> filter;
            CHECK(MFCreateAttributes(&filter, 1));
            bool found = false;
            for (UINT i = 0;; ++i)
            {
                ComPtr<IDXGIAdapter1> gpu;
                HRESULT hr = factory->EnumAdapters1(i, &gpu);
                if (hr == DXGI_ERROR_NOT_FOUND)
                    break;
                CHECK(hr);
                DXGI_ADAPTER_DESC1 desc{};
                CHECK(gpu->GetDesc1(&desc));
                if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) || desc.VendorId != (adapter >> 16) ||
                    desc.DeviceId != (adapter & 0xffff))
                    continue;
                if (found)
                    return HRESULT_FROM_WIN32(ERROR_DUP_NAME);
                found = true;
                CHECK(filter->SetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<const BYTE *>(&desc.AdapterLuid),
                                      sizeof(desc.AdapterLuid)));
            }
            if (!found)
                return DXGI_ERROR_NOT_FOUND;
            CHECK(MFTEnum2(MFT_CATEGORY_VIDEO_ENCODER, flags, &in, &out, filter.Get(), &list, &count));
#endif
        }
        else
            CHECK(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flags, &in, &out, &list, &count));
        // Some Intel drivers register the same hardware MFT twice. Activating
        // the PCI-instance registration repeatedly retains handles. Prefer
        // its unbound twin without changing the order of other codecs.
        constexpr GUID deviceInstance = {0x556155e0, 0x8b27, 0x44ac, {0x8d, 0xbf, 0x25, 0x47, 0xb9, 0xbd, 0x71, 0x12}};
        HRESULT activation = MF_E_TOPO_CODEC_NOT_FOUND;
        for (UINT32 i = 0; i < count && !transform; i++)
        {
            GUID clsid;
            UINT32 length;
            if (SUCCEEDED(list[i]->GetStringLength(deviceInstance, &length)) &&
                SUCCEEDED(list[i]->GetGUID(MFT_TRANSFORM_CLSID_Attribute, &clsid)))
            {
                for (UINT32 j = i + 1; j < count; j++)
                {
                    GUID other;
                    if (SUCCEEDED(list[j]->GetGUID(MFT_TRANSFORM_CLSID_Attribute, &other)) && clsid == other &&
                        list[j]->GetStringLength(deviceInstance, &length) == MF_E_ATTRIBUTENOTFOUND)
                    {
                        std::swap(list[i], list[j]);
                        break;
                    }
                }
            }
            activation = configure(list[i], h264.Get(), nv12.Get());
            if (FAILED(activation))
                release();
            else if (!adapter && list[i]->GetStringLength(deviceInstance, &length) == MF_E_ATTRIBUTENOTFOUND &&
                     SUCCEEDED(list[i]->GetGUID(MFT_TRANSFORM_CLSID_Attribute, &clsid)))
            {
                std::lock_guard<std::mutex> guard(clsidLock());
                autoClsid() = clsid;
                hasAutoClsid() = true;
            }
        }
        for (UINT32 i = 0; i < count; i++)
            list[i]->Release();
        CoTaskMemFree(list);
        return activation;
    }
    HRESULT configure(IMFActivate *candidate, IMFMediaType *h264, IMFMediaType *nv12)
    {
        CHECK(candidate->ActivateObject(IID_PPV_ARGS(&transform)));
        active = candidate;
        ComPtr<IMFAttributes> attrs;
        CHECK(transform->GetAttributes(&attrs));
        CHECK(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
        CHECK(transform.As(&events));
        return configureEncoder(h264, nv12);
    }
#ifdef UNISON_WIN7
    HRESULT startSoftware()
    {
        ComPtr<IMFMediaType> h264, nv12;
        CHECK(format(&h264, MFVideoFormat_H264));
        CHECK(format(&nv12, MFVideoFormat_NV12));
        CHECK(CoCreateInstance(CLSID_CMSH264EncoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)));
        return configureEncoder(h264.Get(), nv12.Get());
    }
#endif
    HRESULT configureEncoder(IMFMediaType *h264, IMFMediaType *nv12)
    {
        CHECK(transform.As(&controls));
        set(CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_CBR);
        set(CODECAPI_AVEncCommonQualityVsSpeed, 0);
        set(CODECAPI_AVEncMPVGOPSize, 2 * fps);
        set(CODECAPI_AVEncMPVDefaultBPictureCount, 0);
        VARIANT v{};
        v.vt = VT_BOOL;
        v.boolVal = VARIANT_TRUE;
        controls->SetValue(&CODECAPI_AVLowLatencyMode, &v);
        CHECK(h264->SetUINT32(MF_MT_AVG_BITRATE, rate));
        CHECK(h264->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base));
        CHECK(transform->SetOutputType(0, h264, 0));
        CHECK(transform->SetInputType(0, nv12, 0));
        if (events && !pump)
        {
            ComPtr<EventPump> p;
            p.Attach(new EventPump());
            if (!p->valid())
                return HRESULT_FROM_WIN32(GetLastError());
            CHECK(p->start(events.Get()));
            pump = p;
        }
        CHECK(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        streaming = true;
        return transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }
    HRESULT reset(UINT32 newW, UINT32 newH, UINT32 newFps, UINT32 newRate)
    {
        if (!transform || !events || !pump)
            return E_UNEXPECTED;
        auto pending = pump->suspendCallbacks();
        CHECK(pump->clear());
        if (streaming)
        {
            CHECK(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0));
            CHECK(transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0));
            CHECK(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0));
            streaming = false;
        }
        bool changed = (newW != width || newH != height || newFps != fps);
        width = newW;
        height = newH;
        fps = newFps;
        rate = newRate;
        forceKey = true;
        if (changed)
        {
            transform->SetInputType(0, nullptr, 0);
            transform->SetOutputType(0, nullptr, 0);
            inPool.clear();
            outPool.clear();
            inPoolSize = outPoolSize = 0;
            ComPtr<IMFMediaType> h264, nv12;
            CHECK(format(&h264, MFVideoFormat_H264));
            CHECK(format(&nv12, MFVideoFormat_NV12));
            return configureEncoder(h264.Get(), nv12.Get());
        }
        set(CODECAPI_AVEncCommonMeanBitRate, rate);
        CHECK(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        streaming = true;
        return transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }
    static bool isExclusive(IMFSample *s)
    {
        s->AddRef();
        if (s->Release() != 1)
            return false;
        ComPtr<IMFMediaBuffer> b;
        if (FAILED(s->GetBufferByIndex(0, &b)) || !b)
            return false;
        b->AddRef();
        return b->Release() == 2;
    }
    HRESULT acquireSample(std::vector<ComPtr<IMFSample>> &pool, DWORD &poolSize, DWORD size, IMFSample **out,
                          const BYTE *data = nullptr)
    {
        if (poolSize < size)
        {
            pool.clear();
            poolSize = size;
        }
        ComPtr<IMFSample> s;
        for (auto &candidate : pool)
        {
            if (isExclusive(candidate.Get()))
            {
                s = candidate;
                break;
            }
        }
        if (!s)
        {
            ComPtr<IMFMediaBuffer> b;
            CHECK(MFCreateSample(&s));
            CHECK(MFCreateMemoryBuffer(size, &b));
            CHECK(s->AddBuffer(b.Get()));
            if (pool.size() < 4)
                pool.push_back(s);
        }
        ComPtr<IMFMediaBuffer> b;
        CHECK(s->GetBufferByIndex(0, &b));
        if (data)
        {
            BYTE *ptr = nullptr;
            CHECK(b->Lock(&ptr, nullptr, nullptr));
            memcpy(ptr, data, size);
            CHECK(b->Unlock());
            CHECK(b->SetCurrentLength(size));
        }
        else
        {
            CHECK(b->SetCurrentLength(0));
        }
        *out = s.Detach();
        return S_OK;
    }
    HRESULT receive(BYTE *dest, DWORD capacity, int *length, LONGLONG *stamp)
    {
        MFT_OUTPUT_STREAM_INFO info{};
        CHECK(transform->GetOutputStreamInfo(0, &info));
        MFT_OUTPUT_DATA_BUFFER output{};
        ComPtr<IMFSample> s;
        if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES))
        {
            CHECK(acquireSample(outPool, outPoolSize, std::max(info.cbSize, capacity), &s));
            output.pSample = s.Get();
        }
        DWORD status = 0;
        HRESULT hr = transform->ProcessOutput(0, 1, &output, &status);
        if (output.pEvents)
            output.pEvents->Release();
        if (!s)
            s.Attach(output.pSample);
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            CHECK(outputType());
            return S_FALSE;
        }
        CHECK(hr);
        if (!s)
            return E_UNEXPECTED;
        ComPtr<IMFMediaBuffer> b;
        CHECK(s->ConvertToContiguousBuffer(&b));
        CHECK(s->GetSampleTime(stamp));
        DWORD n;
        BYTE *ptr;
        CHECK(b->Lock(&ptr, nullptr, &n));
        if (n <= capacity)
            memcpy(dest, ptr, n);
        CHECK(b->Unlock());
        if (n > capacity)
            return E_BOUNDS;
        *length = n;
        return S_OK;
    }
};

static HRESULT openCodec(int w, int h, int fps, int rate, UINT32 adapter, Codec **out, bool software)
{
    if (!out || fps <= 0 || w <= 0 || h <= 0 || (w | h) & 1 || rate <= 0)
        return E_INVALIDARG;
    CHECK(MFStartup(MF_VERSION));
    auto c = std::make_unique<Codec>();
    c->width = w;
    c->height = h;
    c->fps = fps;
    c->rate = rate;
#ifdef UNISON_WIN7
    HRESULT hr = software ? c->startSoftware() : c->start(adapter);
#else
    HRESULT hr = c->start(adapter);
#endif
    if (FAILED(hr))
    {
        c.reset();
        MFShutdown();
        return hr;
    }
    *out = c.release();
    return S_OK;
}
API OpenAdapterCodec(int w, int h, int fps, int rate, UINT32 adapter, Codec **out)
{
    return openCodec(w, h, fps, rate, adapter, out, false);
}
#ifdef UNISON_WIN7
API OpenSoftwareCodec(int w, int h, int fps, int rate, Codec **out)
{
    return openCodec(w, h, fps, rate, 0, out, true);
}
#endif
API CloseCodec(Codec *c)
{
    delete c;
    return MFShutdown();
}
API ResetCodec(Codec *c, int w, int h, int fps, int rate)
{
    if (!c || fps <= 0 || w <= 0 || h <= 0 || (w | h) & 1 || rate <= 0)
        return E_INVALIDARG;
    return c->reset(w, h, fps, rate);
}
API ProcessCodec(Codec *c, const BYTE *src, int n, LONGLONG time, int rate, int key, BYTE *dest, int capacity,
                 int *length, LONGLONG *stamp)
{
    *length = 0;
    auto end = GetTickCount64() + 1000;
    if (c->pump)
        CHECK(c->pump->waitInput(end));
    if (rate != c->rate)
    {
        CHECK(c->set(CODECAPI_AVEncCommonMeanBitRate, rate));
        c->rate = rate;
    }
    if (key || c->forceKey)
    {
        c->forceKey = false;
        HRESULT hr = c->set(CODECAPI_AVEncVideoForceKeyFrame, 1);
#ifdef UNISON_WIN7
        // Windows 7's synchronous Microsoft encoder returns E_NOTIMPL here.
        // Restart at the requested boundary for a fresh IDR with SPS/PPS.
        // Hardware transforms have a live event pump and must keep their session.
        if (hr == E_NOTIMPL && !c->pump)
        {
            c->release();
            hr = c->startSoftware();
        }
#endif
        CHECK(hr);
    }
    ComPtr<IMFSample> input;
    CHECK(c->acquireSample(c->inPool, c->inPoolSize, n, &input, src));
    CHECK(input->SetSampleTime(time));
    CHECK(input->SetSampleDuration(10000000 / c->fps));
    CHECK(c->transform->ProcessInput(0, input.Get(), 0));
    for (;;)
    {
        if (GetTickCount64() > end)
            return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        if (c->pump)
            CHECK(c->pump->waitOutput(end));
        HRESULT hr = c->receive(dest, capacity, length, stamp);
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
            return S_OK;
        if (hr != S_FALSE)
            return hr;
    }
}
