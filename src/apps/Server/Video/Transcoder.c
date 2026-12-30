// Optional x64 Windows worker. All slots share the preferred NVIDIA D3D11 device.
// stdin: slot, height cap, packet length (little-endian uint32), Annex B.
// A zero length releases a slot. stdout: signed length (negative for IDR),
// followed by the packet. Zero reports a session failure or acknowledges release.
#include <windows.h>
#include <libavutil/imgutils.h>
#include <fcntl.h>
#include <io.h>
#include <stdio.h>
#include <stdint.h>
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libswscale/swscale.h>

// Reuse the Host hardware-only Media Foundation bridge on non-NVENC systems.
static HRESULT (__cdecl *open_mf)(int,int,int,int,UINT32,void **);
static HRESULT (__cdecl *process_mf)(void *,const BYTE *,int,LONGLONG,int,int,BYTE *,int,int *,LONGLONG *);
static HRESULT (__cdecl *close_mf)(void *);
static UINT32 adapter;

typedef struct {
    void *mf;
    uint8_t *packed;
    AVCodecContext *dec, *enc;
    AVFrame *src, *dst;
    struct SwsContext *scale;
    AVPacket *out;
    int64_t pts;
    int width, height;
} Stream;

static void close_encoder(Stream *s) {
    if (s->mf) close_mf(s->mf);
    s->mf = NULL;
    av_freep(&s->packed);
    avcodec_free_context(&s->enc);
}

static void release(Stream *s) {
    close_encoder(s);
    avcodec_free_context(&s->dec);
    av_frame_free(&s->src);
    av_frame_free(&s->dst);
    av_packet_free(&s->out);
    sws_freeContext(s->scale);
    *s = (Stream){0};
}

static int start(Stream *s) {
    const AVCodec *decoder = avcodec_find_decoder(AV_CODEC_ID_H264);
    if (!decoder || !(s->dec = avcodec_alloc_context3(decoder))) return 0;
    s->dec->thread_count = 1;
    s->dec->max_pixels = 4096 * 2304;
    s->src = av_frame_alloc();
    s->dst = av_frame_alloc();
    s->out = av_packet_alloc();
    return s->src && s->dst && s->out && avcodec_open2(s->dec, decoder, NULL) >= 0;
}

static int encode(Stream *s, AVBufferRef *device, int height) {
    const AVCodec *encoder = avcodec_find_encoder_by_name("h264_nvenc");
    if (!(s->enc = avcodec_alloc_context3(encoder))) return 0;
    AVCodecContext *e = s->enc;
    int w = s->src->width, h = s->src->height;
    int width = height == 480 ? 854 : 1280;
    double fit = FFMIN(1.0, FFMIN((double)width/w, (double)height/h));
    e->width = (int)(w * fit) & ~1;
    e->height = (int)(h * fit) & ~1;
    if (e->width < 2 || e->height < 2) return 0;
    e->pix_fmt = AV_PIX_FMT_NV12;
    e->framerate = (AVRational){12,1};
    e->time_base = (AVRational){1,12};
    e->bit_rate = height == 480 ? 400000 : 900000;
    e->rc_max_rate = e->rc_buffer_size = e->bit_rate;
    e->gop_size = 12;
    e->max_b_frames = 0;
    if (device && !(e->hw_device_ctx = av_buffer_ref(device))) return 0;
    AVDictionary *opts = NULL;
    av_dict_set(&opts, "tune", "ull", 0);
    av_dict_set(&opts, "zerolatency", "1", 0);
    av_dict_set(&opts, "delay", "0", 0);
    int rc = device && encoder ? avcodec_open2(e, encoder, &opts) : -1;
    av_dict_free(&opts);
    if (rc < 0) {
        if (!open_mf || !process_mf || !close_mf ||
            FAILED(open_mf(e->width, e->height, 12, (int)e->bit_rate, adapter, &s->mf))) return 0;
        s->packed = av_malloc(e->width * e->height * 3 / 2);
        if (!s->packed) return 0;
    }
    s->dst->format = e->pix_fmt;
    s->dst->width = e->width;
    s->dst->height = e->height;
    return av_frame_get_buffer(s->dst, 32) >= 0;
}

