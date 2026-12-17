/* Exercises the decoding wrapper on WAV files it writes into the current folder, so it needs no fixtures. */
#include "hibiki_ffmpeg.h"

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
static FILE* open_utf8(const char* path)
{
    wchar_t wide[512];
    MultiByteToWideChar(CP_UTF8, 0, path, -1, wide, 512);
    return _wfopen(wide, L"wb");
}
#  define AWKWARD_NAME "hbk \xc3\xbc \xe9\x9f\xb3.wav"
#else
static FILE* open_utf8(const char* path)
{
    return fopen(path, "wb");
}
/* The colon would read as a protocol name if the path were handed to FFmpeg as it is. */
#  define AWKWARD_NAME "hbk: \xc3\xbc \xe9\x9f\xb3.wav"
#endif

#define PI 3.14159265358979323846

static int failures = 0;

#define CHECK(condition)                                                                    \
    do {                                                                                    \
        if (!(condition)) {                                                                 \
            printf("FAILED line %d: %s\n", __LINE__, #condition);                           \
            failures++;                                                                     \
        }                                                                                   \
    } while (0)

typedef int16_t (*generator)(int frame, int channel);

static int16_t ramp(int frame, int channel)
{
    int value = (int)(((int64_t)frame * 7 + channel * 1000) % 60000) - 30000;
    return (int16_t)value;
}

static int16_t loud(int frame, int channel)
{
    (void)frame;
    (void)channel;
    return 24000;
}

static int16_t sine(int frame, int channel)
{
    (void)channel;
    return (int16_t)lrint(16384.0 * sin(2 * PI * 1000.0 * frame / 44100.0));
}

static void put(FILE* file, uint32_t value, int bytes)
{
    for (int i = 0; i < bytes; i++) {
        fputc((int)((value >> (8 * i)) & 255), file);
    }
}

static void write_wav(const char* path, int channels, int rate, int frames, generator samples)
{
    const uint32_t data = (uint32_t)frames * (uint32_t)channels * 2;
    FILE* file = open_utf8(path);
    if (file == NULL) {
        printf("cannot write %s\n", path);
        exit(1);
    }
    fputs("RIFF", file);
    put(file, 36 + data, 4);
    fputs("WAVEfmt ", file);
    put(file, 16, 4);
    put(file, 1, 2); /* PCM */
    put(file, (uint32_t)channels, 2);
    put(file, (uint32_t)rate, 4);
    put(file, (uint32_t)(rate * channels * 2), 4);
    put(file, (uint32_t)(channels * 2), 2);
    put(file, 16, 2);
    fputs("data", file);
    put(file, data, 4);
    for (int frame = 0; frame < frames; frame++) {
        for (int channel = 0; channel < channels; channel++) {
            put(file, (uint16_t)samples(frame, channel), 2);
        }
    }
    fclose(file);
}

/* Reads in odd-sized pieces until the end or until capacity. Returns the frames read, or the error. */
static int read_all(hbk_ff_decoder* decoder, float* output, int capacity, int channels)
{
    int total = 0;
    while (total < capacity) {
        int32_t got = 0;
        int ask = capacity - total < 1009 ? capacity - total : 1009;
        int result = hbk_ff_read(decoder, output + (size_t)total * (size_t)channels, ask, &got);
        if (result < 0) {
            return result;
        }
        if (got == 0) {
            break;
        }
        total += got;
    }
    return total;
}

#define FRAMES 96000

static float buffer[(FRAMES + 16) * 2];

static void exact_stereo(void)
{
    static const int targets[] = { 0, 1, 100, 24000, 24001, 50000, FRAMES - 1, FRAMES, FRAMES + 5000, 3 };
    hbk_ff_decoder* decoder = NULL;
    hbk_ff_info info;
    int wrong = 0;
    int read;

    write_wav(AWKWARD_NAME, 2, 48000, FRAMES, ramp);
    CHECK(hbk_ff_open_file(AWKWARD_NAME, 48000, 2, NULL, &decoder) == 0);
    if (decoder == NULL) {
        return;
    }
    hbk_ff_get_info(decoder, &info);
    CHECK(strcmp(info.codec, "pcm_s16le") == 0);
    CHECK(info.sample_rate == 48000 && info.channels == 2 && info.bits_per_sample == 16);
    CHECK(info.length == FRAMES && info.can_seek == 1 && info.bit_rate == 48000 * 2 * 16);

    read = read_all(decoder, buffer, FRAMES + 16, 2);
    CHECK(read == FRAMES);
    for (int i = 0; i < FRAMES && read == FRAMES; i++) {
        wrong += buffer[i * 2] != ramp(i, 0) / 32768.0f || buffer[i * 2 + 1] != ramp(i, 1) / 32768.0f;
    }
    CHECK(wrong == 0);

    for (size_t t = 0; t < sizeof(targets) / sizeof(targets[0]); t++) {
        const int target = targets[t];
        const int expected = target >= FRAMES ? 0 : FRAMES - target < 100 ? FRAMES - target : 100;
        CHECK(hbk_ff_seek(decoder, target) == 0);
        read = read_all(decoder, buffer, 100, 2);
        CHECK(read == expected);
        for (int i = 0; i < expected && read == expected; i++) {
            wrong += buffer[i * 2] != ramp(target + i, 0) / 32768.0f;
        }
        if (wrong != 0) {
            printf("wrong samples after seeking to %d\n", target);
            CHECK(wrong == 0);
            wrong = 0;
        }
    }
    CHECK(hbk_ff_seek(decoder, -1) < 0);
    hbk_ff_close(decoder);
    remove(AWKWARD_NAME); /* fails quietly on Windows, where the name is not in the ANSI code page */
}

static void channels(void)
{
    hbk_ff_decoder* decoder = NULL;
    int wrong = 0;
    int read;

    write_wav("mono.wav", 1, 48000, 4800, ramp);
    CHECK(hbk_ff_open_file("mono.wav", 48000, 2, NULL, &decoder) == 0);
    if (decoder != NULL) {
        read = read_all(decoder, buffer, FRAMES, 2);
        CHECK(read == 4800);
        for (int i = 0; i < read; i++) {
            wrong += buffer[i * 2] != ramp(i, 0) / 32768.0f || buffer[i * 2 + 1] != buffer[i * 2];
        }
        CHECK(wrong == 0); /* full level on both sides */
        hbk_ff_close(decoder);
    }

    write_wav("surround.wav", 6, 48000, 4800, loud);
    CHECK(hbk_ff_open_file("surround.wav", 48000, 2, NULL, &decoder) == 0);
    if (decoder != NULL) {
        read = read_all(decoder, buffer, FRAMES, 2);
        CHECK(read == 4800);
        CHECK(read > 100 && buffer[200] > 1.2f && buffer[201] > 1.2f); /* mixed down, and not scaled to fit */
        hbk_ff_close(decoder);
    }
    remove("mono.wav");
    remove("surround.wav");
}

static void resampled(void)
{
    static float sought[2000];
    hbk_ff_decoder* decoder = NULL;
    hbk_ff_info info;
    float worst = 0;
    int read;

    write_wav("sine.wav", 1, 44100, 44100, sine);
    CHECK(hbk_ff_open_file("sine.wav", 48000, 1, NULL, &decoder) == 0);
    if (decoder == NULL) {
        return;
    }
    hbk_ff_get_info(decoder, &info);
    CHECK(info.sample_rate == 44100 && info.length == 48000);

    read = read_all(decoder, buffer, FRAMES, 1);
    CHECK(read >= 47999 && read <= 48001);
    for (int i = 100; i < read - 100; i++) {
        const float difference = fabsf(buffer[i] - (float)(0.5 * sin(2 * PI * 1000.0 * i / 48000.0)));
        worst = difference > worst ? difference : worst;
    }
    CHECK(worst < 0.005f);

    CHECK(hbk_ff_seek(decoder, 30000) == 0);
    CHECK(read_all(decoder, sought, 2000, 1) == 2000);
    worst = 0;
    for (int i = 0; i < 2000; i++) {
        const float difference = fabsf(sought[i] - buffer[30000 + i]);
        worst = difference > worst ? difference : worst;
    }
    CHECK(worst < 0.07f); /* a frame off would be 0.065 */

    hbk_ff_close(decoder);
    remove("sine.wav");
}

static void refused(void)
{
    hbk_ff_decoder* decoder = (hbk_ff_decoder*)&failures;
    char message[128] = "";
    FILE* file;
    int result;

    result = hbk_ff_open_file("there is no such file.wav", 48000, 2, NULL, &decoder);
    CHECK(result < 0 && decoder == NULL);
    hbk_ff_error_string(result, message, sizeof(message));
    CHECK(strlen(message) > 0);

    file = fopen("garbage.wav", "wb");
    CHECK(file != NULL);
    if (file != NULL) {
        for (int i = 0; i < 4000; i++) {
            fputc((i * 31) % 97, file);
        }
        fclose(file);
        CHECK(hbk_ff_open_file("garbage.wav", 48000, 2, NULL, &decoder) < 0 && decoder == NULL);
        remove("garbage.wav");
    }
    CHECK(hbk_ff_open_file("garbage.wav", 0, 2, NULL, &decoder) < 0);
    hbk_ff_close(NULL);
}

static void codecs(void)
{
    CHECK(hbk_ff_has_decoder("aac") == 1 && hbk_ff_has_decoder("flac") == 1 && hbk_ff_has_decoder("mp3") == 1);
    CHECK(hbk_ff_has_decoder("eac3") == 0 && hbk_ff_has_decoder("h264") == 0);
    CHECK(hbk_ff_has_decoder("no-such-codec") == 0 && hbk_ff_has_decoder(NULL) == 0);
}

int main(void)
{
    CHECK(hbk_ff_abi_version() == HBK_FF_ABI_VERSION);
    printf("FFmpeg %s\n", hbk_ff_ffmpeg_version());

    exact_stereo();
    channels();
    resampled();
    refused();
    codecs();

    printf(failures == 0 ? "All checks passed.\n" : "%d checks failed.\n", failures);
    return failures == 0 ? 0 : 1;
}
