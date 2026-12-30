// Keep FFmpeg's versioned structures on the native side of the Studio ABI.
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <string.h>
#include <stdlib.h>
#ifdef _WIN32
#include "Presentation.h"
#define GPU_FORMAT AV_PIX_FMT_D3D11
#define GPU_DEVICE AV_HWDEVICE_TYPE_D3D11VA

#define API __declspec(dllexport)
#else
#define GPU_FORMAT AV_PIX_FMT_VAAPI
#define GPU_DEVICE AV_HWDEVICE_TYPE_VAAPI
#define API __attribute__((visibility("default")))
typedef void *HANDLE;
#endif
typedef struct {
    AVCodecContext *codec;
    AVPacket *packet;
    AVFrame *gpu;
    AVFrame *cpu;
#ifdef _WIN32
    Presentation surface;
#endif
} Decoder;

static enum AVPixelFormat hardware_only(AVCodecContext *ctx, const enum AVPixelFormat *formats)
{
    for (; *formats != AV_PIX_FMT_NONE; ++formats)
        if (*formats == GPU_FORMAT)
            return *formats;
    return AV_PIX_FMT_NONE;
}

API void decoder_close(Decoder *d)
{
    if (!d) return;
#ifdef _WIN32
    clear_surface(&d->surface);
#endif
    av_frame_free(&d->cpu);
    av_frame_free(&d->gpu);
    av_packet_free(&d->packet);
    avcodec_free_context(&d->codec);
    free(d);
}

API int decoder_open(Decoder **out)
{
    const AVCodec *codec = avcodec_find_decoder(AV_CODEC_ID_H264);
    Decoder *d = calloc(1, sizeof(*d));
    if (!d || !codec || !(d->codec = avcodec_alloc_context3(codec)) ||
        !(d->packet = av_packet_alloc()) || !(d->gpu = av_frame_alloc()) || !(d->cpu = av_frame_alloc())) {
        decoder_close(d);
        return AVERROR(ENOMEM);
    }
    d->codec->get_format = hardware_only;
    d->codec->thread_count = 1;
    d->codec->flags |= AV_CODEC_FLAG_LOW_DELAY;
    d->codec->max_pixels = 3840 * 2160;
    int rc = av_hwdevice_ctx_create(&d->codec->hw_device_ctx, GPU_DEVICE, NULL, NULL, 0);
    if (rc >= 0) rc = avcodec_open2(d->codec, codec, NULL);
    if (rc < 0) {
        decoder_close(d);
        return rc;
    }
    *out = d;
    return 0;
}

// The managed caller owns and pins the destination until decoder_read returns.
static void borrowed_buffer(void *opaque, uint8_t *data) {}

// Each WebRTC callback supplies one complete low-delay access unit.
static int decode(Decoder *d, const uint8_t *data, int length, uint8_t *dest, int capacity, int *width, int *height, HANDLE *shared)
{
    int rc = av_new_packet(d->packet, length);
    if (rc < 0) return rc;
    memcpy(d->packet->data, data, length);
    rc = avcodec_send_packet(d->codec, d->packet);
    av_packet_unref(d->packet);
    if (rc < 0) return rc;
    rc = avcodec_receive_frame(d->codec, d->gpu);
    if (rc == AVERROR(EAGAIN)) return 0;
    if (rc < 0) return rc;
    int w = d->gpu->width, h = d->gpu->height;
    if (d->gpu->format != GPU_FORMAT || w < 1 || h < 1 || w > 3840 || h > 3840 || w * h > 3840 * 2160 ||
        ((w | h) & 1) || (dest && capacity < w * h * 3 / 2)) {
        av_frame_unref(d->gpu);
        return AVERROR_INVALIDDATA;
    }
#ifdef _WIN32
    if (shared) {
        AVHWDeviceContext *device = (AVHWDeviceContext *)d->codec->hw_device_ctx->data;
        HRESULT hr = present_frame(&d->surface, device->hwctx, d->gpu);
        av_frame_unref(d->gpu);
        if (FAILED(hr)) return hr;
        *width = w;
        *height = h;
        *shared = d->surface.handle;
        return 1;
    }
#endif
    // Intermediate pictures update the GPU reference chain but are never presented.
    if (!dest) {
        av_frame_unref(d->gpu);
        return 0;
    }
    // Transfer directly into the caller's contiguous NV12 buffer, including after a resize.
    AVFrame *cpu = d->cpu;
#ifdef _WIN32
    cpu->buf[0] = av_buffer_create(dest, capacity, borrowed_buffer, NULL, 0);
    if (!cpu->buf[0]) {
        av_frame_unref(d->gpu);
        return AVERROR(ENOMEM);
    }
    cpu->format = AV_PIX_FMT_NV12;
    cpu->width = w;
    cpu->height = h;
    cpu->data[0] = dest;
    cpu->data[1] = dest + w * h;
    cpu->linesize[0] = cpu->linesize[1] = w;
    rc = av_hwframe_transfer_data(cpu, d->gpu, 0);
#else
    // VA surfaces can have padded dimensions. Transfer with driver alignment,
    // then copy only visible rows into the pinned, tightly packed NV12 buffer.
    cpu->format = AV_PIX_FMT_NV12;
    rc = av_hwframe_transfer_data(cpu, d->gpu, 0);
    if (rc >= 0) {
        if (cpu->width < w || cpu->height < h || cpu->format != AV_PIX_FMT_NV12) rc = AVERROR_INVALIDDATA;
        else for (int p = 0; p < 2; ++p)
            for (int y = 0; y < (h >> p); ++y)
                memcpy(dest + p*w*h + y*w, cpu->data[p] + y*cpu->linesize[p], w);
    }
#endif
    av_frame_unref(d->gpu);
    av_frame_unref(cpu);
    if (rc < 0) return rc;
    *width = w;
    *height = h;
    return w * h * 3 / 2;
}

API int decoder_present(Decoder *d, const uint8_t *data, int length, HANDLE *shared, int *width, int *height)
{
    return decode(d, data, length, NULL, 0, width, height, shared);
}

API int decoder_read(Decoder *d, const uint8_t *data, int length, uint8_t *dest, int capacity, int *width, int *height)
{
    return decode(d, data, length, dest, capacity, width, height, NULL);
}

API int decoder_advance(Decoder *d, const uint8_t *data, int length)
{
    return decoder_read(d, data, length, NULL, 0, NULL, NULL);
}
