#include "rbt_media.h"

#include <errno.h>
#include <math.h>
#include <string.h>
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avstring.h>
#include <libavutil/intreadwrite.h>
#include <libavutil/pixdesc.h>
#include <libswresample/swresample.h>
#include <libswscale/swscale.h>

#define IO_BYTES 32768
#define MAX_STREAMS 32
#define DIRECT_PIXELS (4096 * 1024)
#define DIRECT_US (120 * AV_TIME_BASE)
#define PCM_RATE 48000
#define PCM_BYTES 4

typedef struct rbt_media_header Header;
typedef struct {
    AVStream *stream;
    AVCodecContext *codec;
    int64_t next_us;
} Track;

typedef struct {
    Header *header;
    const uint8_t *input;
    uint8_t *output;
    size_t capacity, length, position;
    int (*exchange)(void);
    int streaming, more, cancelled;
    uint32_t flags;

    AVIOContext *io;
    AVFormatContext *format;
    AVPacket *packet;
    AVFrame *frame, *alpha;
    Track video, audio, mask;
    Track *active;
    unsigned flushing;
    int image, have_color;
    int64_t start_us, seek_us;
    struct SwsContext *scale;
    SwrContext *resample;
    AVChannelLayout layout;
    int sample_rate, sample_format;
    Header result;
} Decoder;

static Decoder decoder;

static void clear_audio(Decoder *d)
{
    swr_free(&d->resample);
    av_channel_layout_uninit(&d->layout);
}

static void close_decoder(Decoder *d)
{
    clear_audio(d);
    sws_freeContext(d->scale);
    av_frame_free(&d->alpha);
    av_frame_free(&d->frame);
    av_packet_free(&d->packet);
    avcodec_free_context(&d->mask.codec);
    avcodec_free_context(&d->audio.codec);
    avcodec_free_context(&d->video.codec);
    avformat_close_input(&d->format);
    if (d->io) av_freep(&d->io->buffer);
    avio_context_free(&d->io);
    memset(d, 0, sizeof(*d));
}

/* Do not return temporary EOF/EAGAIN to demuxers: many cannot resume in the
 * middle of an atom or packet. Suspend the outstanding request inside AVIO. */
static int request_input(Decoder *d)
{
    Header *h = d->header;
    uint32_t op = h->op;
    h->output_bytes = h->sample_frames = 0;
    h->status = RBT_NEED_INPUT;
    if (d->exchange() || h->magic != RBT_MEDIA_MAGIC || h->op != op ||
        h->input_bytes > d->capacity || h->input_bytes < d->length ||
        (h->input_bytes == d->length && (h->flags & RBT_MORE_INPUT))) {
        d->cancelled = 1;
        return AVERROR_EXIT;
    }
    d->length = h->input_bytes;
    d->more = h->flags & RBT_MORE_INPUT;
    return 0;
}

static int read_input(void *opaque, uint8_t *dst, int bytes)
{
    Decoder *d = opaque;
    if (d->cancelled || (d->position == d->length && d->more && request_input(d)))
        return AVERROR_EXIT;
    size_t count = FFMIN((size_t)bytes, d->length - d->position);
    if (!count) return AVERROR_EOF;
    memcpy(dst, d->input + d->position, count);
    d->position += count;
    return (int)count;
}

static int64_t seek_input(void *opaque, int64_t offset, int whence)
{
    Decoder *d = opaque;
    int64_t base;
    switch (whence & ~AVSEEK_FORCE) {
    case AVSEEK_SIZE: return d->length;
    case SEEK_SET: base = 0; break;
    case SEEK_CUR: base = d->position; break;
    case SEEK_END: base = d->length; break;
    default: return AVERROR(EINVAL);
    }
    if (offset < -base || offset > (int64_t)d->length - base) return AVERROR(EINVAL);
    d->position = base + offset;
    return d->position;
}

static int deny_open(AVFormatContext *format, AVIOContext **io, const char *url,
                     int flags, AVDictionary **options)
{
    (void)format; (void)io; (void)url; (void)flags; (void)options;
    return AVERROR(EACCES);
}

