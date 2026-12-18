/* Loads the audio wrapper (hibiki_ffmpeg) and the video wrapper (hibiki_video) into one process, each as an application
   does, on its own: they sit on two builds of FFmpeg, whose libraries have the same function names and differ only in the
   file names (-hibiki and -hbkv). Each wrapper must use its own build. Told apart by what the builds can open: the audio
   one has WAV and no WebM, the video one the reverse.
   Arguments: the audio wrapper, the video wrapper, a WebM file. Both wrappers must have their libraries beside them.
   Two more may follow: a wrapper for a user's FFmpeg (whose libraries the loader can find) and an H.264 file.
   Libraries are loaded without making their names global (RTLD_LOCAL), which is what .NET does. */
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
typedef HMODULE library;
static library open_library(const char* path)
{
    return LoadLibraryExA(path, NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
}
static void* symbol(library l, const char* name)
{
    return (void*)GetProcAddress(l, name);
}
#else
#  include <dlfcn.h>
typedef void* library;
static library open_library(const char* path)
{
    return dlopen(path, RTLD_NOW | RTLD_LOCAL);
}
static void* symbol(library l, const char* name)
{
    return dlsym(l, name);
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

static void put(FILE* file, uint32_t value, int bytes)
{
    for (int i = 0; i < bytes; i++) {
        fputc((int)((value >> (8 * i)) & 255), file);
    }
}

static void write_wav(const char* path)
{
    FILE* file = fopen(path, "wb");
    const uint32_t frames = 4410;
    fwrite("RIFF", 1, 4, file);
    put(file, 36 + frames * 2, 4);
    fwrite("WAVEfmt ", 1, 8, file);
    put(file, 16, 4);
    put(file, 1, 2);
    put(file, 1, 2);
    put(file, 44100, 4);
    put(file, 44100 * 2, 4);
    put(file, 2, 2);
    put(file, 16, 2);
    fwrite("data", 1, 4, file);
    put(file, frames * 2, 4);
    for (uint32_t i = 0; i < frames; i++) {
        put(file, (i % 100) * 100, 2);
    }
    fclose(file);
}


int main(int argc, char** argv)
{
    library audio, video;
    const char* (*audio_version)(void);
    const char* (*video_version)(void);
    int32_t (*audio_open)(const char*, int32_t, int32_t, const int32_t*, void**);
    int32_t (*audio_read)(void*, float*, int32_t, int32_t*);
    void (*audio_close)(void*);
    int32_t (*video_open)(const char*, int32_t, int32_t, int32_t, const int32_t*, void**);
    void (*video_close)(void*);
    void* decoder = NULL;
    float samples[1024];
    int32_t read = 0;

    if (argc < 4) {
        printf("usage: coexist_smoke <audio wrapper> <video wrapper> <webm file>\n");
        return 2;
    }
    audio = open_library(argv[1]);
    video = open_library(argv[2]);
    CHECK(audio != NULL);
    CHECK(video != NULL);
    if (audio == NULL || video == NULL) {
        return 1;
    }

    audio_version = (const char* (*)(void))symbol(audio, "hbk_ff_ffmpeg_version");
    video_version = (const char* (*)(void))symbol(video, "hbk_vd_ffmpeg_version");
    audio_open = (int32_t(*)(const char*, int32_t, int32_t, const int32_t*, void**))symbol(audio, "hbk_ff_open_file");
    audio_read = (int32_t(*)(void*, float*, int32_t, int32_t*))symbol(audio, "hbk_ff_read");
    audio_close = (void (*)(void*))symbol(audio, "hbk_ff_close");
    video_open = (int32_t(*)(const char*, int32_t, int32_t, int32_t, const int32_t*, void**))symbol(video, "hbk_vd_open_file");
    video_close = (void (*)(void*))symbol(video, "hbk_vd_close");
    CHECK(audio_version && video_version && audio_open && audio_read && audio_close && video_open && video_close);
    if (failures > 0) {
        return 1;
    }
    printf("audio: FFmpeg %s, video: FFmpeg %s\n", audio_version(), video_version());
    CHECK(strcmp(audio_version(), video_version()) == 0);

    write_wav("hbk-coexist.wav");

    /* The audio build reads the WAV, and cannot open the WebM. */
    CHECK(audio_open("hbk-coexist.wav", 44100, 2, NULL, &decoder) == 0);
    if (decoder != NULL) {
        CHECK(audio_read(decoder, samples, 512, &read) == 0 && read == 512);
        audio_close(decoder);
    }
    decoder = NULL;
    CHECK(audio_open(argv[3], 44100, 2, NULL, &decoder) < 0);
    CHECK(decoder == NULL);

    /* The video build reads the WebM, and cannot open the WAV. */
    CHECK(video_open(argv[3], 0, 0, 0, NULL, &decoder) == 0);
    if (decoder != NULL) {
        video_close(decoder);
    }
    decoder = NULL;
    CHECK(video_open("hbk-coexist.wav", 0, 0, 0, NULL, &decoder) < 0);
    CHECK(decoder == NULL);

    /* And the audio one still works after the video one has been used. */
    CHECK(audio_open("hbk-coexist.wav", 44100, 2, NULL, &decoder) == 0);
    if (decoder != NULL) {
        CHECK(audio_read(decoder, samples, 512, &read) == 0 && read == 512);
        audio_close(decoder);
    }
    /* A user's FFmpeg beside both: it decodes the H.264 the bundled one does not, and neither takes the other's. */
    if (argc >= 6) {
        library external = open_library(argv[4]);
        CHECK(external != NULL);
        if (external != NULL) {
            const char* (*external_version)(void) = (const char* (*)(void))symbol(external, "hbk_vd_ffmpeg_version");
            int32_t (*external_open)(const char*, int32_t, int32_t, int32_t, const int32_t*, void**) =
                (int32_t(*)(const char*, int32_t, int32_t, int32_t, const int32_t*, void**))symbol(external, "hbk_vd_open_file");
            void (*external_close)(void*) = (void (*)(void*))symbol(external, "hbk_vd_close");
            CHECK(external_version && external_open && external_close);
            if (failures == 0) {
                printf("user's: FFmpeg %s\n", external_version());
                decoder = NULL;
                CHECK(external_open(argv[5], 0, 0, 0, NULL, &decoder) == 0);
                if (decoder != NULL) {
                    external_close(decoder);
                }
                decoder = NULL;
                CHECK(video_open(argv[5], 0, 0, 0, NULL, &decoder) < 0);
                CHECK(video_open(argv[3], 0, 0, 0, NULL, &decoder) == 0);
                if (decoder != NULL) {
                    video_close(decoder);
                }
            }
        }
    }
    remove("hbk-coexist.wav");

    if (failures > 0) {
        printf("%d check(s) failed\n", failures);
        return 1;
    }
    printf("coexist_smoke: all checks passed\n");
    return 0;
}
