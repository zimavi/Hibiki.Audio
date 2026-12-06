/* Exercises the output wrapper against miniaudio's null device, so it needs no sound hardware. */
#include "hibiki_miniaudio.h"

#include <math.h>
#include <stdio.h>
#include <string.h>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
static void sleep_ms(unsigned ms) { Sleep(ms); }
#else
#  include <time.h>
static void sleep_ms(unsigned ms)
{
    struct timespec ts;
    ts.tv_sec = ms / 1000;
    ts.tv_nsec = (long)(ms % 1000) * 1000000L;
    nanosleep(&ts, NULL);
}
#endif

static int failures = 0;

#define CHECK(condition)                                                                    \
    do {                                                                                    \
        if (!(condition)) {                                                                 \
            printf("FAILED line %d: %s\n", __LINE__, #condition);                           \
            failures++;                                                                     \
        }                                                                                   \
    } while (0)

typedef struct {
    volatile uint64_t frames;
    volatile uint32_t largest_block;
    volatile int32_t notifications;
    uint32_t channels;
    double phase;
} fixture;

static void fill_sine(void* user, float* output, uint32_t frame_count)
{
    fixture* f = (fixture*)user;
    uint32_t largest = f->largest_block;
    for (uint32_t i = 0; i < frame_count; i++) {
        float sample = (float)sin(f->phase) * 0.25f;
        f->phase += 6.283185307179586 * 440.0 / 48000.0;
        for (uint32_t c = 0; c < f->channels; c++) {
            output[i * f->channels + c] = sample;
        }
    }
    if (frame_count > largest) {
        f->largest_block = frame_count;
    }
    f->frames += frame_count;
}

static void notified(void* user, int32_t kind)
{
    (void)kind;
    ((fixture*)user)->notifications++;
}

static hbk_ma_device_config config_for(fixture* f)
{
    hbk_ma_device_config config;
    memset(&config, 0, sizeof(config));
    config.sample_rate = 48000;
    config.channels = 2;
    config.period_frames = 512;
    config.periods = 3;
    config.data_callback = fill_sine;
    config.notify_callback = notified;
    config.user = f;
    return config;
}

static void fill_silence(void* user, float* output, uint32_t frame_count)
{
    fixture* f = (fixture*)user;
    memset(output, 0, (size_t)frame_count * f->channels * sizeof(float));
    f->frames += frame_count;
}

/* Opens the system's default device and plays silence on it for half a second: the real audio system, nothing
   audible. Run by hand with --real, or through ctest when the build is configured with HBK_HARDWARE_TESTS=ON. */
static int real_device(void)
{
    hbk_ma_context* context = NULL;
    hbk_ma_device* device = NULL;
    hbk_ma_device_entry entries[32];
    int32_t count = 0;
    fixture f;
    hbk_ma_device_config config;
    hbk_ma_device_info info;
    hbk_ma_device_stats stats;

    memset(&f, 0, sizeof(f));
    f.channels = 2;

    CHECK(hbk_ma_context_create(0, &context) == 0);
    if (context == NULL) {
        return 1;
    }
    CHECK(hbk_ma_enumerate(context, entries, 32, &count) == 0);
    printf("%d playback devices:\n", count);
    for (int32_t i = 0; i < count && i < 32; i++) {
        printf("  %s%s\n    id %s\n", entries[i].is_default ? "(default) " : "", entries[i].name, entries[i].id);
    }
    CHECK(count >= 1);

    config = config_for(&f);
    config.data_callback = fill_silence;
    CHECK(hbk_ma_device_create(context, &config, &device) == 0);
    if (device != NULL) {
        CHECK(hbk_ma_device_get_info(device, &info) == 0);
        printf("opened: %s, %s, %u Hz, %u channels, %u frames x %u periods\n", info.backend, info.name,
               info.sample_rate, info.channels, info.period_frames, info.periods);
        CHECK(hbk_ma_device_start(device) == 0);
        sleep_ms(500);
        CHECK(hbk_ma_device_stop(device) == 0);
        hbk_ma_device_get_stats(device, &stats);
        printf("%llu callbacks, %llu frames, %llu late, largest gap %.2f ms, longest callback %.3f ms, buffer %.2f ms\n",
               (unsigned long long)stats.callbacks, (unsigned long long)stats.frames,
               (unsigned long long)stats.late_callbacks, (double)stats.max_gap_ns / 1e6,
               (double)stats.max_callback_ns / 1e6, (double)stats.buffer_ns / 1e6);
        CHECK(stats.callbacks > 5);
        CHECK(stats.frames > 12000 && stats.frames < 36000);
        hbk_ma_device_destroy(device);
    }
    hbk_ma_context_destroy(context);

    printf(failures == 0 ? "real device: all checks passed\n" : "real device: %d checks failed\n", failures);
    return failures == 0 ? 0 : 1;
}

int main(int argc, char** argv)
{
    hbk_ma_context* context = NULL;
    hbk_ma_device* device = NULL;
    hbk_ma_device_entry entries[8];
    int32_t count = 0;
    fixture f;
    hbk_ma_device_config config;
    hbk_ma_device_info info;
    hbk_ma_device_stats stats;
    char id[HBK_MA_ID_CAPACITY];

    if (argc > 1 && strcmp(argv[1], "--real") == 0) {
        return real_device();
    }

    memset(&f, 0, sizeof(f));
    f.channels = 2;

    CHECK(hbk_ma_abi_version() == HBK_MA_ABI_VERSION);
    CHECK(strcmp(hbk_ma_miniaudio_version(), "0.11.26") == 0);
    CHECK(strlen(hbk_ma_error_string(-1)) > 0);

    CHECK(hbk_ma_context_create(1, &context) == 0 && context != NULL);

    /* The null backend offers one device, and it is the default. */
    CHECK(hbk_ma_enumerate(context, entries, 8, &count) == 0);
    CHECK(count >= 1);
    CHECK(entries[0].is_default == 1);
    CHECK(strncmp(entries[0].id, "Null:", 5) == 0);
    CHECK(strlen(entries[0].name) > 0);
    CHECK(hbk_ma_enumerate(context, NULL, 0, &count) == 0 && count >= 1); /* asking for the count alone */
    memcpy(id, entries[0].id, sizeof(id));

    /* Bad requests fail cleanly. */
    config = config_for(&f);
    config.channels = 0;
    CHECK(hbk_ma_device_create(context, &config, &device) != 0 && device == NULL);
    config = config_for(&f);
    config.data_callback = NULL;
    CHECK(hbk_ma_device_create(context, &config, &device) != 0 && device == NULL);
    config = config_for(&f);
    config.device_id = "WASAPI:00";
    CHECK(hbk_ma_device_create(context, &config, &device) != 0 && device == NULL);
    config.device_id = "Null:zz";
    CHECK(hbk_ma_device_create(context, &config, &device) != 0 && device == NULL);

    /* A device made from the id and from the default behave the same: it plays, in real time, in whole callbacks. */
    config = config_for(&f);
    config.device_id = id;
    CHECK(hbk_ma_device_create(context, &config, &device) == 0 && device != NULL);
    CHECK(hbk_ma_device_get_info(device, &info) == 0);
    CHECK(strcmp(info.backend, "Null") == 0);
    CHECK(info.channels >= 1 && info.sample_rate > 0 && info.period_frames > 0 && info.periods > 0);

    CHECK(f.frames == 0); /* made stopped */
    CHECK(hbk_ma_device_start(device) == 0);
    sleep_ms(500);
    CHECK(hbk_ma_device_stop(device) == 0);

    {
        uint64_t after_stop = f.frames;
        hbk_ma_device_get_stats(device, &stats);
        /* 0.5 s of audio at 48 kHz is 24000 frames; real time, with generous bounds for a loaded machine. */
        CHECK(stats.frames == after_stop);
        CHECK(stats.frames > 6000 && stats.frames < 36000);
        CHECK(stats.callbacks > 1);
        CHECK(stats.buffer_ns > 0);
        CHECK(stats.max_gap_ns > 0);
        CHECK(f.largest_block > 0);

        sleep_ms(100);
        CHECK(f.frames == after_stop); /* nothing runs after stop returned */
    }
    CHECK(f.notifications == 0); /* a stop that was asked for is not a loss */

    /* It starts again, and destroying a started device is fine. */
    CHECK(hbk_ma_device_start(device) == 0);
    sleep_ms(100);
    hbk_ma_device_destroy(device);
    {
        uint64_t after_destroy = f.frames;
        sleep_ms(100);
        CHECK(f.frames == after_destroy);
    }
    CHECK(f.notifications == 0);

    /* The default device (no id) works too. */
    config = config_for(&f);
    CHECK(hbk_ma_device_create(context, &config, &device) == 0);
    hbk_ma_device_destroy(device);

    hbk_ma_device_destroy(NULL);
    hbk_ma_context_destroy(context);
    hbk_ma_context_destroy(NULL);

    if (failures == 0) {
        printf("miniaudio_smoke: all checks passed\n");
        return 0;
    }
    printf("miniaudio_smoke: %d checks failed\n", failures);
    return 1;
}