static int allowed_format(const AVInputFormat *fmt, int image, int direct)
{
    if (fmt == av_find_input_format("mov")) return 1;
    if (image)
        return av_match_name(fmt->name, "png_pipe,jpeg_pipe,webp_pipe,bmp_pipe,gif,gif_pipe,jpegxl_pipe");
    if (fmt == av_find_input_format("matroska") || fmt == av_find_input_format("mpegts"))
        return 1;
    return !direct && av_match_name(fmt->name, "wav,ogg,flac,mp3,aac");
}

static int available(Decoder *d, size_t bytes)
{
    while (d->length < bytes && d->more)
        if (request_input(d)) return 0;
    return d->length >= bytes;
}

static uint64_t ebml_number(const uint8_t **cursor, const uint8_t *end, int id)
{
    const uint8_t *p = *cursor;
    if (p == end || !*p) return UINT64_MAX;
    unsigned marker = 128;
    while (!(*p & marker)) marker >>= 1;
    uint64_t value = id ? *p : *p ^ marker;
    ++p;
    for (; marker < 128; marker <<= 1) {
        if (p == end) return UINT64_MAX;
        value = (value << 8) | *p++;
    }
    *cursor = p;
    return value;
}

/* Matroska's demuxer also accepts non-WebM content. Check the DocType in
 * the bounded EBML header before permitting the browser direct profile. */
static int webm_header(Decoder *d)
{
    const uint8_t *p = d->input + 4;
    uint64_t bytes = ebml_number(&p, d->input + d->length, 0);
    if (bytes > 4096 || !available(d, (p - d->input) + bytes)) return 0;
    const uint8_t *end = p + bytes;
    while (p < end) {
        uint64_t id = ebml_number(&p, end, 1);
        uint64_t length = ebml_number(&p, end, 0);
        if (id == UINT64_MAX || length > (uint64_t)(end - p)) return 0;
        if (id == 0x4282) return length == 4 && !memcmp(p, "webm", 4);
        p += length;
    }
    return 0;
}

/* A short transport stream may not score high enough for automatic probing;
 * a complete live cluster may arrive before the probe's 2048-byte minimum. */
static const AVInputFormat *movie_format(Decoder *d)
{
    if (!available(d, 12)) return NULL;
    const uint8_t *p = d->input;
    if (AV_RB32(p) == 0x1a45dfa3)
        return webm_header(d) ? av_find_input_format("matroska") : NULL;
    if (p[0] == 0x47 && available(d, 377) && p[188] == 0x47 && p[376] == 0x47)
        return av_find_input_format("mpegts");
    if (!memcmp(p + 4, "ftyp", 4) || !memcmp(p + 4, "styp", 4) ||
        !memcmp(p + 4, "moov", 4) || !memcmp(p + 4, "moof", 4))
        return av_find_input_format("mov");
    return NULL;
}

static int allowed_video(const Decoder *d, enum AVCodecID id)
{
    const AVInputFormat *fmt = d->format->iformat;
    if (d->image) {
        if (fmt == av_find_input_format("mov")) {
            const uint8_t *p = d->input;
            return id == AV_CODEC_ID_AV1 && d->length >= 12 && !memcmp(p + 4, "ftyp", 4) &&
                   (!memcmp(p + 8, "avif", 4) || !memcmp(p + 8, "avis", 4) || !memcmp(p + 8, "mif1", 4));
        }
        return id == AV_CODEC_ID_PNG || id == AV_CODEC_ID_MJPEG || id == AV_CODEC_ID_WEBP ||
               id == AV_CODEC_ID_BMP || id == AV_CODEC_ID_GIF || id == AV_CODEC_ID_JPEGXL;
    }
    int web = id == AV_CODEC_ID_VP8 || id == AV_CODEC_ID_VP9 || id == AV_CODEC_ID_AV1;
    int ts = id == AV_CODEC_ID_H264 || id == AV_CODEC_ID_HEVC;
    if (fmt == av_find_input_format("matroska")) return web;
    if (fmt == av_find_input_format("mpegts")) return ts;
    return fmt == av_find_input_format("mov") && (web || ts);
}

static int size_allowed(int w, int h, int direct)
{
    int edge = direct ? 4096 : 16384;
    int pixels = direct ? DIRECT_PIXELS : RBT_MEDIA_OUTPUT_SIZE / 4;
    return w > 0 && h > 0 && w <= edge && h <= edge && w * h <= pixels;
}

