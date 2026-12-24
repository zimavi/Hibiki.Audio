#define HBK_VD_BUILDING
#include "hibiki_video.h"
#include "hbk_system.h"

#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libavutil/hwcontext.h>
#include <libavutil/pixfmt.h>
#include <libswscale/swscale.h>

#include <stdlib.h>
#include <string.h>

#define HBK_MAX_BAD_PACKETS 50
#define HBK_IO_BUFFER 32768
#define HBK_MICROSECONDS ((AVRational){ 1, 1000000 })

/* With HBK_VD_EXTERNAL this is the wrapper for an FFmpeg of the user's (6.1 to 9), which shows H.264 and HEVC and
   nothing else: what Hibiki's own build decodes stays with that build. */
#if defined(HBK_VD_EXTERNAL)
#  if LIBSWSCALE_VERSION_MAJOR < 9
typedef struct SwsContext SwsContext; /* FFmpeg 6.1 and 7 have the struct only */
#    define HBK_OLD_SCALER /* and no scaler that configures itself from the frames */
#  endif
#endif

/* The hardware decoding this build can have, tried in this order. Each is the system's own, or with a user's FFmpeg on
   Linux whatever that FFmpeg and the machine's drivers have, so that nothing is needed to load this. */
typedef struct {
    enum AVHWDeviceType type;
    enum AVPixelFormat format; /* what its pictures come out as */
} hbk_hw;

static const hbk_hw hbk_hardware[] = {
#if defined(_WIN32)
    { AV_HWDEVICE_TYPE_D3D11VA, AV_PIX_FMT_D3D11 },
#elif defined(__APPLE__)
    { AV_HWDEVICE_TYPE_VIDEOTOOLBOX, AV_PIX_FMT_VIDEOTOOLBOX },
#elif defined(HBK_VD_EXTERNAL)
    { AV_HWDEVICE_TYPE_VAAPI, AV_PIX_FMT_VAAPI }, /* Intel and AMD */
    { AV_HWDEVICE_TYPE_CUDA, AV_PIX_FMT_CUDA },   /* NVIDIA's NVDEC */
#endif
    { AV_HWDEVICE_TYPE_NONE, AV_PIX_FMT_NONE } /* the end; Hibiki's own build has nothing before it on Linux */
};

/* The wrapper's own constant, written out so that the header needs no FFmpeg include. */
_Static_assert(HBK_VD_NO_VIDEO == AVERROR_STREAM_NOT_FOUND, "HBK_VD_NO_VIDEO is AVERROR_STREAM_NOT_FOUND");
_Static_assert(HBK_VD_NO_DECODER == AVERROR_DECODER_NOT_FOUND, "HBK_VD_NO_DECODER is AVERROR_DECODER_NOT_FOUND");

struct hbk_vd_decoder {
    AVFormatContext* format;
    AVCodecContext* codec;  /* NULL when the system's decoder is used */
    hbk_system* system;
    AVIOContext* io;        /* ours, over a stream; NULL for a file */
    int stream;
    char* url;              /* NULL for a stream */
    hbk_vd_stream source;
    const int32_t* cancel;  /* only while opening */
    AVPacket* packet;
    AVFrame* frame;         /* the picture just decoded */
    AVFrame* held;          /* while seeking: the last picture that starts at or before the target */
    AVFrame* ahead;         /* while seeking: the first one after it, which the next read takes */
    AVFrame* target_frame;  /* the caller's memory, described afresh for every conversion */
    AVFrame* readback;      /* a hardware picture copied to ordinary memory */
    int hardware_seen;      /* a picture came out of the hardware */
    enum AVPixelFormat hardware_format; /* of the pictures to copy back, or AV_PIX_FMT_NONE */
    SwsContext* scaler;
    hbk_vd_info info;
    int64_t origin;         /* the container's start time, in microseconds */
    int64_t next_time;      /* for a picture with no time stamp: after the one before it */
    int draining;           /* the decoder has been told there is no more input */
    int bad_packets;        /* in a row */
    int error;              /* sticky until a seek */
    int seeking;            /* the pictures before target are still to be passed over */
    int64_t target;
};

int32_t hbk_vd_abi_version(void)
{
    return HBK_VD_ABI_VERSION;
}

const char* hbk_vd_ffmpeg_version(void)
{
    return av_version_info();
}

void hbk_vd_error_string(int32_t result, char* buffer, int32_t capacity)
{
    if (buffer != NULL && capacity > 0) {
        av_strerror(result, buffer, (size_t)capacity);
    }
}

/* ---- opening ---- */

