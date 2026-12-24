/*
 * The operating system's own video decoders, for the codecs Hibiki's FFmpeg does not include (H.264 and HEVC). It is
 * used in the place of an FFmpeg decoder and behaves like one: a packet goes in when receive asks for more, pictures
 * come out in the order they are shown, a NULL packet says there is no more input. Windows has it (Media Foundation,
 * hbk_system_mf.c) and macOS (VideoToolbox, hbk_system_vt.c); Linux has none.
 */
#ifndef HBK_SYSTEM_H
#define HBK_SYSTEM_H

#include <libavcodec/avcodec.h>

typedef struct hbk_system hbk_system;

#if (defined(_WIN32) || defined(__APPLE__)) && !defined(HBK_VD_EXTERNAL)

/* Whether the system has a decoder for the codec. A decoder found may still refuse a particular video. */
int hbk_system_has(enum AVCodecID id);

/* time_base is the unit of the packets' time stamps, and of the pictures'. hardware asks for the graphics card (Windows;
   macOS chooses for itself): where there is none to be had, the processor decodes. */
int hbk_system_open(const AVCodecParameters* parameters, AVRational time_base, int hardware, hbk_system** out);

/* Whether a picture so far came out of the graphics card, where that can be told (Windows). */
int hbk_system_hardware(const hbk_system* system);

/* 0 or a negative FFmpeg error. The packet's data may be taken, as avcodec_send_packet does not: unref it afterwards. */
int hbk_system_send(hbk_system* system, AVPacket* packet);

/* 0 with a picture, AVERROR(EAGAIN) for more input, AVERROR_EOF, or an error. */
int hbk_system_receive(hbk_system* system, AVFrame* frame);

void hbk_system_flush(hbk_system* system);

/* NULL, and a pointer to NULL, are allowed. */
void hbk_system_close(hbk_system** system);

#else

static inline int hbk_system_has(enum AVCodecID id) { (void)id; return 0; }

static inline int hbk_system_open(const AVCodecParameters* parameters, AVRational time_base, int hardware,
                                  hbk_system** out)
{
    (void)parameters;
    (void)time_base;
    (void)hardware;
    (void)out;
    return AVERROR_DECODER_NOT_FOUND;
}

static inline int hbk_system_hardware(const hbk_system* system) { (void)system; return 0; }

static inline int hbk_system_send(hbk_system* system, AVPacket* packet)
{
    (void)system;
    (void)packet;
    return AVERROR_BUG;
}

static inline int hbk_system_receive(hbk_system* system, AVFrame* frame)
{
    (void)system;
    (void)frame;
    return AVERROR_BUG;
}

static inline void hbk_system_flush(hbk_system* system) { (void)system; }

static inline void hbk_system_close(hbk_system** system) { (void)system; }

#endif

#endif