static int video_size(Decoder *d, int w, int h)
{
    int direct = d->flags & RBT_DIRECT;
    if (!size_allowed(w, h, direct)) return RBT_LIMIT;
    d->result.source_width = w;
    d->result.source_height = h;
    if (direct && (FFMAX(w, h) > 1920 || w * h > 1920 * 1080)) {
        double scale = 1920.0 / FFMAX(w, h);
        double area = sqrt((1920.0 * 1080) / (w * h));
        if (area < scale) scale = area;
        w = FFMAX(1, (int)(w * scale));
        h = FFMAX(1, (int)(h * scale));
    }
    d->result.width = w;
    d->result.height = h;
    return RBT_OK;
}

static int open_track(Decoder *d, Track *t, AVStream *s)
{
    AVCodecParameters *p = s->codecpar;
    const AVCodec *codec = avcodec_find_decoder(p->codec_id);
    if (p->codec_id == AV_CODEC_ID_VP9) {
        const AVDictionaryEntry *alpha = av_dict_get(s->metadata, "alpha_mode", NULL, 0);
        if (alpha && !strcmp(alpha->value, "1")) codec = avcodec_find_decoder_by_name("libvpx-vp9");
    }
    if (!codec) return RBT_BAD_MEDIA;
    t->stream = s;
    AVCodecContext *c = t->codec = avcodec_alloc_context3(codec);
    if (!c || avcodec_parameters_to_context(c, p) < 0) return RBT_LIMIT;
    c->pkt_timebase = s->time_base;
    c->max_pixels = (d->flags & RBT_DIRECT) ? DIRECT_PIXELS : RBT_MEDIA_OUTPUT_SIZE / 4;
    c->thread_count = 1;
    c->err_recognition = AV_EF_EXPLODE;
    if (avcodec_open2(c, codec, NULL) < 0) return RBT_BAD_MEDIA;
    if (t == &d->video && !d->image) {
        if (video_size(d, c->width, c->height) < 0 ||
            !size_allowed(c->coded_width, c->coded_height, d->flags & RBT_DIRECT)) return RBT_LIMIT;
        AVRational fps = s->avg_frame_rate.num > 0 ? s->avg_frame_rate : s->r_frame_rate;
        if (fps.num > 0 && fps.den > 0) {
            d->result.fps_num = fps.num;
            d->result.fps_den = fps.den;
        }
    }
    return RBT_OK;
}

/* The MOV demuxer exposes AVIF auxiliary images as independent streams, not
 * an alpha plane. Only accept an auxiliary AV1 item declared as alpha. */
static int open_mask(Decoder *d)
{
    AVFormatContext *f = d->format;
    if (f->nb_streams < 2 || d->video.codec->codec_id != AV_CODEC_ID_AV1) return RBT_OK;
    static const char aux[] = "auxC\0\0\0\0urn:mpeg:mpegB:cicp:systems:auxiliary:alpha";
    int declared = 0;
    for (size_t i = 0; i + sizeof(aux) <= d->length; ++i) {
        if (d->input[i] == 'a' && !memcmp(d->input + i, aux, sizeof(aux))) {
            declared = 1;
            break;
        }
    }
    if (!declared) return RBT_OK;
    for (unsigned i = 0; i < f->nb_streams; ++i) {
        AVStream *s = f->streams[i];
        if (s == d->video.stream || s->codecpar->codec_id != AV_CODEC_ID_AV1 ||
            (s->disposition & AV_DISPOSITION_ATTACHED_PIC)) continue;
        const AVDictionaryEntry *title = av_dict_get(s->metadata, "title", NULL, 0);
        if (f->nb_streams == 2 || (title && !strcmp(title->value, "Alpha"))) {
            d->alpha = av_frame_alloc();
            if (!d->alpha) return RBT_LIMIT;
            return open_track(d, &d->mask, s);
        }
    }
    return RBT_BAD_MEDIA;
}