static void hbk_close_input(hbk_vd_decoder* d)
{
    avcodec_free_context(&d->codec);
    hbk_system_close(&d->system);
    avformat_close_input(&d->format);
    if (d->io != NULL) {
        av_freep(&d->io->buffer); /* not necessarily the one it was made with */
        avio_context_free(&d->io);
    }
}

/* Set by another thread. FFmpeg asks this before each read of a file; a stream's reader asks for itself. */
static int hbk_cancelled(void* opaque)
{
    const hbk_vd_decoder* d = opaque;
    return d->cancel != NULL && *(const volatile int32_t*)d->cancel != 0;
}

static int hbk_io_read(void* opaque, uint8_t* buffer, int size)
{
    const hbk_vd_stream* source = &((hbk_vd_decoder*)opaque)->source;
    int32_t read;

    if (hbk_cancelled(opaque)) {
        return AVERROR_EXIT;
    }
    read = source->read(source->opaque, buffer, size);
    if (read == 0) {
        return AVERROR_EOF;
    }
    return read > 0 && read <= size ? read : AVERROR(EIO);
}

static int64_t hbk_io_seek(void* opaque, int64_t offset, int whence)
{
    const hbk_vd_stream* source = &((hbk_vd_decoder*)opaque)->source;

    whence &= ~AVSEEK_FORCE;
    if (source->seek == NULL) {
        /* Only to say the size is unknown. */
        return whence == AVSEEK_SIZE ? 0 : AVERROR(ENOSYS);
    }
    if (whence == AVSEEK_SIZE || whence == SEEK_END) {
        if (source->length < 0) {
            return AVERROR(ENOSYS);
        }
        if (whence == AVSEEK_SIZE) {
            return source->length;
        }
        offset += source->length;
    } else if (whence != SEEK_SET) {
        return AVERROR(EINVAL); /* avio_seek turns SEEK_CUR into SEEK_SET itself */
    }
    if (offset < 0) {
        return AVERROR(EINVAL);
    }
    return source->seek(source->opaque, offset) < 0 ? AVERROR(EIO) : offset;
}

/* Gives the input its own reader over the stream, at the stream's start if it can go there. */
static int hbk_open_stream_io(hbk_vd_decoder* d)
{
    const hbk_vd_stream* source = &d->source;
    uint8_t* buffer;

    if (source->seek != NULL && source->seek(source->opaque, 0) < 0) {
        return AVERROR(EIO);
    }
    buffer = av_malloc(HBK_IO_BUFFER);
    if (buffer == NULL) {
        return AVERROR(ENOMEM);
    }
    d->io = avio_alloc_context(buffer, HBK_IO_BUFFER, 0, d, hbk_io_read, NULL, hbk_io_seek);
    if (d->io == NULL) {
        av_free(buffer);
        return AVERROR(ENOMEM);
    }
    if (source->seek == NULL) {
        d->io->seekable = 0;
    }
    d->format->pb = d->io;
    return 0;
}

/* The stream to show: not a cover picture (a tag's attached picture is a video stream to FFmpeg), one this build can
   decode (the system's decoders too, if they are wanted), the largest if there are several. Returns its index,
   HBK_VD_NO_DECODER when there is a video that nothing here decodes, or else HBK_VD_NO_VIDEO. */
#ifdef HBK_VD_EXTERNAL
static int hbk_is_external_codec(enum AVCodecID id)
{
    return id == AV_CODEC_ID_H264 || id == AV_CODEC_ID_HEVC;
}

/* A user's FFmpeg has network protocols and playlists, and a video can come from anywhere: it opens the containers
   Hibiki's own build does, from a file or the caller's stream, and no decoder but the two it is here for. */
static int hbk_restrict(AVDictionary** options)
{
    int result = av_dict_set(options, "format_whitelist", "matroska,mov,ogg", 0);
    if (result >= 0) {
        result = av_dict_set(options, "protocol_whitelist", "file", 0);
    }
    if (result >= 0) {
        result = av_dict_set(options, "codec_whitelist", "h264,hevc", 0);
    }
    return result;
}
#endif

