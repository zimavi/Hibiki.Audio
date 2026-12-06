#define HBK_MA_BUILDING
#include "hibiki_miniaudio.h"

#include "miniaudio.h"
#include "hbk_atomic.h"

#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#else
#  include <time.h>
#endif

struct hbk_ma_context {
    ma_context context;
    int initialized;
};

struct hbk_ma_device {
    ma_device device;
    int initialized;
    hbk_ma_data_callback data_callback;
    hbk_ma_notify_callback notify_callback;
    void* user;
    ma_uint32 stop_requested;
    uint64_t buffer_ns;

    /* Written by the audio thread alone, read by anyone. */
    uint64_t last_callback_ns;
    ma_uint64 callbacks;
    ma_uint64 frames;
    ma_uint64 late_callbacks;
    ma_uint64 max_gap_ns;
    ma_uint64 max_callback_ns;
};

static uint64_t hbk_now_ns(void)
{
#if defined(_WIN32)
    static LARGE_INTEGER frequency;
    LARGE_INTEGER counter;
    if (frequency.QuadPart == 0) {
        QueryPerformanceFrequency(&frequency);
    }
    QueryPerformanceCounter(&counter);
    return (uint64_t)(counter.QuadPart / frequency.QuadPart) * 1000000000ull +
           (uint64_t)(counter.QuadPart % frequency.QuadPart) * 1000000000ull / (uint64_t)frequency.QuadPart;
#else
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000ull + (uint64_t)ts.tv_nsec;
#endif
}

static void hbk_copy_string(char* destination, size_t capacity, const char* source)
{
    size_t length = strlen(source);
    if (length >= capacity) {
        length = capacity - 1;
    }
    memcpy(destination, source, length);
    destination[length] = '\0';
}

/* ---- device ids: "<audio system>:<hex of the id's bytes, trailing zero bytes left out>" ---- */

static const char hbk_hex_digits[] = "0123456789abcdef";

static int hbk_encode_id(ma_context* context, const ma_device_id* id, char* out, size_t capacity)
{
    const unsigned char* bytes = (const unsigned char*)id;
    size_t length = sizeof(ma_device_id);
    const char* backend = ma_get_backend_name(context->backend);
    size_t prefix = strlen(backend);

    while (length > 1 && bytes[length - 1] == 0) {
        length--;
    }
    if (prefix + 1 + length * 2 + 1 > capacity) {
        return 0;
    }

    memcpy(out, backend, prefix);
    out[prefix] = ':';
    for (size_t i = 0; i < length; i++) {
        out[prefix + 1 + i * 2] = hbk_hex_digits[bytes[i] >> 4];
        out[prefix + 2 + i * 2] = hbk_hex_digits[bytes[i] & 15];
    }
    out[prefix + 1 + length * 2] = '\0';
    return 1;
}