static int open_input(Decoder *d)
{
    av_log_set_level(AV_LOG_QUIET);
    int direct = d->flags & RBT_DIRECT;
    av_max_alloc((direct ? 32u : 128u) * 1024 * 1024);
    uint8_t *buffer = av_malloc(IO_BYTES);
    if (!buffer) return RBT_LIMIT;
    d->io = avio_alloc_context(buffer, IO_BYTES, 0, d, read_input, NULL,
                               d->streaming ? NULL : seek_input);
    if (!d->io) {
        av_free(buffer);
        return RBT_LIMIT;
    }
    const AVInputFormat *fmt = (d->streaming || direct) ? movie_format(d) : NULL;
    if (!fmt && (direct || d->cancelled ||
                 av_probe_input_buffer2(d->io, &fmt, "", NULL, 0, 65536) < 0 ||
                 !allowed_format(fmt, d->image, direct))) return RBT_BAD_MEDIA;
    AVFormatContext *f = d->format = avformat_alloc_context();
    if (!f) return RBT_LIMIT;
    f->pb = d->io;
    f->flags |= AVFMT_FLAG_CUSTOM_IO;
    f->io_open = deny_open;
    f->max_streams = MAX_STREAMS;
    f->max_probe_packets = 256;
    f->probesize = 1024 * 1024;
    f->max_analyze_duration = AV_TIME_BASE;
    f->protocol_whitelist = av_strdup("");
    f->codec_whitelist = av_strdup("av1,libdav1d,libaom-av1,vp8,vp9,h264,hevc,aac,opus,vorbis,mp3,mp3float,flac,pcm_s16le,pcm_f32le");
    if (!f->protocol_whitelist || !f->codec_whitelist) return RBT_LIMIT;
    if (avformat_open_input(&d->format, NULL, fmt, NULL) < 0) return RBT_BAD_MEDIA;
    /* Image dimensions are validated on the decoded frame. Avoid decoding
     * images twice or blocking on a second fragment to probe a live movie. */
    if (!d->image && (!d->streaming || fmt == av_find_input_format("mpegts"))) {
        AVDictionary *opts[MAX_STREAMS] = {0};
        for (unsigned i = 0; i < f->nb_streams; ++i) {
            av_dict_set(&opts[i], "threads", "1", 0);
            av_dict_set_int(&opts[i], "max_pixels", direct ? DIRECT_PIXELS : RBT_MEDIA_OUTPUT_SIZE / 4, 0);
        }
        int status = avformat_find_stream_info(f, opts);
        for (int i = 0; i < MAX_STREAMS; ++i) av_dict_free(&opts[i]);
        if (status < 0) return RBT_BAD_MEDIA;
    }
    d->start_us = f->start_time != AV_NOPTS_VALUE ? f->start_time : 0;
    d->result.duration_us = f->duration >= 0 ? f->duration : -1;
    if (direct && d->result.duration_us > DIRECT_US) return RBT_LIMIT;
    d->result.fps_den = 1;
    int want = d->flags & (RBT_VIDEO | RBT_AUDIO);
    if (!want) want = RBT_VIDEO | RBT_AUDIO;
    if (d->image) want = RBT_VIDEO;
    int v = av_find_best_stream(f, AVMEDIA_TYPE_VIDEO, -1, -1, NULL, 0);
    if ((want & RBT_VIDEO) && v >= 0 && !(f->streams[v]->disposition & AV_DISPOSITION_ATTACHED_PIC)) {
        AVStream *s = f->streams[v];
        if (!allowed_video(d, s->codecpar->codec_id)) return RBT_BAD_MEDIA;
        int ret = open_track(d, &d->video, s);
        if (ret < 0) return ret;
        d->result.tracks |= RBT_VIDEO;
        if (d->image && (ret = open_mask(d)) < 0) return ret;
    }
    if (want & RBT_AUDIO) {
        int a = av_find_best_stream(f, AVMEDIA_TYPE_AUDIO, -1, -1, NULL, 0);
        if (a >= 0) {
            AVStream *s = f->streams[a];
            const AVCodec *codec = avcodec_find_decoder(s->codecpar->codec_id);
            if (!codec || !av_match_name(codec->name, f->codec_whitelist)) return RBT_BAD_MEDIA;
            int ret = open_track(d, &d->audio, s);
            if (ret < 0) return ret;
            d->result.tracks |= RBT_AUDIO;
        }
    }
    if (!d->result.tracks) return RBT_BAD_MEDIA;
    d->packet = av_packet_alloc();
    d->frame = av_frame_alloc();
    return d->packet && d->frame ? RBT_OK : RBT_LIMIT;
}