static int hbk_choose_stream(const AVFormatContext* format, int system_codecs)
{
    int best = HBK_VD_NO_VIDEO;
    int64_t best_area = 0;
    int undecodable = 0;

    for (unsigned i = 0; i < format->nb_streams; i++) {
        const AVStream* stream = format->streams[i];
        const AVCodecParameters* parameters = stream->codecpar;
        int64_t area;

#ifdef HBK_VD_EXTERNAL
        if (!hbk_is_external_codec(parameters->codec_id)) {
            continue;
        }
#endif
        if (parameters->codec_type != AVMEDIA_TYPE_VIDEO || (stream->disposition & AV_DISPOSITION_ATTACHED_PIC) != 0 ||
            parameters->width <= 0 || parameters->height <= 0) {
            continue;
        }
        if (avcodec_find_decoder(parameters->codec_id) == NULL &&
            !(system_codecs && hbk_system_has(parameters->codec_id))) {
            undecodable = 1;
            continue;
        }
        area = (int64_t)parameters->width * parameters->height;
        if (area > best_area) {
            best = (int)i;
            best_area = area;
        }
    }
    return best == HBK_VD_NO_VIDEO && undecodable ? HBK_VD_NO_DECODER : best;
}

/* The size of the pictures: the video's own, or reduced to fit the box. */
static void hbk_fit(hbk_vd_info* info, int32_t max_width, int32_t max_height)
{
    info->width = info->source_width;
    info->height = info->source_height;
    if (max_width > 0 && max_height > 0 && (info->width > max_width || info->height > max_height)) {
        /* The smaller of the two ratios, so that both sides fit. */
        if ((int64_t)max_width * info->height <= (int64_t)max_height * info->width) {
            info->height = (int32_t)av_rescale(info->height, max_width, info->width);
            info->width = max_width;
        } else {
            info->width = (int32_t)av_rescale(info->width, max_height, info->height);
            info->height = max_height;
        }
        if (info->width < 1) info->width = 1;
        if (info->height < 1) info->height = 1;
    }
}

static void hbk_fill_info(hbk_vd_decoder* d, int32_t max_width, int32_t max_height)
{
    const AVStream* stream = d->format->streams[d->stream];
    const AVCodecParameters* parameters = stream->codecpar;
    const AVRational frame_rate = stream->avg_frame_rate.num > 0 ? stream->avg_frame_rate : stream->r_frame_rate;
    hbk_vd_info* info = &d->info;

    strncpy(info->codec, avcodec_get_name(parameters->codec_id), HBK_VD_CODEC_CAPACITY - 1);
    info->source_width = parameters->width;
    info->source_height = parameters->height;
    hbk_fit(info, max_width, max_height);

    info->pixel_aspect_num = 1;
    info->pixel_aspect_den = 1;
    if (parameters->sample_aspect_ratio.num > 0 && parameters->sample_aspect_ratio.den > 0) {
        info->pixel_aspect_num = parameters->sample_aspect_ratio.num;
        info->pixel_aspect_den = parameters->sample_aspect_ratio.den;
    } else if (stream->sample_aspect_ratio.num > 0 && stream->sample_aspect_ratio.den > 0) {
        info->pixel_aspect_num = stream->sample_aspect_ratio.num;
        info->pixel_aspect_den = stream->sample_aspect_ratio.den;
    }

    if (frame_rate.num > 0 && frame_rate.den > 0) {
        info->frame_rate_num = frame_rate.num;
        info->frame_rate_den = frame_rate.den;
    }
    info->bit_rate = d->format->bit_rate > 0 ? d->format->bit_rate : parameters->bit_rate;
    info->can_seek = d->format->pb != NULL && (d->format->pb->seekable & AVIO_SEEKABLE_NORMAL) != 0;

    if (d->format->duration != AV_NOPTS_VALUE && d->format->duration > 0) {
        info->duration = d->format->duration;
    } else if (stream->duration != AV_NOPTS_VALUE && stream->duration > 0) {
        info->duration = av_rescale_q(stream->duration, stream->time_base, HBK_MICROSECONDS);
    } else {
        info->duration = -1;
    }
}

/* Opens the decoder the processor runs. */
static int hbk_open_software(hbk_vd_decoder* d)
{
    const AVStream* stream = d->format->streams[d->stream];
    const AVCodec* codec = avcodec_find_decoder(stream->codecpar->codec_id);
    int result;

    d->codec = avcodec_alloc_context3(codec);
    if (d->codec == NULL) {
        return AVERROR(ENOMEM);
    }
    result = avcodec_parameters_to_context(d->codec, stream->codecpar);
    if (result < 0) {
        return result;
    }
    d->codec->pkt_timebase = stream->time_base;
    d->codec->thread_count = 0; /* as many as FFmpeg finds worth using */
    return avcodec_open2(d->codec, codec, NULL);
}

static int hbk_seek_to(hbk_vd_decoder* decoder, int64_t time);
static int hbk_decode(hbk_vd_decoder* d);
static int hbk_io_error(const hbk_vd_decoder* d);

