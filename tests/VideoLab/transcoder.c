// Lab only: one length-prefixed Annex B access unit per input. Each session
// decodes, scales and encodes independently. Only the device may be shared.
#include <windows.h>
#include <psapi.h>
#include <fcntl.h>
#include <io.h>
#include <stdio.h>
#include <stdlib.h>
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libswscale/swscale.h>

static void check(int rc) {
    if (rc < 0) {
        fprintf(stderr, "FFmpeg: %s\n", av_err2str(rc));
        exit(1);
    }
}

typedef struct {
    AVCodecContext *dec, *enc;
    AVFrame *src, *dst;
    struct SwsContext *scale;
    AVPacket *out;
} Stream;

static void start(Stream *s, AVBufferRef *device) {
    const AVCodec *decoder = avcodec_find_decoder(AV_CODEC_ID_H264);
    const AVCodec *encoder = avcodec_find_encoder_by_name("h264_nvenc");
    if (!encoder || !decoder) exit(2);
    s->dec = avcodec_alloc_context3(decoder);
    s->dec->thread_count = 1;
    check(avcodec_open2(s->dec, decoder, NULL));
    AVCodecContext *e = s->enc = avcodec_alloc_context3(encoder);
    e->width = 512;
    e->height = 390;
    e->pix_fmt = AV_PIX_FMT_NV12;
    e->framerate = (AVRational){12, 1};
    e->time_base = (AVRational){1, 12};
    e->sample_aspect_ratio = (AVRational){4875, 4864};
    e->bit_rate = 350000;
    e->rc_max_rate = 450000;
    e->rc_buffer_size = 350000;
    e->gop_size = 12;
    e->max_b_frames = 0;
    if (device) e->hw_device_ctx = av_buffer_ref(device);
    AVDictionary *opts = NULL;
    av_dict_set(&opts, "tune", "ull", 0);
    av_dict_set(&opts, "zerolatency", "1", 0);
    av_dict_set(&opts, "delay", "0", 0);
    check(avcodec_open2(e, encoder, &opts));
    if (av_dict_count(opts)) exit(3);
    av_dict_free(&opts);
    s->src = av_frame_alloc();
    s->dst = av_frame_alloc();
    s->dst->format = e->pix_fmt;
    s->dst->width = e->width;
    s->dst->height = e->height;
    check(av_frame_get_buffer(s->dst, 32));
    s->out = av_packet_alloc();
}

static int process(Stream *s, AVPacket *packet, int64_t pts, FILE *save) {
    check(avcodec_send_packet(s->dec, packet));
    check(avcodec_receive_frame(s->dec, s->src));
    AVFrame *src = s->src, *dst = s->dst;
    s->scale = sws_getCachedContext(s->scale, src->width, src->height, src->format,
        dst->width, dst->height, dst->format, SWS_BICUBIC, NULL, NULL, NULL);
    if (!s->scale) exit(4);
    check(av_frame_make_writable(dst));
    check(sws_scale_frame(s->scale, dst, src));
    dst->pts = pts;
    check(avcodec_send_frame(s->enc, dst));
    check(avcodec_receive_packet(s->enc, s->out));
    int bytes = s->out->size;
    if (save && fwrite(s->out->data, 1, bytes, save) != (size_t)bytes) exit(5);
    av_packet_unref(s->out);
    av_frame_unref(src);
    return bytes;
}

int main(int argc, char **argv) {
    if (argc < 3) return 2;
    int count = atoi(argv[1]);
    if (count < 1 || count > 8) return 2;
    _setmode(_fileno(stdin), _O_BINARY);
    AVBufferRef *device = NULL;
    AVDictionary *opts = NULL;
    if (!strcmp(argv[2], "d3d11va")) av_dict_set(&opts, "vendor_id", "0x10de", 0);
    if (strcmp(argv[2], "separate"))
        check(av_hwdevice_ctx_create(&device, av_hwdevice_find_type_by_name(argv[2]), NULL, opts, 0));
    av_dict_free(&opts);
    Stream streams[8] = {0};
    for (int i = 0; i < count; ++i) start(&streams[i], device);
    FILE *save = argc > 3 ? fopen(argv[3], "wb") : NULL;
    if (argc > 3 && !save) return 5;
    AVPacket *packet = av_packet_alloc();
    int size;
    int64_t pts = 0;
    while (fread(&size, sizeof(size), 1, stdin)) {
        if (size <= 0 || size > 16777216) return 6;
        check(av_new_packet(packet, size));
        if (fread(packet->data, 1, size, stdin) != (size_t)size) return 7;
        int bytes = 0;
        for (int i = 0; i < count; ++i)
            bytes += process(&streams[i], packet, pts, i ? NULL : save);
        av_packet_unref(packet);
        printf("0,0,0,1,%d,0\n", bytes);
        fflush(stdout);
        ++pts;
    }
    if (save) fclose(save);
    av_packet_free(&packet);
    for (int i = 0; i < count; ++i) {
        Stream *s = &streams[i];
        avcodec_free_context(&s->enc);
        avcodec_free_context(&s->dec);
        av_frame_free(&s->src);
        av_frame_free(&s->dst);
        av_packet_free(&s->out);
        sws_freeContext(s->scale);
    }
    av_buffer_unref(&device);
    return 0;
}
