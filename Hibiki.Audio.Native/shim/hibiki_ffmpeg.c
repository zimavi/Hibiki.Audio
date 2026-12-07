#define HBK_FF_BUILDING
#include "hibiki_ffmpeg.h"

#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libswresample/swresample.h>

#include <stdlib.h>
#include <string.h>

#define HBK_MAX_BAD_PACKETS 50

struct hbk_ff_decoder {
    AVFormatContext* format;
    AVCodecContext* codec;
    AVPacket* packet;
    AVFrame* frame;
    int stream;
    hbk_ff_info info;
    int64_t start;          /* the stream's first timestamp, in its time base */
    int32_t out_rate;
    int32_t out_channels;

    /* The resampler, made from the first frame decoded and again if the frames change. */
    SwrContext* resampler;
    int in_format;
    int in_rate;
    AVChannelLayout in_layout;

    /* Converted frames not yet read. */
    float* pending;
    int pending_capacity;
    int pending_start;
    int pending_count;

    int draining;           /* the decoder has been told there is no more input */
    int flushed;            /* and the resampler has given up its last frames */
    int bad_packets;        /* in a row */
    int error;              /* sticky until a seek */

    /* After a seek: where the first decoded frame is has to be found out, then what precedes the target skipped. */
    int locating;
    int from_start;
    int64_t target;
    int64_t skip;
};

int32_t hbk_ff_abi_version(void)
{
    return HBK_FF_ABI_VERSION;
}

const char* hbk_ff_ffmpeg_version(void)
{
    return av_version_info();
}

void hbk_ff_error_string(int32_t result, char* buffer, int32_t capacity)
{
    if (buffer != NULL && capacity > 0) {
        av_strerror(result, buffer, (size_t)capacity);
    }
}

/* ---- opening ---- */

static void hbk_fill_info(hbk_ff_decoder* d)
{
    const AVStream* stream = d->format->streams[d->stream];
    const AVCodecParameters* parameters = stream->codecpar;
    const AVCodecDescriptor* descriptor = avcodec_descriptor_get(parameters->codec_id);
    const AVRational frames = { 1, d->out_rate };
    const char* name = avcodec_get_name(parameters->codec_id);
    hbk_ff_info* info = &d->info;

    strncpy(info->codec, name, HBK_FF_CODEC_CAPACITY - 1);
    info->sample_rate = parameters->sample_rate;
    info->channels = parameters->ch_layout.nb_channels;
    if (descriptor != NULL && (descriptor->props & AV_CODEC_PROP_LOSSLESS) != 0) {
        info->bits_per_sample = parameters->bits_per_raw_sample > 0 ? parameters->bits_per_raw_sample
                                                                    : parameters->bits_per_coded_sample;
    }
    info->bit_rate = parameters->bit_rate > 0 ? parameters->bit_rate : d->format->bit_rate;
    info->can_seek = d->format->pb != NULL && (d->format->pb->seekable & AVIO_SEEKABLE_NORMAL) != 0;

    if (stream->duration != AV_NOPTS_VALUE && stream->duration > 0) {
        info->length = av_rescale_q(stream->duration, stream->time_base, frames);
    } else if (d->format->duration != AV_NOPTS_VALUE && d->format->duration > 0) {
        info->length = av_rescale(d->format->duration, d->out_rate, AV_TIME_BASE);
    } else {
        info->length = -1;
    }
}