/* One go at the system's decoder. Only the first picture shows that it takes the video, which is asked of a source that
   can go back to its start afterwards. */
static int hbk_start_system(hbk_vd_decoder* d, int hardware)
{
    const AVStream* stream = d->format->streams[d->stream];
    int result;

    if (hbk_system_open(stream->codecpar, stream->time_base, hardware, &d->system) < 0) {
        return HBK_VD_NO_DECODER;
    }
    if (!d->info.can_seek) {
        return 0;
    }
    result = hbk_decode(d);
    av_frame_unref(d->frame);
    if (result < 0) {
        return hbk_io_error(d) < 0 ? hbk_io_error(d) : HBK_VD_NO_DECODER;
    }
    d->info.hardware = hbk_system_hardware(d->system);
    return hbk_seek_to(d, 0);
}

/* Opens the system's decoder, for a codec there is no other for: with the graphics hardware if asked for, and without it
   if that does not get as far as a picture. */
static int hbk_open_system(hbk_vd_decoder* d, int hardware)
{
    int result;

    /* As for FFmpeg's decoders, the way back from a failed try is a seek. */
    if (hardware && d->info.can_seek) {
        result = hbk_start_system(d, 1);
        if (result != HBK_VD_NO_DECODER) {
            return result;
        }
        hbk_system_close(&d->system);
        result = hbk_seek_to(d, 0);
        if (result < 0) {
            return result;
        }
    }
    return hbk_start_system(d, 0);
}

/* Offers the hardware's kind of picture and nothing else: a decoder that then has no other is for the processor to open. */
static enum AVPixelFormat hbk_get_format(AVCodecContext* codec, const enum AVPixelFormat* formats)
{
    const hbk_vd_decoder* d = codec->opaque;

    for (const enum AVPixelFormat* format = formats; *format != AV_PIX_FMT_NONE; format++) {
        if (*format == d->hardware_format) {
            return *format;
        }
    }
    return AV_PIX_FMT_NONE;
}

/* One kind of hardware: 0, 1 or a negative error, as hbk_try_hardware. */
static int hbk_try_device(hbk_vd_decoder* d, const AVCodec* codec, const hbk_hw* hardware)
{
    const AVStream* stream = d->format->streams[d->stream];
    AVBufferRef* device = NULL;
    int result;

    for (int i = 0;; i++) {
        const AVCodecHWConfig* config = avcodec_get_hw_config(codec, i);
        if (config == NULL) {
            return 1;
        }
        if (config->device_type == hardware->type && (config->methods & AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) != 0) {
            break;
        }
    }
    if (av_hwdevice_ctx_create(&device, hardware->type, NULL, NULL, 0) < 0) {
        return 1;
    }

    d->codec = avcodec_alloc_context3(codec);
    if (d->codec == NULL) {
        av_buffer_unref(&device);
        return 1;
    }
    result = avcodec_parameters_to_context(d->codec, stream->codecpar);
    if (result >= 0) {
        d->codec->pkt_timebase = stream->time_base;
        d->codec->thread_count = 1; /* the hardware does the work, and frame threads are not safe with it */
        d->codec->opaque = d;
        d->codec->get_format = hbk_get_format;
        d->hardware_format = hardware->format;
        d->codec->hw_device_ctx = device; /* the context owns it now */
        device = NULL;
        result = avcodec_open2(d->codec, codec, NULL);
    }
    av_buffer_unref(&device);
    if (result < 0) {
        avcodec_free_context(&d->codec);
        return 1;
    }

    /* Only the first picture shows that it works: a GPU may not know a profile, or a size, until it is given one. */
    d->hardware_seen = 0;
    result = hbk_decode(d);
    av_frame_unref(d->frame);
    if (result >= 0 && d->hardware_seen) {
        result = hbk_seek_to(d, 0);
        if (result < 0) {
            return result;
        }
        d->info.hardware = 1;
        return 0;
    }
    avcodec_free_context(&d->codec);
    d->hardware_format = AV_PIX_FMT_NONE;
    result = hbk_seek_to(d, 0);
    return result < 0 ? result : 1;
}

/* Tries to open the decoder the graphics hardware runs. Returns 0 when it does, with the source back at its start;
   1 when it does not (this build has none for the codec, no device, or the first picture would not come out of it),
   with nothing left of the attempt; or a negative error when the source cannot be taken back to the start. */
