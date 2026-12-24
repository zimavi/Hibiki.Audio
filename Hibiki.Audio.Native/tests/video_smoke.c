/* Exercises the video wrapper on the clips in tests/fixtures/video (see make-fixtures.sh there). Each is red for the
   first half second and blue for the second, ten pictures at ten a second. Run with the folder as the argument. */
#include "hibiki_video.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CHECK(condition)                                                                    \
    do {                                                                                    \
        if (!(condition)) {                                                                 \
            printf("FAILED line %d: %s\n", __LINE__, #condition);                           \
            failures++;                                                                     \
        }                                                                                   \
    } while (0)

static int failures = 0;
static const char* folder;

static void path_of(char* buffer, size_t capacity, const char* name)
{
    snprintf(buffer, capacity, "%s/%s", folder, name);
}

typedef struct picture {
    uint8_t* pixels;
    int32_t width, height, stride;
    int64_t time, duration;
} picture;

static int close_to(int value, int expected, int tolerance)
{
    return abs(value - expected) <= tolerance;
}

/* The middle of the picture is red or blue, whatever the codec did to it; A is always 255. */
static int is_colour(const picture* p, int red, int blue, int tolerance)
{
    const uint8_t* pixel = p->pixels + (size_t)(p->height / 2) * (size_t)p->stride + (size_t)(p->width / 2) * 4;
    const int b = pixel[0], g = pixel[1], r = pixel[2], a = pixel[3];
    return a == 255 && close_to(g, 0, tolerance) && close_to(r, red ? 255 : 0, tolerance) &&
           close_to(b, blue ? 255 : 0, tolerance);
}

static int is_red(const picture* p) { return is_colour(p, 1, 0, 40); }
static int is_blue(const picture* p) { return is_colour(p, 0, 1, 40); }

static void alloc_picture(picture* p, const hbk_vd_info* info)
{
    p->width = info->width;
    p->height = info->height;
    p->stride = info->width * 4 + 16; /* more than needed, to see that the stride is used */
    p->pixels = calloc((size_t)p->stride, (size_t)p->height);
}

static int read_picture(hbk_vd_decoder* d, picture* p)
{
    int32_t got = 0;
    const int32_t result = hbk_vd_read(d, p->pixels, p->stride, &p->time, &p->duration, &got);
    return result < 0 ? result : got ? 1 : 0;
}

/* Reads to the end, checking each picture: red before half a second, blue after, times in order, a tenth of a second each. */
static void check_whole_clip(const char* name, const char* codec, int32_t width, int32_t height, int32_t flags)
{
    char path[512];
    hbk_vd_decoder* d = NULL;
    hbk_vd_info info;
    picture p;
    int count = 0;
    int64_t previous = -1;
    int result;

    path_of(path, sizeof path, name);
    result = hbk_vd_open_file(path, 0, 0, flags, NULL, &d);
    if (result < 0) {
        char message[128];
        hbk_vd_error_string(result, message, sizeof message);
        printf("FAILED to open %s: %s\n", name, message);
        failures++;
        return;
    }
    hbk_vd_get_info(d, &info);
    printf("%s: %s %dx%d, %d/%d fps, %lld us, seek %d, %s\n", name, info.codec, (int)info.width, (int)info.height,
           (int)info.frame_rate_num, (int)info.frame_rate_den, (long long)info.duration, (int)info.can_seek,
           info.hardware ? "by the hardware" : "by the processor");
    CHECK(strcmp(info.codec, codec) == 0);
    CHECK((flags & HBK_VD_HARDWARE) != 0 || !info.hardware);
    CHECK(info.width == width && info.height == height && info.source_width == width && info.source_height == height);
    CHECK(info.frame_rate_num == 10 && info.frame_rate_den == 1);
    CHECK(info.pixel_aspect_num == 1 && info.pixel_aspect_den == 1);
    CHECK(info.can_seek == 1);
    CHECK(info.duration > 900000 && info.duration < 1200000);

    alloc_picture(&p, &info);
    while ((result = read_picture(d, &p)) == 1) {
        CHECK(p.time > previous);
        CHECK(p.time == count * 100000);
        CHECK(p.duration == 100000);
        if (count < 5) {
            CHECK(is_red(&p));
        } else {
            CHECK(is_blue(&p));
        }
        previous = p.time;
        count++;
    }
    CHECK(result == 0);
    CHECK(count == 10);
    free(p.pixels);
    hbk_vd_close(d);
}

static void check_seeking(const char* name, int32_t flags)
{
    char path[512];
    hbk_vd_decoder* d = NULL;
    hbk_vd_info info;
    picture p;

    path_of(path, sizeof path, name);
    CHECK(hbk_vd_open_file(path, 0, 0, flags, NULL, &d) == 0);
    if (d == NULL) {
        return;
    }
    hbk_vd_get_info(d, &info);
    alloc_picture(&p, &info);

    /* Forward, to the middle of a picture: the one that is shown then. */
    CHECK(hbk_vd_seek(d, 750000) == 0);
    CHECK(read_picture(d, &p) == 1);
    CHECK(p.time == 700000 && is_blue(&p));
    CHECK(read_picture(d, &p) == 1 && p.time == 800000);

    /* Exactly on a picture, then back to the start, which is red again. */
    CHECK(hbk_vd_seek(d, 500000) == 0);
    CHECK(read_picture(d, &p) == 1 && p.time == 500000 && is_blue(&p));
    CHECK(hbk_vd_seek(d, 0) == 0);
    CHECK(read_picture(d, &p) == 1 && p.time == 0 && is_red(&p));
    CHECK(read_picture(d, &p) == 1 && p.time == 100000);

    /* Passing a picture without converting it. */
    CHECK(hbk_vd_seek(d, 300000) == 0);
    {
        int64_t time = 0, duration = 0;
        int32_t got = 0;
        CHECK(hbk_vd_read(d, NULL, 0, &time, &duration, &got) == 0 && got == 1 && time == 300000);
    }
    CHECK(read_picture(d, &p) == 1 && p.time == 400000 && is_red(&p));

    /* Beyond the end the last picture is the one shown, and then there is no more; seeking again works. */
    CHECK(hbk_vd_seek(d, 60 * 1000000LL) == 0);
    CHECK(read_picture(d, &p) == 1 && p.time == 900000 && is_blue(&p));
    CHECK(read_picture(d, &p) == 0);
    CHECK(read_picture(d, &p) == 0);
    CHECK(hbk_vd_seek(d, 200000) == 0);
    CHECK(read_picture(d, &p) == 1 && p.time == 200000 && is_red(&p));

    CHECK(hbk_vd_seek(d, -1) < 0);
    free(p.pixels);
    hbk_vd_close(d);
}

static void check_size_limit(void)
{
    char path[512];
    hbk_vd_decoder* d = NULL;
    hbk_vd_info info;
    picture p;

    path_of(path, sizeof path, "vp9.webm");

    /* 96x64 into a box of 48 by 48: the width limits. */
    CHECK(hbk_vd_open_file(path, 48, 48, 0, NULL, &d) == 0);
    hbk_vd_get_info(d, &info);
    CHECK(info.width == 48 && info.height == 32 && info.source_width == 96 && info.source_height == 64);
    alloc_picture(&p, &info);
    CHECK(read_picture(d, &p) == 1 && is_red(&p));
    free(p.pixels);
    hbk_vd_close(d);

    /* 96x64 into 200 by 32: the height limits. A box larger than the video never enlarges it. */
    CHECK(hbk_vd_open_file(path, 200, 32, 0, NULL, &d) == 0);
    hbk_vd_get_info(d, &info);
    CHECK(info.width == 48 && info.height == 32);
    hbk_vd_close(d);
    CHECK(hbk_vd_open_file(path, 1000, 1000, 0, NULL, &d) == 0);
    hbk_vd_get_info(d, &info);
    CHECK(info.width == 96 && info.height == 64);
    hbk_vd_close(d);
}

/* Without a tag for the colours, 720 lines or more is BT.709, which the clip was made in. */
static void check_untagged_colours(void)
{
    char path[512];
    hbk_vd_decoder* d = NULL;
    hbk_vd_info info;
    picture p;

    path_of(path, sizeof path, "vp9-hd.webm");
    CHECK(hbk_vd_open_file(path, 320, 180, 0, NULL, &d) == 0);
    hbk_vd_get_info(d, &info);
    CHECK(info.source_width == 1280 && info.source_height == 720 && info.width == 320 && info.height == 180);
    alloc_picture(&p, &info);
    /* Tight: read as BT.601 this red comes out about 20 short. */
    CHECK(read_picture(d, &p) == 1 && is_colour(&p, 1, 0, 12));
    free(p.pixels);
    hbk_vd_close(d);
}

/* Asking for the hardware gives the same pictures whether the machine has it for the clip or not. What it did is only
   told, as the machines the tests run on differ. */
static void check_hardware(void)
{
    static const struct { const char* name; const char* codec; } hd[] = { { "vp9-hd.webm", "vp9" }, { "av1-hd.mkv", "av1" } };

    for (size_t i = 0; i < sizeof hd / sizeof hd[0]; i++) {
        char path[512];
        hbk_vd_decoder* d = NULL;
        hbk_vd_info info;
        picture p;

        path_of(path, sizeof path, hd[i].name);
        CHECK(hbk_vd_open_file(path, 0, 0, 1, NULL, &d) == 0);
        if (d == NULL) {
            continue;
        }
        hbk_vd_get_info(d, &info);
        printf("%s: %s %dx%d %s\n", hd[i].name, info.codec, (int)info.width, (int)info.height,
               info.hardware ? "by the hardware" : "by the processor");
        CHECK(strcmp(info.codec, hd[i].codec) == 0 && info.width == 1280 && info.height == 720);
        alloc_picture(&p, &info);
        CHECK(read_picture(d, &p) == 1 && p.time == 0 && is_colour(&p, 1, 0, 12));
        CHECK(read_picture(d, &p) == 1 && p.time == 200000 && is_colour(&p, 1, 0, 12));
        CHECK(read_picture(d, &p) == 0);
        CHECK(hbk_vd_seek(d, 250000) == 0 && read_picture(d, &p) == 1 && p.time == 200000);
        free(p.pixels);
        hbk_vd_close(d);
    }
}

/* The system's decoder gives the same first picture, all over, with the hardware as without: the two pad 180 lines
   differently, and a plane taken from the wrong place would show at the edges. */
static void check_same_picture(const char* name)
{
    char path[512];
    picture p[2];
    int filled = 0;

    path_of(path, sizeof path, name);
    for (int i = 0; i < 2; i++) {
        hbk_vd_decoder* d = NULL;
        hbk_vd_info info;

        CHECK(hbk_vd_open_file(path, 0, 0, HBK_VD_SYSTEM_CODECS | (i ? HBK_VD_HARDWARE : 0), NULL, &d) == 0);
        if (d == NULL) {
            break;
        }
        hbk_vd_get_info(d, &info);
        if (i) {
            printf("%s: %s\n", name, info.hardware ? "by the hardware" : "by the processor");
        }
        alloc_picture(&p[i], &info);
        filled++;
        CHECK(read_picture(d, &p[i]) == 1);
        hbk_vd_close(d);
    }
    if (filled == 2) {
        const size_t size = (size_t)320 * 180 * 4;
        size_t differing = 0;

        for (size_t at = 0; at < size; at++) {
            differing += abs((int)p[0].pixels[at] - (int)p[1].pixels[at]) > 12;
        }
        CHECK(differing < size / 100);
    }
    for (int i = 0; i < filled; i++) {
        free(p[i].pixels);
    }
}

/* H.264 and HEVC are the system's to decode: nothing without asking for it, and nothing where it has no decoder. */
static void check_system_codec(const char* name, const char* codec)
{
    char path[512];
    hbk_vd_decoder* d = NULL;
    const int32_t who = hbk_vd_decoder_for(codec);

    path_of(path, sizeof path, name);
    CHECK(who != HBK_VD_DECODER_BUNDLED);
    CHECK(hbk_vd_open_file(path, 0, 0, 0, NULL, &d) == HBK_VD_NO_DECODER);
    if (who != HBK_VD_DECODER_SYSTEM) {
        printf("%s: the system has no decoder, not tested\n", name);
        CHECK(hbk_vd_open_file(path, 0, 0, HBK_VD_SYSTEM_CODECS, NULL, &d) == HBK_VD_NO_DECODER);
        return;
    }
    check_whole_clip(name, codec, 320, 180, HBK_VD_SYSTEM_CODECS);
    check_seeking(name, HBK_VD_SYSTEM_CODECS);
    /* The same with the graphics hardware asked for, whether or not there is any. */
    check_whole_clip(name, codec, 320, 180, HBK_VD_SYSTEM_CODECS | HBK_VD_HARDWARE);
    check_seeking(name, HBK_VD_SYSTEM_CODECS | HBK_VD_HARDWARE);
    check_same_picture(name);
}

static void check_no_video_file(void)
{
    char path[512];
    hbk_vd_decoder* d = NULL;

    path_of(path, sizeof path, "cover-art.m4a");
    CHECK(hbk_vd_open_file(path, 0, 0, 0, NULL, &d) == HBK_VD_NO_VIDEO);
    CHECK(d == NULL);
}

/* A file with only sound and a cover picture has no video; neither has a file of another kind. */
static void check_no_video(void)
{
    char path[512];
    hbk_vd_decoder* d = NULL;

    path_of(path, sizeof path, "cover-art.m4a");
    CHECK(hbk_vd_open_file(path, 0, 0, 0, NULL, &d) == HBK_VD_NO_VIDEO);
    CHECK(d == NULL);

    /* A video this build cannot decode (H.264) is not some other failure, and not "no video" either: a user's FFmpeg is
       only worth loading for it. */
    path_of(path, sizeof path, "h264.mp4");
    CHECK(hbk_vd_open_file(path, 0, 0, 0, NULL, &d) == HBK_VD_NO_DECODER);
    CHECK(d == NULL);

    path_of(path, sizeof path, "make-fixtures.sh");
    CHECK(hbk_vd_open_file(path, 0, 0, 0, NULL, &d) < 0);
    CHECK(d == NULL);

    CHECK(hbk_vd_open_file("does-not-exist.webm", 0, 0, 0, NULL, &d) < 0);
    CHECK(hbk_vd_open_file(NULL, 0, 0, 0, NULL, &d) < 0);
    CHECK(hbk_vd_open_file(path, -1, 0, 0, NULL, &d) < 0);
}

typedef struct reader {
    FILE* file;
    int allow_seek;
} reader;

static int32_t reader_read(void* opaque, uint8_t* buffer, int32_t capacity)
{
    return (int32_t)fread(buffer, 1, (size_t)capacity, ((reader*)opaque)->file);
}

static int32_t reader_seek(void* opaque, int64_t position)
{
    return fseek(((reader*)opaque)->file, (long)position, SEEK_SET) == 0 ? 0 : -1;
}

static void check_stream(int seekable)
{
    char path[512];
    reader r;
    hbk_vd_stream stream;
    hbk_vd_decoder* d = NULL;
    hbk_vd_info info;
    picture p;
    int count = 0;
    long length;

    path_of(path, sizeof path, "vp9-audio.mp4");
    r.file = fopen(path, "rb");
    CHECK(r.file != NULL);
    if (r.file == NULL) {
        return;
    }
    fseek(r.file, 0, SEEK_END);
    length = ftell(r.file);
    fseek(r.file, 0, SEEK_SET);
    stream.opaque = &r;
    stream.read = reader_read;
    stream.seek = seekable ? reader_seek : NULL;
    stream.length = length;

    /* A one-way stream cannot give an MP4 whose index is at the end, which this one's is not (made with faststart). */
    /* The hardware is asked for, and a stream that cannot seek is the processor's whatever is asked. */
    CHECK(hbk_vd_open_stream(&stream, 0, 0, 1, NULL, &d) == 0);
    if (d != NULL) {
        hbk_vd_get_info(d, &info);
        CHECK(info.can_seek == seekable);
        CHECK(seekable || !info.hardware);
        alloc_picture(&p, &info);
        while (read_picture(d, &p) == 1) {
            count++;
        }
        CHECK(count == 10);
        if (seekable) {
            CHECK(hbk_vd_seek(d, 600000) == 0 && read_picture(d, &p) == 1 && p.time == 600000 && is_blue(&p));
        } else {
            CHECK(hbk_vd_seek(d, 0) < 0);
        }
        free(p.pixels);
        hbk_vd_close(d);
    }
    fclose(r.file);
}

static void check_cancel(void)
{
    char path[512];
    hbk_vd_decoder* d = NULL;
    int32_t cancel = 1;

    path_of(path, sizeof path, "vp9.webm");
    CHECK(hbk_vd_open_file(path, 0, 0, 0, &cancel, &d) < 0);
    CHECK(d == NULL);
}

/* Half a file: opens if the start is there, and reading ends or fails, but never crashes. */
static void check_truncated(void)
{
    char path[512];
    char cut[512];
    FILE* in;
    FILE* out;
    uint8_t* data;
    long length;
    hbk_vd_decoder* d = NULL;

    path_of(path, sizeof path, "vp9.webm");
    in = fopen(path, "rb");
    CHECK(in != NULL);
    if (in == NULL) {
        return;
    }
    fseek(in, 0, SEEK_END);
    length = ftell(in);
    fseek(in, 0, SEEK_SET);
    data = malloc((size_t)length);
    CHECK(fread(data, 1, (size_t)length, in) == (size_t)length);
    fclose(in);

    snprintf(cut, sizeof cut, "hbk-truncated.webm");
    out = fopen(cut, "wb");
    fwrite(data, 1, (size_t)length / 2, out);
    fclose(out);
    free(data);

    if (hbk_vd_open_file(cut, 0, 0, 0, NULL, &d) == 0) {
        hbk_vd_info info;
        picture p;
        int result;
        int count = 0;

        hbk_vd_get_info(d, &info);
        alloc_picture(&p, &info);
        while ((result = read_picture(d, &p)) == 1) {
            count++;
        }
        CHECK(result <= 0);
        CHECK(count < 10);
        free(p.pixels);
        hbk_vd_close(d);
    }
    remove(cut);
}

/* A playlist would have FFmpeg open whatever it names: the wrapper for a user's FFmpeg takes containers only. */
static void check_playlist_refused(void)
{
    hbk_vd_decoder* d = NULL;
    FILE* list = fopen("hbk-playlist.ffconcat", "w");

    CHECK(list != NULL);
    if (list == NULL) {
        return;
    }
    fprintf(list, "ffconcat version 1.0\nfile '%s/h264.mp4'\n", folder);
    fclose(list);
    CHECK(hbk_vd_open_file("hbk-playlist.ffconcat", 0, 0, 0, NULL, &d) < 0);
    CHECK(d == NULL);
    remove("hbk-playlist.ffconcat");
}

/* The wrapper for a user's FFmpeg: H.264 and HEVC, and nothing Hibiki's own build decodes. */
static int check_external(void)
{
    static const struct { const char* name; const char* codec; } clips[] = {
        { "h264-bframes.mp4", "h264" }, { "hevc.mp4", "hevc" }
    };
    char path[512];
    hbk_vd_decoder* d = NULL;

    CHECK(hbk_vd_decoder_for("h264") == HBK_VD_DECODER_SYSTEM);
    CHECK(hbk_vd_decoder_for("hevc") == HBK_VD_DECODER_SYSTEM);
    CHECK(hbk_vd_decoder_for("vp9") == HBK_VD_DECODER_NONE);
    for (size_t i = 0; i < sizeof clips / sizeof clips[0]; i++) {
        check_whole_clip(clips[i].name, clips[i].codec, 320, 180, 0);
        check_seeking(clips[i].name, 0);
        /* The same pictures whether the FFmpeg and the machine have hardware for them or not. */
        check_whole_clip(clips[i].name, clips[i].codec, 320, 180, HBK_VD_HARDWARE);
        check_seeking(clips[i].name, HBK_VD_HARDWARE);
    }
    path_of(path, sizeof path, "vp9.webm");
    CHECK(hbk_vd_open_file(path, 0, 0, 0, NULL, &d) == HBK_VD_NO_VIDEO);
    /* 10-bit is a processor's work to FFmpeg, which the operating systems' decoders cannot do. (That clip is all red.) */
    path_of(path, sizeof path, "h264-10bit.mp4");
    CHECK(hbk_vd_open_file(path, 0, 0, 0, NULL, &d) == 0);
    hbk_vd_close(d);
    check_no_video_file();
    check_playlist_refused();

    if (failures > 0) {
        printf("%d check(s) failed\n", failures);
        return 1;
    }
    printf("video_smoke (a user's FFmpeg): all checks passed\n");
    return 0;
}

int main(int argc, char** argv)
{
    char version[64];

    if (argc < 2) {
        printf("usage: video_smoke <fixtures folder>\n");
        return 2;
    }
    folder = argv[1];

    CHECK(hbk_vd_abi_version() == HBK_VD_ABI_VERSION);
    CHECK(strlen(hbk_vd_ffmpeg_version()) > 0);
    hbk_vd_error_string(HBK_VD_NO_VIDEO, version, sizeof version);
    printf("FFmpeg %s; no video is \"%s\"\n", hbk_vd_ffmpeg_version(), version);
    if (argc > 2 && strcmp(argv[2], "external") == 0) {
        return check_external();
    }

    check_whole_clip("vp8.webm", "vp8", 96, 64, 0);
    check_whole_clip("vp9.webm", "vp9", 96, 64, 0);
    check_whole_clip("av1.mkv", "av1", 96, 64, 0);
    check_whole_clip("theora.ogv", "theora", 96, 64, 0);
    check_whole_clip("vp9-audio.mp4", "vp9", 96, 64, 0);
    /* Small as they are, the hardware may well refuse them: then the processor does it, with the same result. */
    check_whole_clip("vp9.webm", "vp9", 96, 64, 1);
    check_whole_clip("av1.mkv", "av1", 96, 64, 1);
    check_whole_clip("vp8.webm", "vp8", 96, 64, 1);

    check_seeking("vp9.webm", 0);
    check_seeking("av1.mkv", 0);
    check_seeking("theora.ogv", 0);
    check_seeking("vp9-audio.mp4", 0);
    check_seeking("vp9.webm", 1);
    check_seeking("av1.mkv", 1);
    check_hardware();

    check_size_limit();
    check_untagged_colours();
    check_no_video();
    CHECK(hbk_vd_decoder_for("vp9") == HBK_VD_DECODER_BUNDLED);
    CHECK(hbk_vd_decoder_for("av1") == HBK_VD_DECODER_BUNDLED);
    CHECK(hbk_vd_decoder_for("no-such-codec") == HBK_VD_DECODER_NONE);
    CHECK(hbk_vd_decoder_for(NULL) == HBK_VD_DECODER_NONE);
    check_system_codec("h264-bframes.mp4", "h264");
    check_system_codec("hevc.mp4", "hevc");
    {
        /* Refused at once. Were it given to Windows's decoder, that would never come back. */
        char path[512];
        hbk_vd_decoder* d = NULL;
        path_of(path, sizeof path, "h264-10bit.mp4");
        CHECK(hbk_vd_open_file(path, 0, 0, HBK_VD_SYSTEM_CODECS, NULL, &d) == HBK_VD_NO_DECODER);
    }
    check_stream(1);
    check_stream(0);
    check_cancel();
    check_truncated();

    if (failures > 0) {
        printf("%d check(s) failed\n", failures);
        return 1;
    }
    printf("video_smoke: all checks passed\n");
    return 0;
}