static int hbk_open(hbk_ff_decoder* d, const char* url)
{
    const AVCodec* codec = NULL;
    const AVStream* stream;
    int result;

    result = avformat_open_input(&d->format, url, NULL, NULL);
    if (result < 0) {
        return result;
    }
    result = avformat_find_stream_info(d->format, NULL);
    if (result < 0) {
        return result;
    }
    result = av_find_best_stream(d->format, AVMEDIA_TYPE_AUDIO, -1, -1, &codec, 0);
    if (result < 0) {
        return result;
    }
    d->stream = result;
    for (unsigned i = 0; i < d->format->nb_streams; i++) {
        if ((int)i != d->stream) {
            d->format->streams[i]->discard = AVDISCARD_ALL; /* cover pictures and the like */
        }
    }

    stream = d->format->streams[d->stream];
    if (stream->codecpar->sample_rate <= 0 || stream->codecpar->ch_layout.nb_channels <= 0) {
        return AVERROR_INVALIDDATA;
    }

    d->codec = avcodec_alloc_context3(codec);
    d->packet = av_packet_alloc();
    d->frame = av_frame_alloc();
    if (d->codec == NULL || d->packet == NULL || d->frame == NULL) {
        return AVERROR(ENOMEM);
    }
    result = avcodec_parameters_to_context(d->codec, stream->codecpar);
    if (result < 0) {
        return result;
    }
    d->codec->pkt_timebase = stream->time_base; /* needed to trim encoder delay and padding */
    result = avcodec_open2(d->codec, codec, NULL);
    if (result < 0) {
        return result;
    }

    d->start = stream->start_time != AV_NOPTS_VALUE ? stream->start_time : 0;
    hbk_fill_info(d);
    return 0;
}

int32_t hbk_ff_open_file(const char* path, int32_t sample_rate, int32_t channels, hbk_ff_decoder** out)
{
    hbk_ff_decoder* d;
    char* url;
    size_t length;
    int result;

    if (out == NULL) {
        return AVERROR(EINVAL);
    }
    *out = NULL;
    if (path == NULL || sample_rate <= 0 || sample_rate > 768000 || channels <= 0 || channels > 64) {
        return AVERROR(EINVAL);
    }

    av_log_set_level(AV_LOG_QUIET); /* a library has no business writing to the host's stderr */

    /* "file:" so that a name with a colon in it is not taken for a protocol. */
    length = strlen(path);
    url = malloc(length + 6);
    d = calloc(1, sizeof(*d));
    if (url == NULL || d == NULL) {
        free(url);
        free(d);
        return AVERROR(ENOMEM);
    }
    memcpy(url, "file:", 5);
    memcpy(url + 5, path, length + 1);

    d->out_rate = sample_rate;
    d->out_channels = channels;
    result = hbk_open(d, url);
    free(url);
    if (result < 0) {
        hbk_ff_close(d);
        return result;
    }

    *out = d;
    return 0;
}

void hbk_ff_get_info(const hbk_ff_decoder* decoder, hbk_ff_info* info)
{
    *info = decoder->info;
}

void hbk_ff_close(hbk_ff_decoder* decoder)
{
    if (decoder == NULL) {
        return;
    }
    swr_free(&decoder->resampler);
    av_channel_layout_uninit(&decoder->in_layout);
    av_frame_free(&decoder->frame);
    av_packet_free(&decoder->packet);
    avcodec_free_context(&decoder->codec);
    avformat_close_input(&decoder->format);
    free(decoder->pending);
    free(decoder);
}

/* ---- converting ---- */

/* Appends what the resampler makes of the frame to the pending ones; NULL takes out what it still holds. */
static int hbk_resample(hbk_ff_decoder* d, const AVFrame* frame)
{
    const int input = frame != NULL ? frame->nb_samples : 0;
    const int used = d->pending_start + d->pending_count;
    uint8_t* output;
    int bound;
    int made;

    if (d->resampler == NULL) {
        return 0;
    }
    bound = swr_get_out_samples(d->resampler, input);
    if (bound <= 0) {
        return bound;
    }
    if (used + bound > d->pending_capacity) {
        float* larger = realloc(d->pending, (size_t)(used + bound) * (size_t)d->out_channels * sizeof(float));
        if (larger == NULL) {
            return AVERROR(ENOMEM);
        }
        d->pending = larger;
        d->pending_capacity = used + bound;
    }

    output = (uint8_t*)(d->pending + (size_t)used * (size_t)d->out_channels);
    made = swr_convert(d->resampler, &output, bound,
                       frame != NULL ? (const uint8_t* const*)frame->extended_data : NULL, input);
    if (made < 0) {
        return made;
    }
    d->pending_count += made;
    return 0;
}

