/*
 * Hibiki Audio: the video half of the native layer, a small flat C interface over Hibiki's second FFmpeg (the one built
 * by scripts/build-ffmpeg-video.sh, whose libraries carry the suffix -hbkv). Optional: nothing in the audio path needs it.
 * A decoder delivers the best video stream of a file or stream as BGRA pictures, converted and scaled by the wrapper.
 * Nothing here exposes an FFmpeg type. Strings are UTF-8.
 * Every function that can fail returns 0 on success and a negative FFmpeg error code otherwise;
 * hbk_vd_error_string turns it into text. One decoder is used by one thread at a time; decoders are independent.
 * Times are in microseconds, counted from the start of the media (the container's start time), the same zero as the
 * audio of the same file.
 */
#ifndef HIBIKI_VIDEO_H
#define HIBIKI_VIDEO_H

#include <stdint.h>

#if defined(_WIN32)
#  if defined(HBK_VD_BUILDING)
#    define HBK_VD_API __declspec(dllexport)
#  else
#    define HBK_VD_API __declspec(dllimport)
#  endif
#else
#  define HBK_VD_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Changes whenever anything below changes incompatibly. The managed side refuses a library that disagrees. */
#define HBK_VD_ABI_VERSION 4

#define HBK_VD_CODEC_CAPACITY 32

/* What the open functions return for a source that has no video to show: no video stream, or only cover pictures. It is
   FFmpeg's AVERROR_STREAM_NOT_FOUND. */
#define HBK_VD_NO_VIDEO (-1381258232)

/* ... and for a source that has a video stream, but of a codec that no decoder here (or, if wanted, the system's) takes,
   or that the system's decoder refused. It is FFmpeg's AVERROR_DECODER_NOT_FOUND. A user's FFmpeg is worth loading for this
   and not for the one above. */
#define HBK_VD_NO_DECODER (-1128613112)

/* What the flags of the open functions ask for. */
#define HBK_VD_HARDWARE 1      /* decoding by the graphics hardware */
#define HBK_VD_SYSTEM_CODECS 2 /* the system's decoders, for the codecs this build has none for */

/* What hbk_vd_decoder_for says. */
#define HBK_VD_DECODER_NONE 0
#define HBK_VD_DECODER_BUNDLED 1
#define HBK_VD_DECODER_SYSTEM 2

typedef struct hbk_vd_decoder hbk_vd_decoder;

/* What the source is, as found on opening. */
typedef struct hbk_vd_info {
    char codec[HBK_VD_CODEC_CAPACITY];
    int32_t width;            /* of the pictures hbk_vd_read delivers: the video's own size, reduced to fit the limits given to open */
    int32_t height;
    int32_t source_width;     /* the video's own */
    int32_t source_height;
    int32_t pixel_aspect_num; /* shape of one pixel; the picture is meant to be shown width * num / den : height. 1:1 when unknown */
    int32_t pixel_aspect_den;
    int32_t frame_rate_num;   /* the average; 0 when unknown */
    int32_t frame_rate_den;
    int32_t can_seek;
    int64_t bit_rate;         /* bits per second of the whole source, 0 unknown */
    int64_t duration;         /* microseconds, -1 unknown; what the container says, which can be an estimate */
    int32_t hardware;         /* 1 when the pictures are decoded by the graphics hardware, 0 when by the processor */
} hbk_vd_info;

HBK_VD_API int32_t hbk_vd_abi_version(void);

/* The version of FFmpeg underneath, e.g. "9.0.3". */
HBK_VD_API const char* hbk_vd_ffmpeg_version(void);

HBK_VD_API void hbk_vd_error_string(int32_t result, char* buffer, int32_t capacity);

/* Who decodes a codec, by FFmpeg's name for it ("h264", "hevc", "vp9"): this build, the system (H.264 and HEVC on
   Windows, where it has the decoders, and on macOS), or nothing. The system's is used only when a source is opened with
   HBK_VD_SYSTEM_CODECS, and it may still refuse a particular video. */
HBK_VD_API int32_t hbk_vd_decoder_for(const char* codec);

