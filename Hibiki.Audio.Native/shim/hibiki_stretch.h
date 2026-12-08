/* C interface over Signalsmith Stretch. Samples are interleaved 32-bit float. */
#ifndef HIBIKI_STRETCH_H
#define HIBIKI_STRETCH_H

#include <stdint.h>

#ifdef _WIN32
#define HBK_ST_API __declspec(dllexport)
#else
#define HBK_ST_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define HBK_ST_ABI_VERSION 1

typedef struct hbk_st hbk_st;

HBK_ST_API int32_t hbk_st_abi_version(void);

/* Allocates everything the stretcher needs. NULL if that fails. */
HBK_ST_API hbk_st* hbk_st_create(int32_t channels, int32_t sample_rate);
HBK_ST_API void hbk_st_destroy(hbk_st* stretcher);

/* The calls below allocate nothing and may be used on an audio thread. One thread at a time. */

/* Frames of input needed beyond the output's position at a speed (input frames per output frame). */
HBK_ST_API int32_t hbk_st_lead(const hbk_st* stretcher, double speed);

/* Forgets earlier audio; the next output begins at the first of these frames, hbk_st_lead() of them. */
HBK_ST_API void hbk_st_prime(hbk_st* stretcher, const float* input, int32_t frames, double pitch);

/* Takes all the input and fills all the output. pitch is a frequency factor. */
HBK_ST_API void hbk_st_process(hbk_st* stretcher, const float* input, int32_t input_frames,
                               float* output, int32_t output_frames, double pitch);

#ifdef __cplusplus
}
#endif

#endif