static int hbk_hex_value(char c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

static int hbk_decode_id(ma_context* context, const char* text, ma_device_id* id)
{
    const char* backend = ma_get_backend_name(context->backend);
    size_t prefix = strlen(backend);
    size_t digits;
    unsigned char* bytes = (unsigned char*)id;

    if (strncmp(text, backend, prefix) != 0 || text[prefix] != ':') {
        return 0;
    }
    text += prefix + 1;
    digits = strlen(text);
    if (digits == 0 || digits % 2 != 0 || digits / 2 > sizeof(ma_device_id)) {
        return 0;
    }

    memset(id, 0, sizeof(*id));
    for (size_t i = 0; i < digits / 2; i++) {
        int high = hbk_hex_value(text[i * 2]);
        int low = hbk_hex_value(text[i * 2 + 1]);
        if (high < 0 || low < 0) {
            return 0;
        }
        bytes[i] = (unsigned char)(high * 16 + low);
    }
    return 1;
}

/* ---- callbacks ---- */

static void hbk_data_callback(ma_device* ma, void* output, const void* input, ma_uint32 frame_count)
{
    hbk_ma_device* device = (hbk_ma_device*)ma->pUserData;
    uint64_t start = hbk_now_ns();
    uint64_t end;
    (void)input;

    if (device->last_callback_ns != 0) {
        uint64_t gap = start - device->last_callback_ns;
        if (gap > hbk_atomic_load_64(&device->max_gap_ns)) {
            hbk_atomic_store_64(&device->max_gap_ns, gap);
        }
        if (gap > device->buffer_ns) {
            hbk_atomic_add_64(&device->late_callbacks, 1);
        }
    }
    device->last_callback_ns = start;

    device->data_callback(device->user, (float*)output, frame_count);

    end = hbk_now_ns();
    if (end - start > hbk_atomic_load_64(&device->max_callback_ns)) {
        hbk_atomic_store_64(&device->max_callback_ns, end - start);
    }
    hbk_atomic_add_64(&device->callbacks, 1);
    hbk_atomic_add_64(&device->frames, frame_count);
}

static void hbk_notification_callback(const ma_device_notification* notification)
{
    hbk_ma_device* device = (hbk_ma_device*)notification->pDevice->pUserData;
    if (device->notify_callback == NULL) {
        return;
    }

    if (notification->type == ma_device_notification_type_stopped) {
        if (hbk_atomic_load_32(&device->stop_requested) == 0) {
            device->notify_callback(device->user, HBK_MA_NOTIFY_LOST);
        }
    } else if (notification->type == ma_device_notification_type_rerouted) {
        device->notify_callback(device->user, HBK_MA_NOTIFY_REROUTED);
    }
}

/* ---- the public interface ---- */

int32_t hbk_ma_abi_version(void)
{
    return HBK_MA_ABI_VERSION;
}

const char* hbk_ma_miniaudio_version(void)
{
    return ma_version_string();
}

const char* hbk_ma_error_string(int32_t result)
{
    return ma_result_description((ma_result)result);
}

int32_t hbk_ma_context_create(int32_t use_null_backend, hbk_ma_context** out)
{
    hbk_ma_context* context;
    ma_context_config config;
    ma_backend null_only[] = { ma_backend_null };
    ma_result result;

    if (out == NULL) {
        return MA_INVALID_ARGS;
    }
    *out = NULL;

    context = (hbk_ma_context*)calloc(1, sizeof(*context));
    if (context == NULL) {
        return MA_OUT_OF_MEMORY;
    }

    config = ma_context_config_init();
    config.pulse.pApplicationName = "Hibiki Audio";

    /* Without a list, miniaudio tries every backend the build allows, in its own order. */
    result = ma_context_init(use_null_backend ? null_only : NULL, use_null_backend ? 1 : 0, &config, &context->context);
    if (result != MA_SUCCESS) {
        free(context);
        return (int32_t)result;
    }

    context->initialized = 1;
    *out = context;
    return 0;
}

void hbk_ma_context_destroy(hbk_ma_context* context)
{
    if (context == NULL) {
        return;
    }
    if (context->initialized) {
        ma_context_uninit(&context->context);
    }
    free(context);
}

int32_t hbk_ma_enumerate(hbk_ma_context* context, hbk_ma_device_entry* entries, int32_t capacity, int32_t* count)
{
    ma_device_info* devices = NULL;
    ma_uint32 total = 0;
    ma_result result;

    if (context == NULL || count == NULL || (entries == NULL && capacity > 0) || capacity < 0) {
        return MA_INVALID_ARGS;
    }

    result = ma_context_get_devices(&context->context, &devices, &total, NULL, NULL);
    if (result != MA_SUCCESS) {
        return (int32_t)result;
    }

    for (ma_uint32 i = 0; i < total && i < (ma_uint32)capacity; i++) {
        memset(&entries[i], 0, sizeof(entries[i]));
        if (!hbk_encode_id(&context->context, &devices[i].id, entries[i].id, sizeof(entries[i].id))) {
            return MA_ERROR;
        }
        hbk_copy_string(entries[i].name, sizeof(entries[i].name), devices[i].name);
        entries[i].is_default = devices[i].isDefault ? 1 : 0;
    }

    *count = (int32_t)total;
    return 0;
}

int32_t hbk_ma_device_create(hbk_ma_context* context, const hbk_ma_device_config* config, hbk_ma_device** out)
{
    hbk_ma_device* device;
    ma_device_config ma_config;
    ma_device_id id;
    ma_result result;
    ma_uint32 rate;

    if (out == NULL) {
        return MA_INVALID_ARGS;
    }
    *out = NULL;

    if (context == NULL || config == NULL || config->data_callback == NULL || config->sample_rate == 0 ||
        config->channels == 0 || config->channels > MA_MAX_CHANNELS || config->period_frames == 0 ||
        config->periods == 0) {
        return MA_INVALID_ARGS;
    }

    ma_config = ma_device_config_init(ma_device_type_playback);
    ma_config.playback.format = ma_format_f32;
    ma_config.playback.channels = config->channels;
    ma_config.sampleRate = config->sample_rate;
    ma_config.periodSizeInFrames = config->period_frames;
    ma_config.periods = config->periods;
    /* The renderer takes any callback size, so the period is only a hint and nothing needs an extra buffer. */
    ma_config.noFixedSizedCallback = MA_TRUE;
    ma_config.dataCallback = hbk_data_callback;
    ma_config.notificationCallback = hbk_notification_callback;
    ma_config.pulse.pStreamNamePlayback = "Hibiki Audio";

    if (config->device_id != NULL && config->device_id[0] != '\0') {
        if (!hbk_decode_id(&context->context, config->device_id, &id)) {
            return MA_NO_DEVICE;
        }
        ma_config.playback.pDeviceID = &id;
    }

    device = (hbk_ma_device*)calloc(1, sizeof(*device));
    if (device == NULL) {
        return MA_OUT_OF_MEMORY;
    }
    device->data_callback = config->data_callback;
    device->notify_callback = config->notify_callback;
    device->user = config->user;
    ma_config.pUserData = device;

    result = ma_device_init(&context->context, &ma_config, &device->device);
    if (result != MA_SUCCESS) {
        free(device);
        return (int32_t)result;
    }
    device->initialized = 1;

    rate = device->device.playback.internalSampleRate;
    device->buffer_ns = (uint64_t)device->device.playback.internalPeriodSizeInFrames *
                        device->device.playback.internalPeriods * 1000000000ull / (rate != 0 ? rate : 1);

    *out = device;
    return 0;
}

int32_t hbk_ma_device_start(hbk_ma_device* device)
{
    if (device == NULL) {
        return MA_INVALID_ARGS;
    }
    hbk_atomic_store_32(&device->stop_requested, 0);
    device->last_callback_ns = 0;
    return (int32_t)ma_device_start(&device->device);
}

int32_t hbk_ma_device_stop(hbk_ma_device* device)
{
    if (device == NULL) {
        return MA_INVALID_ARGS;
    }
    hbk_atomic_store_32(&device->stop_requested, 1);
    return (int32_t)ma_device_stop(&device->device);
}

void hbk_ma_device_destroy(hbk_ma_device* device)
{
    if (device == NULL) {
        return;
    }
    hbk_atomic_store_32(&device->stop_requested, 1);
    if (device->initialized) {
        ma_device_uninit(&device->device);
    }
    free(device);
}

int32_t hbk_ma_device_get_info(hbk_ma_device* device, hbk_ma_device_info* info)
{
    ma_result result;

    if (device == NULL || info == NULL) {
        return MA_INVALID_ARGS;
    }

    memset(info, 0, sizeof(*info));
    hbk_copy_string(info->backend, sizeof(info->backend), ma_get_backend_name(device->device.pContext->backend));
    result = ma_device_get_name(&device->device, ma_device_type_playback, info->name, sizeof(info->name), NULL);
    if (result != MA_SUCCESS) {
        return (int32_t)result;
    }
    info->sample_rate = device->device.playback.internalSampleRate;
    info->channels = device->device.playback.internalChannels;
    info->period_frames = device->device.playback.internalPeriodSizeInFrames;
    info->periods = device->device.playback.internalPeriods;
    return 0;
}

void hbk_ma_device_get_stats(hbk_ma_device* device, hbk_ma_device_stats* stats)
{
    if (device == NULL || stats == NULL) {
        return;
    }
    stats->callbacks = hbk_atomic_load_64(&device->callbacks);
    stats->frames = hbk_atomic_load_64(&device->frames);
    stats->late_callbacks = hbk_atomic_load_64(&device->late_callbacks);
    stats->max_gap_ns = hbk_atomic_load_64(&device->max_gap_ns);
    stats->max_callback_ns = hbk_atomic_load_64(&device->max_callback_ns);
    stats->buffer_ns = device->buffer_ns;
}