/* Opens the best video stream of a local file; cover pictures (an attached picture in a tag) do not count.
   Pictures come out at the video's own size, or, when max_width and max_height are above 0, reduced (never enlarged),
   keeping the shape, to fit inside that box.
   flags is 0 or the constants above. HBK_VD_HARDWARE asks for decoding by the graphics hardware (Direct3D 11 on Windows, VideoToolbox on macOS) where this build,
   the codec (VP9 and AV1) and the machine allow it. With a user's FFmpeg it is H.264 and HEVC, through Direct3D 11 on
   Windows and VAAPI or else NVDEC on Linux, where that FFmpeg was built with them; anything else, and any failure of it, is decoded by the processor, and
   hbk_vd_info.hardware says which. It needs a source that can seek: a stream that cannot is decoded by the processor.
   Hardware pictures are copied back to ordinary memory before they are converted.
   HBK_VD_SYSTEM_CODECS also shows H.264 and HEVC, where the system has a decoder for them; HBK_VD_HARDWARE applies to it too: Windows's decodes through
   Direct3D 11 where it can, macOS's chooses for itself and does not say, and Linux's is a user's FFmpeg, above. A video the decoder refuses is HBK_VD_NO_DECODER, found by decoding its first
   picture; in a stream that cannot seek it is found only on reading.
   cancel may be NULL. Another thread stops the open by setting it to non-zero: it takes effect at the next read, and the
   open then fails or, if it was all but done, may still succeed. Not looked at after the call returns. */
HBK_VD_API int32_t hbk_vd_open_file(const char* path, int32_t max_width, int32_t max_height, int32_t flags,
                                    const int32_t* cancel, hbk_vd_decoder** out);

/* A stream the caller reads for the decoder. The functions are called only from within hbk_vd_open_stream, hbk_vd_read
   and hbk_vd_seek, on the thread that calls those. Positions count from where the data begins. */
typedef struct hbk_vd_stream {
    void* opaque;
    /* Up to capacity bytes: returns their number, 0 at the end, negative on failure. */
    int32_t (*read)(void* opaque, uint8_t* buffer, int32_t capacity);
    /* Returns 0, or negative on failure. NULL for a stream that cannot seek. */
    int32_t (*seek)(void* opaque, int64_t position);
    int64_t length; /* in bytes, -1 unknown */
} hbk_vd_stream;

/* As hbk_vd_open_file, over a stream. The struct is copied; what opaque points to must live until the decoder is closed.
   A stream that cannot seek gives a decoder that cannot either. */
HBK_VD_API int32_t hbk_vd_open_stream(const hbk_vd_stream* stream, int32_t max_width, int32_t max_height,
                                      int32_t flags, const int32_t* cancel, hbk_vd_decoder** out);

HBK_VD_API void hbk_vd_get_info(const hbk_vd_decoder* decoder, hbk_vd_info* info);

/* Decodes the next picture, in the order they are shown. bgra is height rows of stride bytes (at least width * 4), in
   the size of hbk_vd_info; the pixels are B, G, R, A with A always 255. bgra may be NULL: the picture is decoded and
   dropped, which is cheaper, for catching up. Sets got to 1 and *time to when the picture is first shown and *duration
   to how long (0 when unknown), or got to 0 at the end. Damaged packets are skipped. Fails on an I/O error, or after 50
   damaged packets in a row, and then keeps failing until a seek. */
HBK_VD_API int32_t hbk_vd_read(hbk_vd_decoder* decoder, uint8_t* bgra, int32_t stride, int64_t* time,
                               int64_t* duration, int32_t* got);

/* The next picture read is the one shown at microsecond time: the last that starts at or before it, which is how the
   decoder gets there from the keyframe before it. A time beyond the end gives the last picture and then the end. */
HBK_VD_API int32_t hbk_vd_seek(hbk_vd_decoder* decoder, int64_t time);

/* NULL is allowed. */
HBK_VD_API void hbk_vd_close(hbk_vd_decoder* decoder);

#ifdef __cplusplus
}
#endif

#endif