static int hbk_make_resampler(hbk_ff_decoder* d, const AVFrame* frame, const AVChannelLayout* layout)
{
    AVChannelLayout output;
    int result;

    swr_free(&d->resampler);
    av_channel_layout_default(&output, d->out_channels);
    result = swr_alloc_set_opts2(&d->resampler, &output, AV_SAMPLE_FMT_FLT, d->out_rate, layout,
                                 (enum AVSampleFormat)frame->format, frame->sample_rate, 0, NULL);
    av_channel_layout_uninit(&output);
    if (result < 0) {
        return result;
    }

    /* FFmpeg would treat mono as a centre speaker and put it on each side 3 dB down. */
    if (layout->nb_channels == 1 && d->out_channels == 2) {
        static const double both[2] = { 1.0, 1.0 };
        result = swr_set_matrix(d->resampler, both, 1);
        if (result < 0) {
            return result;
        }
    }

    result = swr_init(d->resampler);
    if (result < 0) {
        return result;
    }
    d->in_format = frame->format;
    d->in_rate = frame->sample_rate;
    av_channel_layout_uninit(&d->in_layout);
    return av_channel_layout_copy(&d->in_layout, layout);
}

static int hbk_convert(hbk_ff_decoder* d, const AVFrame* frame)
{
    AVChannelLayout layout = { 0 };
    int result;

    if (frame->ch_layout.order == AV_CHANNEL_ORDER_UNSPEC) {
        av_channel_layout_default(&layout, frame->ch_layout.nb_channels);
    } else {
        result = av_channel_layout_copy(&layout, &frame->ch_layout);
        if (result < 0) {
            return result;
        }
    }

    result = 0;
    if (d->resampler == NULL || frame->format != d->in_format || frame->sample_rate != d->in_rate ||
        av_channel_layout_compare(&layout, &d->in_layout) != 0) {
        result = hbk_resample(d, NULL);
        if (result >= 0) {
            result = hbk_make_resampler(d, frame, &layout);
        }
    }
    av_channel_layout_uninit(&layout);

    return result < 0 ? result : hbk_resample(d, frame);
}

/* ---- decoding and seeking ---- */

static void hbk_reset(hbk_ff_decoder* d)
{
    avcodec_flush_buffers(d->codec);
    swr_free(&d->resampler);
    d->pending_start = 0;
    d->pending_count = 0;
    d->draining = 0;
    d->flushed = 0;
    d->bad_packets = 0;
    d->error = 0;
}

static int hbk_rewind(hbk_ff_decoder* d)
{
    int result = av_seek_frame(d->format, d->stream, d->start, AVSEEK_FLAG_BACKWARD);
    if (result < 0) {
        result = av_seek_frame(d->format, -1, 0, AVSEEK_FLAG_BYTE);
    }
    if (result < 0) {
        return result;
    }
    hbk_reset(d);
    d->from_start = 1;
    return 0;
}

/* Finds what to skip, given the first frame decoded after a seek. Returns 1 if the seek overshot and decoding has
   started again from the beginning. */
static int hbk_locate(hbk_ff_decoder* d)
{
    const int64_t timestamp = d->frame->best_effort_timestamp;
    const AVRational frames = { 1, d->out_rate };
    int64_t position = 0;

    if (!d->from_start) {
        if (timestamp != AV_NOPTS_VALUE) {
            position = av_rescale_q(timestamp - d->start, d->format->streams[d->stream]->time_base, frames);
        }
        if (timestamp == AV_NOPTS_VALUE || position > d->target) {
            const int result = hbk_rewind(d);
            return result < 0 ? result : 1;
        }
    }
    d->skip = d->target - position;
    d->locating = 0;
    return 0;
}