static int hbk_try_hardware(hbk_vd_decoder* d)
{
    const enum AVCodecID id = d->format->streams[d->stream]->codecpar->codec_id;
    /* For AV1, FFmpeg's own, which only the hardware can run; dav1d is the processor's. */
    const AVCodec* codec = id == AV_CODEC_ID_AV1 ? avcodec_find_decoder_by_name("av1") : avcodec_find_decoder(id);
    int result = 1;

    if (codec != NULL) {
        for (const hbk_hw* hardware = hbk_hardware; hardware->type != AV_HWDEVICE_TYPE_NONE && result == 1; hardware++) {
            result = hbk_try_device(d, codec, hardware);
        }
    }
    return result;
}

/* On failure the decoder holds whatever got made, for hbk_vd_close. */
static int hbk_open_input(hbk_vd_decoder* d, int32_t max_width, int32_t max_height, int32_t flags)
{
    const char* url = d->url;
    int result;

    d->format = avformat_alloc_context();
    if (d->format == NULL) {
        return AVERROR(ENOMEM);
    }
    d->format->interrupt_callback.callback = hbk_cancelled;
    d->format->interrupt_callback.opaque = d;
    if (url == NULL) {
        result = hbk_open_stream_io(d);
        if (result < 0) {
            return result;
        }
        url = "";
    }
#ifdef HBK_VD_EXTERNAL
    {
        AVDictionary* options = NULL;
        result = hbk_restrict(&options);
        if (result >= 0) {
            result = avformat_open_input(&d->format, url, NULL, &options);
        }
        av_dict_free(&options);
    }
#else
    result = avformat_open_input(&d->format, url, NULL, NULL);
#endif
    if (result < 0) {
        return result;
    }
    result = avformat_find_stream_info(d->format, NULL);
    if (result < 0) {
        return result;
    }
    result = hbk_choose_stream(d->format, (flags & HBK_VD_SYSTEM_CODECS) != 0);
    if (result < 0) {
        return result;
    }
    d->stream = result;
    for (unsigned i = 0; i < d->format->nb_streams; i++) {
        if ((int)i != d->stream) {
            d->format->streams[i]->discard = AVDISCARD_ALL; /* the sound, cover pictures and the like */
        }
    }

    d->origin = d->format->start_time != AV_NOPTS_VALUE ? d->format->start_time : 0;
    hbk_fill_info(d, max_width, max_height);

    if (avcodec_find_decoder(d->format->streams[d->stream]->codecpar->codec_id) == NULL) {
        return hbk_open_system(d, (flags & HBK_VD_HARDWARE) != 0); /* it was chosen, so the system's decoders are wanted and have one */
    }

    /* The hardware's way back to the start is a seek, which a stream that cannot seek has not got. */
    if ((flags & HBK_VD_HARDWARE) != 0 && d->info.can_seek) {
        result = hbk_try_hardware(d);
        if (result < 0) {
            return result;
        }
    }
    return d->codec != NULL ? 0 : hbk_open_software(d);
}

static int hbk_new(hbk_vd_decoder** out)
{
    hbk_vd_decoder* d;

    av_log_set_level(AV_LOG_QUIET); /* a library has no business writing to the host's stderr */

    d = calloc(1, sizeof(*d));
    if (d == NULL) {
        return AVERROR(ENOMEM);
    }
    d->hardware_format = AV_PIX_FMT_NONE; /* 0 is a format of its own */
    d->packet = av_packet_alloc();
    d->frame = av_frame_alloc();
    d->held = av_frame_alloc();
    d->ahead = av_frame_alloc();
    d->target_frame = av_frame_alloc();
    d->readback = av_frame_alloc();
    if (d->packet == NULL || d->frame == NULL || d->held == NULL || d->ahead == NULL || d->target_frame == NULL ||
        d->readback == NULL) {
        hbk_vd_close(d);
        return AVERROR(ENOMEM);
    }
#ifndef HBK_OLD_SCALER
    d->scaler = sws_alloc_context();
    if (d->scaler == NULL) {
        hbk_vd_close(d);
        return AVERROR(ENOMEM);
    }
    /* No SWS_ACCURATE_RND and the like: this is for the screen, thirty times a second. The frames carry their own
       colour space and range, which the scaler reads from them. */
#if LIBSWSCALE_VERSION_MAJOR < 10
    d->scaler->flags = SWS_BILINEAR; /* FFmpeg 8 */
#else
    d->scaler->scaler = SWS_SCALE_BILINEAR;
#endif
    d->scaler->threads = 0;
#endif
    *out = d;
    return 0;
}

/* Opens what the new decoder was given. On failure the decoder is gone. */
static int hbk_start(hbk_vd_decoder* d, int32_t max_width, int32_t max_height, int32_t flags, hbk_vd_decoder** out)
{
    const int result = hbk_open_input(d, max_width, max_height, flags);
    if (result < 0) {
        hbk_vd_close(d);
        return result;
    }
    d->cancel = NULL; /* the caller's flag lasts no longer than the call */
    *out = d;
    return 0;
}

