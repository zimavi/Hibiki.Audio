/*
 * Hibiki Audio: the output half of the native layer, a small flat C interface over miniaudio.
 * Only playback is wrapped. Nothing here exposes a miniaudio type. Strings are UTF-8.
 * Every function that can fail returns 0 on success and a negative miniaudio result code otherwise;
 * hbk_ma_error_string turns it into text.
 */
#ifndef HIBIKI_MINIAUDIO_H
#define HIBIKI_MINIAUDIO_H

#include <stdint.h>

#if defined(_WIN32)
#  if defined(HBK_MA_BUILDING)
#    define HBK_MA_API __declspec(dllexport)
#  else
#    define HBK_MA_API __declspec(dllimport)
#  endif
#else
#  define HBK_MA_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Changes whenever anything below changes incompatibly. The managed side refuses a library that disagrees. */
#define HBK_MA_ABI_VERSION 1

#define HBK_MA_ID_CAPACITY 640
#define HBK_MA_NAME_CAPACITY 256

typedef struct hbk_ma_context hbk_ma_context;
typedef struct hbk_ma_device hbk_ma_device;

/* One playback device of the context's audio system. */
typedef struct hbk_ma_device_entry {
    /* "<audio system>:<hex>", the same for the same device across runs. */
    char id[HBK_MA_ID_CAPACITY];
    char name[HBK_MA_NAME_CAPACITY];
    int32_t is_default;
} hbk_ma_device_entry;

/* Called on the device's audio thread to fill output (frame_count frames of interleaved float32).
   Must not throw or block. */
typedef void (*hbk_ma_data_callback)(void* user, float* output, uint32_t frame_count);

enum {
    /* The device stopped without hbk_ma_device_stop being called: unplugged, or its system went away. */
    HBK_MA_NOTIFY_LOST = 1,
    /* The system moved the stream to another device (the default changed). Playback goes on. */
    HBK_MA_NOTIFY_REROUTED = 2
};

/* Called on an audio system thread. Must not block, and must not call back into this library. */
typedef void (*hbk_ma_notify_callback)(void* user, int32_t kind);

typedef struct hbk_ma_device_config {
    /* An id from hbk_ma_enumerate; NULL or "" for the system default. */
    const char* device_id;
    uint32_t sample_rate;
    uint32_t channels;
    /* Preferred callback size and number of such periods in the device buffer. Hints: the system may differ. */
    uint32_t period_frames;
    uint32_t periods;
    hbk_ma_data_callback data_callback;
    hbk_ma_notify_callback notify_callback; /* may be NULL */
    void* user;
} hbk_ma_device_config;

/* What the device ended up with. */
typedef struct hbk_ma_device_info {
    char backend[32];
    char name[HBK_MA_NAME_CAPACITY];
    uint32_t sample_rate;
    uint32_t channels;
    uint32_t period_frames;
    uint32_t periods;
} hbk_ma_device_info;

/* Since the device was created. The gap is the time between the starts of two callbacks; a callback is late when
   the gap exceeds the whole device buffer, which means the device ran out of audio. */
typedef struct hbk_ma_device_stats {
    uint64_t callbacks;
    uint64_t frames;
    uint64_t late_callbacks;
    uint64_t max_gap_ns;
    uint64_t max_callback_ns;
    uint64_t buffer_ns;
} hbk_ma_device_stats;

HBK_MA_API int32_t hbk_ma_abi_version(void);

/* The version of miniaudio inside, e.g. "0.11.26". */
HBK_MA_API const char* hbk_ma_miniaudio_version(void);

HBK_MA_API const char* hbk_ma_error_string(int32_t result);

/* use_null_backend != 0: a device that plays to nowhere in real time, for tests. Otherwise the platform's audio
   systems, in the order of the build's allowed list. */
HBK_MA_API int32_t hbk_ma_context_create(int32_t use_null_backend, hbk_ma_context** out);

/* Every device made from the context must have been destroyed first. NULL is allowed. */
HBK_MA_API void hbk_ma_context_destroy(hbk_ma_context* context);

/* Fills up to capacity entries with the devices connected now and sets count to the total, which can be larger. */
HBK_MA_API int32_t hbk_ma_enumerate(hbk_ma_context* context, hbk_ma_device_entry* entries, int32_t capacity,
                                    int32_t* count);

/* The device is made stopped. */
HBK_MA_API int32_t hbk_ma_device_create(hbk_ma_context* context, const hbk_ma_device_config* config,
                                        hbk_ma_device** out);

HBK_MA_API int32_t hbk_ma_device_start(hbk_ma_device* device);

/* Returns once no callback is running or will run. */
HBK_MA_API int32_t hbk_ma_device_stop(hbk_ma_device* device);

/* Stops the device if needed; no callback runs after it returns. NULL is allowed. */
HBK_MA_API void hbk_ma_device_destroy(hbk_ma_device* device);

HBK_MA_API int32_t hbk_ma_device_get_info(hbk_ma_device* device, hbk_ma_device_info* info);

HBK_MA_API void hbk_ma_device_get_stats(hbk_ma_device* device, hbk_ma_device_stats* stats);

#ifdef __cplusplus
}
#endif

#endif