static int process(Stream *s, AVBufferRef *device, int height, AVPacket *in) {
    if (!s->dec && !start(s)) return 0;
    if (avcodec_send_packet(s->dec, in) < 0 || avcodec_receive_frame(s->dec, s->src) < 0) return 0;
    // A live-only source can change canvas without changing its sequence.
    if (s->width != s->src->width || s->height != s->src->height) {
        close_encoder(s);
        av_frame_unref(s->dst);
        s->width = s->src->width;
        s->height = s->src->height;
        s->pts = 0;
    }
    if (s->width <= (height == 480 ? 854 : 1280) && s->height <= height) {
        int key = s->src->flags & AV_FRAME_FLAG_KEY;
        av_frame_unref(s->src);
        if (av_packet_ref(s->out, in) < 0) return 0;
        return key ? -in->size : in->size;
    }
    if (!s->enc && !encode(s, device, height)) return 0;
    AVFrame *src = s->src, *dst = s->dst;
    s->scale = sws_getCachedContext(s->scale, src->width, src->height, src->format,
        dst->width, dst->height, dst->format, SWS_BICUBIC, NULL, NULL, NULL);
    if (!s->scale || av_frame_make_writable(dst) < 0 || sws_scale_frame(s->scale, dst, src) < 0) return 0;
    dst->pts = s->pts++;
    av_frame_unref(src);
    if (s->mf) {
        int capacity = dst->width * dst->height * 2, length = 0;
        int n = av_image_copy_to_buffer(s->packed, capacity * 3 / 4, (const uint8_t *const *)dst->data,
            dst->linesize, AV_PIX_FMT_NV12, dst->width, dst->height, 1);
        LONGLONG stamp;
        if (n < 0 || av_new_packet(s->out, capacity) < 0) return 0;
        if (FAILED(process_mf(s->mf, s->packed, n, dst->pts * 10000000 / 12,
            (int)s->enc->bit_rate, dst->pts % 12 == 0, s->out->data, capacity, &length, &stamp)) ||
            length <= 0 || length > capacity) return 0;
        s->out->size = length;
        for (int i = 3; i < length; ++i) {
            uint8_t *p = s->out->data + i;
            if (!p[-3] && !p[-2] && p[-1] == 1 && (*p & 31) == 5) return -length;
        }
        return dst->pts == 0 ? 0 : length;
    }
    if (avcodec_send_frame(s->enc, dst) < 0 || avcodec_receive_packet(s->enc, s->out) < 0) return 0;
    return s->out->flags & AV_PKT_FLAG_KEY ? -s->out->size : s->out->size;
}

int main(int argc, char **argv) {
    if (argc == 2) adapter = strtoul(argv[1], NULL, 16);
    if (SUCCEEDED(CoInitializeEx(NULL, COINIT_MULTITHREADED))) {
        HMODULE bridge = LoadLibraryExW(L"UnisonVideo.dll", NULL,
            LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (bridge) {
            open_mf = (void *)GetProcAddress(bridge, "OpenAdapterCodec");
            process_mf = (void *)GetProcAddress(bridge, "ProcessCodec");
            close_mf = (void *)GetProcAddress(bridge, "CloseCodec");
        }
    }
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    AVBufferRef *device = NULL;
    AVDictionary *opts = NULL;
    av_dict_set(&opts, "vendor_id", "0x10de", 0);
    if (argc == 1) av_hwdevice_ctx_create(&device, AV_HWDEVICE_TYPE_D3D11VA, NULL, opts, 0);
    if (!device && !open_mf) return 1;
    av_dict_free(&opts);
    Stream streams[8] = {0};
    AVPacket *packet = av_packet_alloc();
    if (!packet) return 2;
    uint32_t header[3];
    while (fread(header, sizeof(header), 1, stdin)) {
        uint32_t slot = header[0], height = header[1], length = header[2];
        if (slot >= 8 || (height != 480 && height != 720) || length > 16777216) return 3;
        Stream *s = &streams[slot];
        int result = 0;
        if (length) {
            if (av_new_packet(packet, length) < 0 || fread(packet->data, 1, length, stdin) != length) return 4;
            result = process(s, device, height, packet);
            av_packet_unref(packet);
        }
        if (!result) release(s);
        if (!fwrite(&result, sizeof(result), 1, stdout)) return 5;
        if (result) {
            if (fwrite(s->out->data, 1, s->out->size, stdout) != (size_t)s->out->size) return 6;
            av_packet_unref(s->out);
        }
        if (fflush(stdout)) return 7;
    }
    for (int i = 0; i < 8; ++i) release(&streams[i]);
    av_packet_free(&packet);
    av_buffer_unref(&device);
    return 0;
}