static int64_t frame_time(Decoder *d, Track *t, AVFrame *frame)
{
    int64_t pts = frame->best_effort_timestamp;
    if (pts == AV_NOPTS_VALUE) return t->next_us;
    pts = av_rescale_q(pts, t->stream->time_base, AV_TIME_BASE_Q);
    return av_sat_sub64(pts, d->start_us);
}

static int finish_pixels(Decoder *d, int has_alpha)
{
    Header *h = &d->result;
    AVFrame *a = d->alpha;
    int depth = 0;
    if (a) {
        if (!a->data[0] || !d->have_color) return RBT_OK;
        const AVPixFmtDescriptor *desc = av_pix_fmt_desc_get(a->format);
        if (a->width != (int)h->width || a->height != (int)h->height ||
            !desc || desc->nb_components != 1) return RBT_BAD_MEDIA;
        depth = desc->comp[0].depth;
        if (depth != 8 && depth != 10 && depth != 12) return RBT_BAD_MEDIA;
    }
    int premultiply = d->flags & RBT_PREMULTIPLY;
    if (a || (has_alpha && premultiply)) {
        uint8_t *p = d->output;
        for (unsigned y = 0; y < h->height; ++y) {
            const uint8_t *row = a ? a->data[0] + (ptrdiff_t)y * a->linesize[0] : NULL;
            for (unsigned x = 0; x < h->width; ++x, p += 4) {
                if (row) p[3] = depth == 8 ? row[x] : AV_RL16(row + 2*x) >> (depth - 8);
                if (premultiply && p[3] < 255) {
                    for (int k = 0; k < 3; ++k) p[k] = (p[k] * p[3] + 127) / 255;
                }
            }
        }
    }
    h->output_bytes = h->width * h->height * 4;
    return RBT_BGRA;
}

static int convert_video(Decoder *d, AVFrame *f)
{
    if (d->active == &d->mask) {
        if (!d->alpha->data[0]) av_frame_move_ref(d->alpha, f);
        return finish_pixels(d, 1);
    }
    Header *h = &d->result;
    int64_t pts = frame_time(d, &d->video, f);
    int64_t interval = h->fps_num ? av_rescale(h->fps_den, AV_TIME_BASE, h->fps_num) : 0;
    d->video.next_us = av_sat_add64(pts, interval);
    if (!d->image && pts < d->seek_us) return RBT_OK;
    if ((d->flags & RBT_DIRECT) && pts >= DIRECT_US) return RBT_LIMIT;
    if (video_size(d, f->width, f->height) < 0) return RBT_LIMIT;
    d->scale = sws_getCachedContext(d->scale, f->width, f->height, f->format,
                                    h->width, h->height, AV_PIX_FMT_BGRA,
                                    SWS_BILINEAR, NULL, NULL, NULL);
    if (!d->scale) return RBT_BAD_MEDIA;
    const AVPixFmtDescriptor *desc = av_pix_fmt_desc_get(f->format);
    if (!(desc->flags & AV_PIX_FMT_FLAG_RGB)) {
        int matrix = f->colorspace == AVCOL_SPC_UNSPECIFIED ? SWS_CS_DEFAULT : f->colorspace;
        const int *coeff = sws_getCoefficients(matrix);
        sws_setColorspaceDetails(d->scale, coeff, f->color_range == AVCOL_RANGE_JPEG,
                                 coeff, 1, 0, 1 << 16, 1 << 16);
    }
    uint8_t *dst[4] = {d->output};
    int stride[4] = {4 * (int)h->width};
    if (sws_scale(d->scale, (const uint8_t **)f->data, f->linesize, 0, f->height,
                  dst, stride) != (int)h->height) return RBT_BAD_MEDIA;
    d->have_color = 1;
    h->pts_us = pts;
    return finish_pixels(d, desc->flags & AV_PIX_FMT_FLAG_ALPHA);
}