int32_t hbk_vd_decoder_for(const char* codec)
{
    const AVCodecDescriptor* descriptor = codec != NULL ? avcodec_descriptor_get_by_name(codec) : NULL;

    if (descriptor == NULL) {
        return HBK_VD_DECODER_NONE;
    }
#ifdef HBK_VD_EXTERNAL
    return hbk_is_external_codec(descriptor->id) && avcodec_find_decoder(descriptor->id) != NULL
        ? HBK_VD_DECODER_SYSTEM
        : HBK_VD_DECODER_NONE;
#endif
    if (avcodec_find_decoder(descriptor->id) != NULL) {
        return HBK_VD_DECODER_BUNDLED;
    }
    return hbk_system_has(descriptor->id) ? HBK_VD_DECODER_SYSTEM : HBK_VD_DECODER_NONE;
}

int32_t hbk_vd_open_file(const char* path, int32_t max_width, int32_t max_height, int32_t flags,
                         const int32_t* cancel, hbk_vd_decoder** out)
{
    hbk_vd_decoder* d;
    size_t length;
    int result;

    if (out == NULL) {
        return AVERROR(EINVAL);
    }
    *out = NULL;
    if (path == NULL || max_width < 0 || max_height < 0) {
        return AVERROR(EINVAL);
    }
    result = hbk_new(&d);
    if (result < 0) {
        return result;
    }

    /* "file:" so that a name with a colon in it is not taken for a protocol. */
    length = strlen(path);
    d->url = malloc(length + 6);
    if (d->url == NULL) {
        hbk_vd_close(d);
        return AVERROR(ENOMEM);
    }
    memcpy(d->url, "file:", 5);
    memcpy(d->url + 5, path, length + 1);
    d->cancel = cancel;
    return hbk_start(d, max_width, max_height, flags, out);
}

int32_t hbk_vd_open_stream(const hbk_vd_stream* stream, int32_t max_width, int32_t max_height, int32_t flags,
                           const int32_t* cancel, hbk_vd_decoder** out)
{
    hbk_vd_decoder* d;
    int result;

    if (out == NULL) {
        return AVERROR(EINVAL);
    }
    *out = NULL;
    if (stream == NULL || stream->read == NULL || max_width < 0 || max_height < 0) {
        return AVERROR(EINVAL);
    }
    result = hbk_new(&d);
    if (result < 0) {
        return result;
    }
    d->source = *stream;
    d->cancel = cancel;
    return hbk_start(d, max_width, max_height, flags, out);
}

void hbk_vd_get_info(const hbk_vd_decoder* decoder, hbk_vd_info* info)
{
    *info = decoder->info;
}

void hbk_vd_close(hbk_vd_decoder* decoder)
{
    if (decoder == NULL) {
        return;
    }
#ifdef HBK_OLD_SCALER
    sws_freeContext(decoder->scaler);
#else
    sws_free_context(&decoder->scaler);
#endif
    av_frame_free(&decoder->readback);
    av_frame_free(&decoder->target_frame);
    av_frame_free(&decoder->ahead);
    av_frame_free(&decoder->held);
    av_frame_free(&decoder->frame);
    av_packet_free(&decoder->packet);
    hbk_close_input(decoder);
    free(decoder->url);
    free(decoder);
}

/* ---- decoding ---- */

/* FFmpeg tends to report a failed read as the end. This is that failure, or 0. */
static int hbk_io_error(const hbk_vd_decoder* d)
{
    const AVIOContext* io = d->format->pb;
    return io != NULL && io->error < 0 && io->error != AVERROR_EOF ? io->error : 0;
}

/* Gives the picture in d->frame the time it is first shown and how long it stays, in microseconds, in pts and duration. */
static void hbk_stamp(hbk_vd_decoder* d)
{
    AVFrame* frame = d->frame;
    const AVStream* stream = d->format->streams[d->stream];
    const AVRational time_base = frame->time_base.num > 0 ? frame->time_base : stream->time_base;
    int64_t duration = 0;

    if (frame->duration > 0) {
        duration = av_rescale_q(frame->duration, time_base, HBK_MICROSECONDS);
    } else if (d->info.frame_rate_num > 0) {
        duration = av_rescale(1000000, d->info.frame_rate_den, d->info.frame_rate_num);
    }
    if (frame->best_effort_timestamp != AV_NOPTS_VALUE) {
        frame->pts = av_rescale_q(frame->best_effort_timestamp, stream->time_base, HBK_MICROSECONDS) - d->origin;
    } else {
        frame->pts = d->next_time;
    }
    frame->duration = duration;
    frame->time_base = HBK_MICROSECONDS;
    d->next_time = frame->pts + duration;
}

