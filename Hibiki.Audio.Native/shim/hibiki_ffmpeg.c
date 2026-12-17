#define HBK_FF_BUILDING
#include "hibiki_ffmpeg.h"

#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libswresample/swresample.h>

#include <stdlib.h>
#include <string.h>

#define HBK_MAX_BAD_PACKETS 50
#define HBK_IO_BUFFER 32768

/* The opened source: replaced as a whole when decoding has to start over. */
typedef struct hbk_input {
    AVFormatContext* format;
    AVCodecContext* codec;
    AVIOContext* io;        /* ours, over a stream; NULL for a file */
    int stream;
} hbk_input;

struct hbk_ff_decoder {
    hbk_input input;
    char* url;              /* NULL for a stream */
    hbk_ff_stream source;
    const int32_t* cancel;  /* only while opening */
    AVPacket* packet;
    AVFrame* frame;
    hbk_ff_info info;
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

    /* The time stamp of the first sample played, in the stream's time base. The stream's own start time is not it
       everywhere: ASF says 0 and stamps the first sample some 90 ms in. */
    int64_t origin;
    int has_origin;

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

int32_t hbk_ff_has_decoder(const char* codec)
{
    const AVCodecDescriptor* descriptor = codec != NULL ? avcodec_descriptor_get_by_name(codec) : NULL;
    return descriptor != NULL && avcodec_find_decoder(descriptor->id) != NULL;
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
    const AVStream* stream = d->input.format->streams[d->input.stream];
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
    /* FFmpeg counts DSD in bytes of eight samples; the source is one bit at eight times that rate. */
    switch (parameters->codec_id) {
    case AV_CODEC_ID_DSD_LSBF:
    case AV_CODEC_ID_DSD_MSBF:
    case AV_CODEC_ID_DSD_LSBF_PLANAR:
    case AV_CODEC_ID_DSD_MSBF_PLANAR:
    case AV_CODEC_ID_DST:
        info->sample_rate *= 8;
        info->bits_per_sample = 1;
        break;
    default:
        break;
    }
    info->bit_rate = parameters->bit_rate > 0 ? parameters->bit_rate : d->input.format->bit_rate;
    info->can_seek = d->input.format->pb != NULL && (d->input.format->pb->seekable & AVIO_SEEKABLE_NORMAL) != 0;

    if (stream->duration != AV_NOPTS_VALUE && stream->duration > 0) {
        info->length = av_rescale_q(stream->duration, stream->time_base, frames);
    } else if (d->input.format->duration != AV_NOPTS_VALUE && d->input.format->duration > 0) {
        info->length = av_rescale(d->input.format->duration, d->out_rate, AV_TIME_BASE);
    } else {
        info->length = -1;
    }
    /* An Ogg Opus file's duration counts the pre-skip, which is never played. */
    if (parameters->codec_id == AV_CODEC_ID_OPUS && strcmp(d->input.format->iformat->name, "ogg") == 0 &&
        info->length > 0) {
        info->length -= av_rescale(parameters->initial_padding, d->out_rate, parameters->sample_rate);
    }
}

static void hbk_close_input(hbk_input* input)
{
    avcodec_free_context(&input->codec);
    avformat_close_input(&input->format);
    if (input->io != NULL) {
        av_freep(&input->io->buffer); /* not necessarily the one it was made with */
        avio_context_free(&input->io);
    }
}

/* Set by another thread. FFmpeg asks this before each read of a file; a stream's reader asks for itself. */
static int hbk_cancelled(void* opaque)
{
    const hbk_ff_decoder* d = opaque;
    return d->cancel != NULL && *(const volatile int32_t*)d->cancel != 0;
}

static int hbk_io_read(void* opaque, uint8_t* buffer, int size)
{
    const hbk_ff_stream* source = &((hbk_ff_decoder*)opaque)->source;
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
    const hbk_ff_stream* source = &((hbk_ff_decoder*)opaque)->source;

    whence &= ~AVSEEK_FORCE;
    if (source->seek == NULL) {
        /* Only to say the size is unknown. With no answer at all, FFmpeg's MP3 reader takes it for enormous, decides
           that files have been joined together, and leaves the encoder's padding in. */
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
static int hbk_open_stream_io(hbk_ff_decoder* d, hbk_input* input)
{
    const hbk_ff_stream* source = &d->source;
    uint8_t* buffer;

    if (source->seek != NULL && source->seek(source->opaque, 0) < 0) {
        return AVERROR(EIO);
    }
    buffer = av_malloc(HBK_IO_BUFFER);
    if (buffer == NULL) {
        return AVERROR(ENOMEM);
    }
    input->io = avio_alloc_context(buffer, HBK_IO_BUFFER, 0, d, hbk_io_read, NULL, hbk_io_seek);
    if (input->io == NULL) {
        av_free(buffer);
        return AVERROR(ENOMEM);
    }
    if (source->seek == NULL) {
        input->io->seekable = 0;
    }
    input->format->pb = input->io;
    return 0;
}

/* On failure the input holds whatever got made, for hbk_close_input. */
static int hbk_open_input(hbk_ff_decoder* d, hbk_input* input)
{
    const char* url = d->url;
    const AVCodec* codec = NULL;
    const AVStream* stream;
    int result;

    input->format = avformat_alloc_context();
    if (input->format == NULL) {
        return AVERROR(ENOMEM);
    }
    input->format->interrupt_callback.callback = hbk_cancelled;
    input->format->interrupt_callback.opaque = d;
    if (url == NULL) {
        result = hbk_open_stream_io(d, input);
        if (result < 0) {
            return result;
        }
        url = "";
    }
    result = avformat_open_input(&input->format, url, NULL, NULL);
    if (result < 0) {
        return result;
    }
    result = avformat_find_stream_info(input->format, NULL);
    if (result < 0) {
        return result;
    }
    result = av_find_best_stream(input->format, AVMEDIA_TYPE_AUDIO, -1, -1, &codec, 0);
    if (result < 0) {
        return result;
    }
    input->stream = result;
    for (unsigned i = 0; i < input->format->nb_streams; i++) {
        if ((int)i != input->stream) {
            input->format->streams[i]->discard = AVDISCARD_ALL; /* cover pictures and the like */
        }
    }

    stream = input->format->streams[input->stream];
    if (stream->codecpar->sample_rate <= 0 || stream->codecpar->ch_layout.nb_channels <= 0) {
        return AVERROR_INVALIDDATA;
    }

    input->codec = avcodec_alloc_context3(codec);
    if (input->codec == NULL) {
        return AVERROR(ENOMEM);
    }
    result = avcodec_parameters_to_context(input->codec, stream->codecpar);
    if (result < 0) {
        return result;
    }
    input->codec->pkt_timebase = stream->time_base; /* needed to trim encoder delay and padding */
    return avcodec_open2(input->codec, codec, NULL);
}

static int hbk_refill(hbk_ff_decoder* d);
static int hbk_measure(hbk_ff_decoder* d);

/* A decoder with nothing open yet. */
static int hbk_new(int32_t sample_rate, int32_t channels, hbk_ff_decoder** out)
{
    hbk_ff_decoder* d;

    if (sample_rate <= 0 || sample_rate > 768000 || channels <= 0 || channels > 64) {
        return AVERROR(EINVAL);
    }

    av_log_set_level(AV_LOG_QUIET); /* a library has no business writing to the host's stderr */

    d = calloc(1, sizeof(*d));
    if (d == NULL) {
        return AVERROR(ENOMEM);
    }
    d->out_rate = sample_rate;
    d->out_channels = channels;
    d->packet = av_packet_alloc();
    d->frame = av_frame_alloc();
    if (d->packet == NULL || d->frame == NULL) {
        hbk_ff_close(d);
        return AVERROR(ENOMEM);
    }
    *out = d;
    return 0;
}

/* Opens what the new decoder was given. On failure the decoder is gone. */
static int hbk_start(hbk_ff_decoder* d, hbk_ff_decoder** out)
{
    int result = hbk_open_input(d, &d->input);
    if (result < 0) {
        hbk_ff_close(d);
        return result;
    }

    hbk_fill_info(d);
    result = hbk_measure(d);
    if (result < 0) {
        hbk_ff_close(d);
        return result;
    }

    /* Decode the first block now, for its time stamp; it waits to be read. A file that fails here fails on reading. */
    d->from_start = 1;
    d->origin = d->input.format->streams[d->input.stream]->start_time;
    if (d->origin == AV_NOPTS_VALUE) {
        d->origin = 0;
    }
    result = hbk_refill(d);
    if (result < 0 && !d->info.can_seek) {
        /* A one-way stream that gives nothing at all: the format needs to go back (MP4 with its index at the end,
           Musepack), and ending at once would hide that. */
        hbk_ff_close(d);
        return result == AVERROR_EOF ? AVERROR_INVALIDDATA : result;
    }
    if (result < 0 && result != AVERROR_EOF) {
        d->error = result;
    }

    d->cancel = NULL; /* the caller's flag lasts no longer than the call */
    *out = d;
    return 0;
}

int32_t hbk_ff_open_file(const char* path, int32_t sample_rate, int32_t channels, const int32_t* cancel,
                         hbk_ff_decoder** out)
{
    hbk_ff_decoder* d;
    size_t length;
    int result;

    if (out == NULL) {
        return AVERROR(EINVAL);
    }
    *out = NULL;
    if (path == NULL) {
        return AVERROR(EINVAL);
    }
    result = hbk_new(sample_rate, channels, &d);
    if (result < 0) {
        return result;
    }

    /* "file:" so that a name with a colon in it is not taken for a protocol. */
    length = strlen(path);
    d->url = malloc(length + 6);
    if (d->url == NULL) {
        hbk_ff_close(d);
        return AVERROR(ENOMEM);
    }
    memcpy(d->url, "file:", 5);
    memcpy(d->url + 5, path, length + 1);
    d->cancel = cancel;
    return hbk_start(d, out);
}

int32_t hbk_ff_open_stream(const hbk_ff_stream* stream, int32_t sample_rate, int32_t channels, const int32_t* cancel,
                           hbk_ff_decoder** out)
{
    hbk_ff_decoder* d;
    int result;

    if (out == NULL) {
        return AVERROR(EINVAL);
    }
    *out = NULL;
    if (stream == NULL || stream->read == NULL) {
        return AVERROR(EINVAL);
    }
    result = hbk_new(sample_rate, channels, &d);
    if (result < 0) {
        return result;
    }
    d->source = *stream;
    d->cancel = cancel;
    return hbk_start(d, out);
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
    hbk_close_input(&decoder->input);
    free(decoder->url);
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

/* Starts over by opening the file again, which every seek does first. Seeking within a file already read goes wrong in
   FFmpeg: Ogg then stamps audio with the wrong time, Opus keeps its pre-skip, and AAC in MP4 loses the block that its
   first one overlaps. */
static int hbk_rewind(hbk_ff_decoder* d)
{
    hbk_input input = { 0 };
    const int result = hbk_open_input(d, &input);
    if (result < 0) {
        hbk_close_input(&input);
        return result;
    }
    hbk_close_input(&d->input);
    d->input = input;
    swr_free(&d->resampler);
    d->pending_start = 0;
    d->pending_count = 0;
    d->draining = 0;
    d->flushed = 0;
    d->bad_packets = 0;
    d->error = 0;
    d->from_start = 1;
    return 0;
}

/* FFmpeg tends to report a failed read as the end. This is that failure, or 0. */
static int hbk_io_error(const hbk_ff_decoder* d)
{
    const AVIOContext* io = d->input.format->pb;
    return io != NULL && io->error < 0 && io->error != AVERROR_EOF ? io->error : 0;
}

/* ---- lengths found by reading the file through ---- */

/* The next packet of the audio stream, in d->packet. */
static int hbk_next_packet(hbk_ff_decoder* d)
{
    int result;
    while ((result = av_read_frame(d->input.format, d->packet)) >= 0 && d->packet->stream_index != d->input.stream) {
        av_packet_unref(d->packet);
    }
    return result;
}

/* An MP3 without a Xing or VBRI header, and raw AAC, do not say how long they are. FFmpeg guesses from the bit rate at
   the start, which with a variable one can be many times out. Add up the packets instead, without decoding them. Leaves
   the file at its start. */
static int hbk_measure_packets(hbk_ff_decoder* d)
{
    const AVRational time_base = d->input.format->streams[d->input.stream]->time_base;
    const AVRational frames = { 1, d->out_rate };
    int64_t total = 0;
    int result;

    while ((result = hbk_next_packet(d)) >= 0) {
        total += d->packet->duration;
        av_packet_unref(d->packet);
    }
    if (hbk_io_error(d) < 0) {
        return hbk_io_error(d);
    }
    d->info.length = result == AVERROR_EOF ? av_rescale_q(total, time_base, frames) : -1;
    return hbk_rewind(d);
}

/* Musepack SV8: FFmpeg counts it in packets of many blocks (73728 samples as mpcenc writes them): the length it gives is rounded down
   to whole packets, and its own seek fails. Both are done here by going through the packets, which decode on their
   own. */

static int64_t hbk_mpc8_packet_samples(const hbk_ff_decoder* d)
{
    const AVStream* stream = d->input.format->streams[d->input.stream];
    const AVRational samples = { 1, stream->codecpar->sample_rate };
    return av_rescale_q(1, stream->time_base, samples);
}

/* Sets the length: every packet but the last is full, and the last is decoded to see. Leaves the file at its start. */
static int hbk_measure_mpc8(hbk_ff_decoder* d)
{
    const int rate = d->input.format->streams[d->input.stream]->codecpar->sample_rate;
    AVPacket* last = av_packet_alloc();
    int64_t packets = 0;
    int64_t samples = 0;
    int result;

    if (last == NULL) {
        return AVERROR(ENOMEM);
    }
    while ((result = hbk_next_packet(d)) >= 0) {
        av_packet_unref(last);
        av_packet_move_ref(last, d->packet);
        packets++;
    }
    if (hbk_io_error(d) < 0) {
        av_packet_free(&last);
        return hbk_io_error(d);
    }

    d->info.length = -1; /* better than one known to be wrong */
    if (result == AVERROR_EOF && packets > 0 && avcodec_send_packet(d->input.codec, last) >= 0) {
        while (avcodec_receive_frame(d->input.codec, d->frame) >= 0) {
            samples += d->frame->nb_samples;
            av_frame_unref(d->frame);
        }
        d->info.length = av_rescale((packets - 1) * hbk_mpc8_packet_samples(d) + samples, d->out_rate, rate);
    }
    av_packet_free(&last);
    return hbk_rewind(d);
}

/* Replaces the length where FFmpeg's cannot be trusted. Only for a file that can be read again. */
static int hbk_measure(hbk_ff_decoder* d)
{
    const char* container = d->input.format->iformat->name;

    if (!d->info.can_seek) {
        return 0;
    }
    if (d->input.format->streams[d->input.stream]->codecpar->codec_id == AV_CODEC_ID_MUSEPACK8) {
        return hbk_measure_mpc8(d);
    }
    if (d->input.format->duration_estimation_method == AVFMT_DURATION_FROM_BITRATE &&
        (strcmp(container, "mp3") == 0 || strcmp(container, "aac") == 0)) {
        return hbk_measure_packets(d);
    }
    return 0;
}

/* Passes over the packets that end before frame `early`, from the start of the file, without decoding them. */
static void hbk_skip_mpc8(hbk_ff_decoder* d, int64_t early)
{
    const int rate = d->input.format->streams[d->input.stream]->codecpar->sample_rate;
    int64_t packets = av_rescale(early, rate, d->out_rate) / hbk_mpc8_packet_samples(d);

    while (packets-- > 0 && hbk_next_packet(d) >= 0) {
        av_packet_unref(d->packet);
        d->from_start = 0;
    }
}

/* Finds what to skip, given the first frame decoded after a seek. Returns 1 if decoding has started again from the
   beginning: the seek overshot, gave no time stamp, or fell back to near the start, where time stamps leave out the
   initial trim. */
static int hbk_locate(hbk_ff_decoder* d)
{
    const int64_t timestamp = d->frame->best_effort_timestamp;
    int64_t position = 0;

    if (!d->from_start) {
        if (timestamp != AV_NOPTS_VALUE) {
            const AVRational time_base = d->input.format->streams[d->input.stream]->time_base;
            const AVRational samples = { 1, d->frame->sample_rate };
            const int64_t size = d->frame->nb_samples;
            int64_t sample = av_rescale_q(timestamp - d->origin, time_base, samples);

            /* A stamp coarser than a sample (ASF counts milliseconds) only points near the block; the codecs stamped
               that way have blocks of one size. */
            if (av_cmp_q(time_base, samples) > 0 && size > 0) {
                sample = (sample + size / 2) / size * size;
            }
            position = av_rescale(sample, d->out_rate, d->frame->sample_rate);
        }
        if (timestamp == AV_NOPTS_VALUE || position > d->target || position < d->out_rate / 2) {
            const int result = hbk_rewind(d);
            return result < 0 ? result : 1;
        }
    }
    d->skip = d->target - position;
    d->locating = 0;
    return 0;
}

/* After a damaged block header FFmpeg's WavPack reader does not look for the next one: it reads on 32 bytes at a time,
   and finds it only by luck. Every block begins "wvpk", so go to the next of those. */
static void hbk_find_wavpack_block(AVIOContext* io)
{
    uint32_t last = 0;

    while (!avio_feof(io)) {
        last = (last << 8) | (uint32_t)avio_r8(io);
        if (last == MKBETAG('w', 'v', 'p', 'k')) {
            avio_skip(io, -4);
            return;
        }
    }
}

/* Decodes until there are pending frames. Returns 0, AVERROR_EOF at the end, or an error. */
static int hbk_refill(hbk_ff_decoder* d)
{
    int result;

    d->pending_start = 0;
    while (d->pending_count == 0) {
        result = avcodec_receive_frame(d->input.codec, d->frame);
        if (result >= 0) {
            d->bad_packets = 0;
            if (!d->has_origin) {
                d->has_origin = 1;
                if (d->frame->best_effort_timestamp != AV_NOPTS_VALUE) {
                    d->origin = d->frame->best_effort_timestamp;
                }
            }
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
        result = av_read_frame(d->input.format, d->packet);
        if (result == AVERROR_EOF) {
            if (hbk_io_error(d) < 0) {
                return hbk_io_error(d);
            }
            d->draining = 1;
            result = avcodec_send_packet(d->input.codec, NULL);
            if (result < 0 && result != AVERROR_EOF) {
                return result;
            }
            continue;
        }
        if (result < 0) {
            if (result != AVERROR_INVALIDDATA || ++d->bad_packets >= HBK_MAX_BAD_PACKETS) {
                return result;
            }
            if (strcmp(d->input.format->iformat->name, "wv") == 0) {
                hbk_find_wavpack_block(d->input.format->pb);
            }
            continue;
        }

        if (d->packet->stream_index == d->input.stream) {
            result = avcodec_send_packet(d->input.codec, d->packet);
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
    int result;

    if (frame < 0) {
        return AVERROR(EINVAL);
    }
    if (!decoder->info.can_seek) {
        return AVERROR(ENOSYS);
    }
    result = hbk_rewind(decoder);
    if (result < 0) {
        decoder->error = result; /* a stream has moved from under what was open */
        return result;
    }

    /* Half a second before the target: codecs that overlap blocks or borrow bits need a run-up. A target in the first
       second is cheaper and surer to reach from the start. */
    early = frame - decoder->out_rate / 2;
    if (early > decoder->out_rate / 2) {
        const AVStream* stream = decoder->input.format->streams[decoder->input.stream];
        if (stream->codecpar->codec_id == AV_CODEC_ID_MUSEPACK8) {
            hbk_skip_mpc8(decoder, early);
        } else if (av_seek_frame(decoder->input.format, decoder->input.stream,
                                 decoder->origin + av_rescale_q(early, frames, stream->time_base),
                                 AVSEEK_FLAG_BACKWARD) >= 0) {
            decoder->from_start = 0;
        } else {
            result = hbk_rewind(decoder); /* a failed seek may have moved the file */
            if (result < 0) {
                return result;
            }
        }
    }

    decoder->target = frame;
    decoder->skip = 0;
    decoder->locating = 1;
    return 0;
}