static int convert_audio(Decoder *d, AVFrame *f)
{
    int64_t pts = d->audio.next_us;
    if (f) {
        if (f->sample_rate < 4000 || f->sample_rate > 384000 ||
            f->ch_layout.nb_channels < 1 || f->ch_layout.nb_channels > 32 ||
            f->nb_samples < 1 || f->nb_samples > 1024 * 1024) return RBT_LIMIT;
        if (!d->resample || f->sample_rate != d->sample_rate || f->format != d->sample_format ||
            av_channel_layout_compare(&d->layout, &f->ch_layout)) {
            clear_audio(d);
            AVChannelLayout stereo = AV_CHANNEL_LAYOUT_STEREO;
            d->sample_rate = f->sample_rate;
            d->sample_format = f->format;
            if (av_channel_layout_copy(&d->layout, &f->ch_layout) < 0 ||
                swr_alloc_set_opts2(&d->resample, &stereo, AV_SAMPLE_FMT_S16, PCM_RATE,
                                    &d->layout, f->format, f->sample_rate, 0, NULL) < 0 ||
                swr_init(d->resample) < 0) return RBT_BAD_MEDIA;
        }
        if (f->best_effort_timestamp != AV_NOPTS_VALUE)
            pts = av_sat_sub64(frame_time(d, &d->audio, f), swr_get_delay(d->resample, AV_TIME_BASE));
    } else if (!d->resample) return RBT_EOF;
    int samples = f ? f->nb_samples : 0;
    int capacity = swr_get_out_samples(d->resample, samples);
    if (capacity < 0 || capacity > (int)(RBT_MEDIA_OUTPUT_SIZE / PCM_BYTES)) return RBT_LIMIT;
    int n = swr_convert(d->resample, &d->output, capacity,
                        f ? (const uint8_t **)f->extended_data : NULL, samples);
    if (n < 0) return RBT_BAD_MEDIA;
    if (!n) return f ? RBT_OK : RBT_EOF;
    d->audio.next_us = av_sat_add64(pts, av_rescale(n, AV_TIME_BASE, PCM_RATE));
    if (d->audio.next_us <= d->seek_us) return RBT_OK;
    if (pts < d->seek_us) {
        int skip = av_rescale_rnd(d->seek_us - pts, PCM_RATE, AV_TIME_BASE, AV_ROUND_UP);
        if (skip >= n) return RBT_OK;
        n -= skip;
        memmove(d->output, d->output + PCM_BYTES * skip, PCM_BYTES * n);
        pts += av_rescale(skip, AV_TIME_BASE, PCM_RATE);
    }
    if ((d->flags & RBT_DIRECT) && pts >= DIRECT_US) return RBT_LIMIT;
    d->result.pts_us = pts;
    d->result.sample_frames = n;
    d->result.output_bytes = n * PCM_BYTES;
    return RBT_PCM;
}

/* Drain each accepted packet before sending another. One caller credit releases
 * at most one decoded frame. At EOF flush both codecs, then the resampler. */
static int next_result(Decoder *d)
{
    Track *tracks[] = {&d->video, &d->audio, &d->mask};
    for (unsigned budget = 0; budget < 1000000; ++budget) {
        if (d->cancelled) return RBT_BAD_REQUEST;
        if (d->active) {
            int ret = avcodec_receive_frame(d->active->codec, d->frame);
            if (ret == 0) {
                ret = d->active == &d->audio ? convert_audio(d, d->frame) : convert_video(d, d->frame);
                av_frame_unref(d->frame);
                if (ret != RBT_OK) return ret;
                continue;
            }
            if (ret != AVERROR(EAGAIN) && ret != AVERROR_EOF) return RBT_BAD_MEDIA;
            d->active = NULL;
        }
        if (!d->flushing) {
            int ret = av_read_frame(d->format, d->packet);
            if (ret == 0) {
                for (unsigned i = 0; i < FF_ARRAY_ELEMS(tracks); ++i) {
                    Track *t = tracks[i];
                    if (t->stream && t->stream->index == d->packet->stream_index) {
                        d->active = t;
                        ret = avcodec_send_packet(t->codec, d->packet);
                        break;
                    }
                }
                av_packet_unref(d->packet);
                if (ret < 0) return RBT_BAD_MEDIA;
                continue;
            }
            if (ret != AVERROR_EOF) return RBT_BAD_MEDIA;
            d->flushing = 1;
        }
        if (d->flushing > FF_ARRAY_ELEMS(tracks)) {
            if (d->image) return RBT_BAD_MEDIA;
            int ret = convert_audio(d, NULL);
            if (ret != RBT_OK) return ret;
            continue;
        }
        Track *t = tracks[d->flushing++ - 1];
        if (t->codec) {
            if (avcodec_send_packet(t->codec, NULL) < 0) return RBT_BAD_MEDIA;
            d->active = t;
        }
    }
    return RBT_LIMIT;
}

