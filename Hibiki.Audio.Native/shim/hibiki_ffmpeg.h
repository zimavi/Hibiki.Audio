/*
 * Hibiki Audio: the decoding half of the native layer, a small flat C interface over FFmpeg.
 * A decoder delivers interleaved float32 frames at the rate and channel count asked for. Nothing here exposes an
 * FFmpeg type. Strings are UTF-8.
 * Every function that can fail returns 0 on success and a negative FFmpeg error code otherwise;
 * hbk_ff_error_string turns it into text. One decoder is used by one thread at a time; decoders are independent.
 */
#ifndef HIBIKI_FFMPEG_H
#define HIBIKI_FFMPEG_H

#include <stdint.h>

#if defined(_WIN32)
#  if defined(HBK_FF_BUILDING)
#    define HBK_FF_API __declspec(dllexport)
#  else
#    define HBK_FF_API __declspec(dllimport)
#  endif
#else
#  define HBK_FF_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Changes whenever anything below changes incompatibly. The managed side refuses a library that disagrees. */
#define HBK_FF_ABI_VERSION 4

#define HBK_FF_CODEC_CAPACITY 32

typedef struct hbk_ff_decoder hbk_ff_decoder;

/* What the source is, as found on opening. */
typedef struct hbk_ff_info {
    char codec[HBK_FF_CODEC_CAPACITY];
    int32_t sample_rate;      /* the source's own */
    int32_t channels;         /* the source's own */
    int32_t bits_per_sample;  /* 0 for a lossy codec, or unknown */
    int32_t can_seek;
    int64_t bit_rate;         /* bits per second, 0 unknown */
    int64_t length;           /* in output frames, -1 unknown; what the container says, which can be an estimate */
} hbk_ff_info;

HBK_FF_API int32_t hbk_ff_abi_version(void);

/* The version of FFmpeg underneath, e.g. "9.0.3". */
HBK_FF_API const char* hbk_ff_ffmpeg_version(void);

HBK_FF_API void hbk_ff_error_string(int32_t result, char* buffer, int32_t capacity);

/* 1 when this build decodes the codec, by FFmpeg's name for it ("aac", "flac", "pcm_s16le"), else 0. */
HBK_FF_API int32_t hbk_ff_has_decoder(const char* codec);

/* Opens the first-choice audio stream of a local file. Conversion to the output rate and channels follows FFmpeg's
   defaults, except that mono goes to both sides of stereo at full level.
   cancel may be NULL. Another thread stops the open by setting it to non-zero: it takes effect at the next read, and the
   open then fails or, if it was all but done, may still succeed. Not looked at after the call returns. */
HBK_FF_API int32_t hbk_ff_open_file(const char* path, int32_t sample_rate, int32_t channels, const int32_t* cancel,
                                    hbk_ff_decoder** out);

/* A stream the caller reads for the decoder. The functions are called only from within hbk_ff_open_stream, hbk_ff_read
   and hbk_ff_seek, on the thread that calls those. Positions count from where the audio begins. */
typedef struct hbk_ff_stream {
    void* opaque;
    /* Up to capacity bytes: returns their number, 0 at the end, negative on failure. */
    int32_t (*read)(void* opaque, uint8_t* buffer, int32_t capacity);
    /* Returns 0, or negative on failure. NULL for a stream that cannot seek. */
    int32_t (*seek)(void* opaque, int64_t position);
    int64_t length; /* in bytes, -1 unknown */
} hbk_ff_stream;

/* As hbk_ff_open_file, over a stream. The struct is copied; what opaque points to must live until the decoder is closed.
   A stream that cannot seek gives a decoder that cannot either. */
HBK_FF_API int32_t hbk_ff_open_stream(const hbk_ff_stream* stream, int32_t sample_rate, int32_t channels,
                                      const int32_t* cancel, hbk_ff_decoder** out);

HBK_FF_API void hbk_ff_get_info(const hbk_ff_decoder* decoder, hbk_ff_info* info);

/* Fills output with up to frames frames and sets read to their number; 0 means the end. Damaged packets are skipped.
   Fails on an I/O error, or after 50 damaged packets in a row; frames decoded before the failure are delivered first,
   and it then keeps failing until a seek. */
HBK_FF_API int32_t hbk_ff_read(hbk_ff_decoder* decoder, float* output, int32_t frames, int32_t* read);

/* The next frame read is output frame number frame, counted from the start: exactly when the source has the output's
   rate, to within a fraction of a frame when it is resampled. Beyond the end, the next read gives the end. */
HBK_FF_API int32_t hbk_ff_seek(hbk_ff_decoder* decoder, int64_t frame);

/* NULL is allowed. */
HBK_FF_API void hbk_ff_close(hbk_ff_decoder* decoder);

#ifdef __cplusplus
}
#endif

#endif