/* Decodes until there are pending frames. Returns 0, AVERROR_EOF at the end, or an error. */
static int hbk_refill(hbk_ff_decoder* d)
{
    int result;

    d->pending_start = 0;
    while (d->pending_count == 0) {
        result = avcodec_receive_frame(d->codec, d->frame);
        if (result >= 0) {
            d->bad_packets = 0;
            if (d->locating) {
                result = hbk_locate(d);
                if (result != 0) {
                    av_frame_unref(d->frame);
                    if (result < 0) {
                        return result;
                    }
                    continue;
                }
            }
            result = hbk_convert(d, d->frame);
            av_frame_unref(d->frame);
            if (result < 0) {
                return result;
            }
            continue;
        }

        if (result == AVERROR_EOF) {
            if (d->locating && !d->from_start) {
                /* The seek landed past the last frame, which an index that is wrong can do. */
                result = hbk_rewind(d);
                if (result < 0) {
                    return result;
                }
                continue;
            }
            if (d->flushed) {
                return AVERROR_EOF;
            }
            d->flushed = 1;
            result = hbk_resample(d, NULL);
            if (result < 0) {
                return result;
            }
            continue;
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
            if (d->format->pb != NULL && d->format->pb->error < 0 && d->format->pb->error != AVERROR_EOF) {
                return d->format->pb->error;
            }
            d->draining = 1;
            result = avcodec_send_packet(d->codec, NULL);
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
            result = avcodec_send_packet(d->codec, d->packet);
        }
        av_packet_unref(d->packet);
        if (result < 0 && ++d->bad_packets >= HBK_MAX_BAD_PACKETS) {
            return result;
        }
    }
    return 0;
}

int32_t hbk_ff_read(hbk_ff_decoder* decoder, float* output, int32_t frames, int32_t* read)
{
    const size_t channels = (size_t)decoder->out_channels;
    int32_t done = 0;

    *read = 0;
    if (output == NULL || frames < 0) {
        return AVERROR(EINVAL);
    }

    while (done < frames && decoder->error == 0) {
        int count;

        if (decoder->pending_count == 0) {
            const int result = hbk_refill(decoder);
            if (result == AVERROR_EOF) {
                break;
            }
            if (result < 0) {
                decoder->error = result;
                break;
            }
        }

        if (decoder->skip > 0) {
            count = decoder->skip < decoder->pending_count ? (int)decoder->skip : decoder->pending_count;
            decoder->skip -= count;
        } else {
            count = frames - done < decoder->pending_count ? frames - done : decoder->pending_count;
            memcpy(output + (size_t)done * channels, decoder->pending + (size_t)decoder->pending_start * channels,
                   (size_t)count * channels * sizeof(float));
            done += count;
        }
        decoder->pending_start += count;
        decoder->pending_count -= count;
    }

    *read = done;
    return done > 0 ? 0 : decoder->error;
}

int32_t hbk_ff_seek(hbk_ff_decoder* decoder, int64_t frame)
{
    const AVRational frames = { 1, decoder->out_rate };
    int64_t early;
    int result = -1;

    if (frame < 0) {
        return AVERROR(EINVAL);
    }
    if (!decoder->info.can_seek) {
        return AVERROR(ENOSYS);
    }

    /* Half a second before the target: codecs that overlap blocks or borrow bits need a run-up. */
    early = frame - decoder->out_rate / 2;
    if (early > 0) {
        const AVStream* stream = decoder->format->streams[decoder->stream];
        result = av_seek_frame(decoder->format, decoder->stream,
                               decoder->start + av_rescale_q(early, frames, stream->time_base), AVSEEK_FLAG_BACKWARD);
    }
    if (result >= 0) {
        hbk_reset(decoder);
        decoder->from_start = 0;
    } else {
        result = hbk_rewind(decoder);
        if (result < 0) {
            return result;
        }
    }

    decoder->target = frame;
    decoder->skip = 0;
    decoder->locating = 1;
    return 0;
}