static int seek_to(Decoder *d, int64_t us)
{
    if (us < 0 || d->streaming || ((d->flags & RBT_DIRECT) && us > DIRECT_US)) return RBT_SEEK_FAILED;
    int64_t target = av_sat_add64(d->start_us, us);
    if (av_seek_frame(d->format, -1, target, AVSEEK_FLAG_BACKWARD) < 0) return RBT_SEEK_FAILED;
    if (d->video.codec) avcodec_flush_buffers(d->video.codec);
    if (d->audio.codec) avcodec_flush_buffers(d->audio.codec);
    clear_audio(d);
    d->active = NULL;
    d->flushing = 0;
    d->video.next_us = d->audio.next_us = d->seek_us = us;
    return RBT_OK;
}

static int dispatch(Decoder *d, Header *h, size_t size, int (*exchange)(void))
{
    if (h->magic != RBT_MEDIA_MAGIC || size < RBT_MEDIA_INPUT_OFFSET ||
        size - RBT_MEDIA_INPUT_OFFSET > RBT_MEDIA_INPUT_MAX) return RBT_BAD_REQUEST;
    if (h->op == RBT_RESET) {
        close_decoder(d);
        return RBT_OK;
    }
    size_t capacity = size - RBT_MEDIA_INPUT_OFFSET;
    /* A demuxer seek to zero can land on the first video keyframe, losing
     * audio priming packets that precede it. Rewind from the actual header. */
    int rewind = h->op == RBT_SEEK && !h->seek_us && d->format && !d->streaming &&
                 d->header == h && d->capacity == capacity;
    if (h->op == RBT_OPEN || h->op == RBT_IMAGE || rewind) {
        size_t length = rewind ? d->length : h->input_bytes;
        uint32_t flags = rewind ? d->flags : h->flags;
        close_decoder(d);
        d->header = h;
        d->output = (uint8_t *)h + RBT_MEDIA_OUTPUT_OFFSET;
        d->input = (uint8_t *)h + RBT_MEDIA_INPUT_OFFSET;
        d->capacity = capacity;
        d->length = length;
        d->flags = flags;
        d->image = h->op == RBT_IMAGE;
        d->streaming = d->more = flags & RBT_MORE_INPUT;
        d->exchange = exchange;
        if (!d->length || d->length > capacity || (d->streaming && (!exchange || d->image)))
            return RBT_BAD_REQUEST;
        int ret = open_input(d);
        if (ret < 0 || !d->image) return ret;
        return next_result(d);
    }
    if (!d->format || h != d->header || capacity != d->capacity) return RBT_BAD_STATE;
    if (h->op == RBT_SEEK) return seek_to(d, h->seek_us);
    if (h->op != RBT_NEXT) return RBT_BAD_REQUEST;
    if (d->more) {
        if (h->input_bytes < d->length || h->input_bytes > capacity || !exchange) return RBT_BAD_REQUEST;
        d->length = h->input_bytes;
        d->more = h->flags & RBT_MORE_INPUT;
        d->exchange = exchange;
    }
    return next_result(d);
}

void rbt_media_step_stream(void *mapping, size_t size, int (*exchange)(void))
{
    if (!mapping || size < sizeof(Header)) return;
    Header *h = mapping;
    Decoder *d = &decoder;
    d->result.output_bytes = d->result.sample_frames = 0;
    d->result.pts_us = 0;
    int status = dispatch(d, h, size, exchange);
    if (d->cancelled) status = h->op == RBT_RESET ? RBT_OK : RBT_BAD_REQUEST;
    if (status < 0 || d->cancelled) close_decoder(d);
    d->result.status = status;
    size_t start = offsetof(Header, status);
    memcpy((uint8_t *)h + start, (uint8_t *)&d->result + start, sizeof(Header) - start);
    if (d->image) close_decoder(d);
}

void rbt_media_step(void *mapping, size_t size)
{
    rbt_media_step_stream(mapping, size, NULL);
}