/* A picture the graphics hardware made becomes one in ordinary memory, at once: the hardware has only a few surfaces,
   and the seek holds some pictures. */
static int hbk_download(hbk_vd_decoder* d)
{
    AVFrame* copy = d->readback;
    int result;

    av_frame_unref(copy);
    result = av_hwframe_transfer_data(copy, d->frame, 0);
    if (result >= 0) {
        result = av_frame_copy_props(copy, d->frame);
    }
    if (result < 0) {
        return result;
    }
    /* The surface can be larger than the picture, as the coded size is. */
    copy->width = d->frame->width;
    copy->height = d->frame->height;
    av_frame_unref(d->frame);
    av_frame_move_ref(d->frame, copy);
    d->hardware_seen = 1;
    return 0;
}

/* The decoder in use, FFmpeg's or the system's. */
static int hbk_receive(hbk_vd_decoder* d)
{
    return d->system != NULL ? hbk_system_receive(d->system, d->frame) : avcodec_receive_frame(d->codec, d->frame);
}

static int hbk_send(hbk_vd_decoder* d, AVPacket* packet)
{
    return d->system != NULL ? hbk_system_send(d->system, packet) : avcodec_send_packet(d->codec, packet);
}

/* Decodes the next picture into d->frame. Returns 0, AVERROR_EOF at the end, or an error. */
static int hbk_decode(hbk_vd_decoder* d)
{
    int result;

    for (;;) {
        result = hbk_receive(d);
        if (result >= 0 && d->frame->format == d->hardware_format) {
            result = hbk_download(d);
            if (result < 0) {
                av_frame_unref(d->frame);
            }
        }
        if (result >= 0) {
            d->bad_packets = 0;
            hbk_stamp(d);
            return 0;
        }
        if (result == AVERROR_EOF) {
            return AVERROR_EOF;
        }
        if (result != AVERROR(EAGAIN)) {
            if (++d->bad_packets >= HBK_MAX_BAD_PACKETS) {
                return result;
            }
            continue;
        }

        /* The decoder wants input. */
        if (d->draining) {
            return AVERROR_BUG;
        }
        result = av_read_frame(d->format, d->packet);
        if (result == AVERROR_EOF) {
            if (hbk_io_error(d) < 0) {
                return hbk_io_error(d);
            }
            d->draining = 1;
            result = hbk_send(d, NULL);
            if (result < 0 && result != AVERROR_EOF) {
                return result;
            }
            continue;
        }
        if (result < 0) {
            if (result != AVERROR_INVALIDDATA || ++d->bad_packets >= HBK_MAX_BAD_PACKETS) {
                return result;
            }
            continue;
        }

        if (d->packet->stream_index == d->stream) {
            result = hbk_send(d, d->packet);
        }
        av_packet_unref(d->packet);
        if (result < 0 && ++d->bad_packets >= HBK_MAX_BAD_PACKETS) {
            return result;
        }
    }
}

/* The next picture to show, as one of d->frame and d->held. After a seek that is the one shown at the target: the last
   that starts at or before it, which has to be held until the one after it has been seen. */
static int hbk_pick(hbk_vd_decoder* d, AVFrame** picked)
{
    for (;;) {
        int result;

        if (d->ahead->data[0] != NULL) {
            av_frame_move_ref(d->frame, d->ahead);
            result = 0;
        } else {
            result = hbk_decode(d);
        }

        if (result == AVERROR_EOF && d->seeking) {
            d->seeking = 0; /* the target is beyond the last picture: that is the one shown */
            if (d->held->data[0] != NULL) {
                *picked = d->held;
                return 0;
            }
        }
        if (result < 0) {
            return result;
        }
        if (!d->seeking) {
            *picked = d->frame;
            return 0;
        }

        if (d->frame->pts <= d->target) {
            av_frame_unref(d->held);
            av_frame_move_ref(d->held, d->frame);
            continue;
        }
        d->seeking = 0;
        if (d->held->data[0] != NULL) {
            av_frame_move_ref(d->ahead, d->frame);
            *picked = d->held;
        } else {
            *picked = d->frame; /* the target is before the first picture */
        }
        return 0;
    }
}

static int hbk_convert(hbk_vd_decoder* d, AVFrame* picture, uint8_t* bgra, int32_t stride)
{
    AVFrame* target = d->target_frame;

    /* A video that does not say which colours its numbers are is taken to be as players take it: BT.709 from 720 lines up. */
    if (picture->colorspace == AVCOL_SPC_UNSPECIFIED || picture->colorspace == AVCOL_SPC_RESERVED) {
        picture->colorspace = picture->width >= 1280 || picture->height >= 720 ? AVCOL_SPC_BT709 : AVCOL_SPC_BT470BG;
    }

    target->format = AV_PIX_FMT_BGRA;
    target->width = d->info.width;
    target->height = d->info.height;
    target->data[0] = bgra;
    target->linesize[0] = stride;
    target->colorspace = AVCOL_SPC_RGB;
    target->color_range = AVCOL_RANGE_JPEG;
    /* The same as the source's, so that the scaler converts the colours and does not also change the transfer function. */
    target->color_primaries = picture->color_primaries;
    target->color_trc = picture->color_trc;
#ifdef HBK_OLD_SCALER
    /* Remade only when the picture's size or format changes. It is told the colours, which it does not read itself. */
    d->scaler = sws_getCachedContext(d->scaler, picture->width, picture->height, picture->format, target->width,
                                     target->height, AV_PIX_FMT_BGRA, SWS_BILINEAR, NULL, NULL, NULL);
    if (d->scaler == NULL) {
        return AVERROR(EINVAL);
    }
    sws_setColorspaceDetails(d->scaler, sws_getCoefficients(picture->colorspace),
                             picture->color_range == AVCOL_RANGE_JPEG, sws_getCoefficients(SWS_CS_DEFAULT), 1, 0,
                             1 << 16, 1 << 16);
    return sws_scale(d->scaler, (const uint8_t* const*)picture->data, picture->linesize, 0, picture->height,
                     target->data, target->linesize);
#else
    return sws_scale_frame(d->scaler, target, picture);
#endif
}

int32_t hbk_vd_read(hbk_vd_decoder* decoder, uint8_t* bgra, int32_t stride, int64_t* time, int64_t* duration,
                    int32_t* got)
{
    AVFrame* picture = NULL;
    int result;

    *got = 0;
    *time = 0;
    *duration = 0;
    if (bgra != NULL && stride < decoder->info.width * 4) {
        return AVERROR(EINVAL);
    }
    if (decoder->error != 0) {
        return decoder->error;
    }

    result = hbk_pick(decoder, &picture);
    if (result == AVERROR_EOF) {
        return 0;
    }
    if (result == 0 && bgra != NULL) {
        result = hbk_convert(decoder, picture, bgra, stride);
    }
    if (result < 0) {
        decoder->error = result;
        return result;
    }

    *time = picture->pts;
    *duration = picture->duration;
    *got = 1;
    av_frame_unref(picture);
    return 0;
}

static int hbk_seek_to(hbk_vd_decoder* decoder, int64_t time)
{
    const AVStream* stream = decoder->format->streams[decoder->stream];
    int result;

    /* On to the keyframe before the time; everything after it is decoded and the pictures before the time dropped. */
    result = av_seek_frame(decoder->format, decoder->stream,
                           av_rescale_q(time + decoder->origin, HBK_MICROSECONDS, stream->time_base),
                           AVSEEK_FLAG_BACKWARD);
    if (result < 0) {
        decoder->error = result; /* the file may have been moved; only another seek can tell */
        return result;
    }
    if (decoder->codec != NULL) {
        avcodec_flush_buffers(decoder->codec);
        /* FFmpeg's HEVC decoder keeps, through a flush, pictures it had made ready when told the end: they would come
           out first, from the wrong place. A decoder that was emptied has none to give. */
        while (avcodec_receive_frame(decoder->codec, decoder->frame) >= 0) {
            av_frame_unref(decoder->frame);
        }
    }
    if (decoder->system != NULL) {
        hbk_system_flush(decoder->system);
    }
    av_frame_unref(decoder->frame);
    av_frame_unref(decoder->held);
    av_frame_unref(decoder->ahead);
    decoder->draining = 0;
    decoder->bad_packets = 0;
    decoder->error = 0;
    decoder->next_time = time;
    decoder->target = time;
    decoder->seeking = 1;
    return 0;
}

int32_t hbk_vd_seek(hbk_vd_decoder* decoder, int64_t time)
{
    if (time < 0) {
        return AVERROR(EINVAL);
    }
    if (!decoder->info.can_seek) {
        return AVERROR(ENOSYS);
    }
    return hbk_seek_to(decoder, time);
}
