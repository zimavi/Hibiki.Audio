/* macOS: H.264 and HEVC through VideoToolbox, which every Mac has. It takes the packets as MP4 and Matroska hold them,
   with the header those keep beside (avcC, hvcC). It gives the pictures in the order they are decoded, so they wait
   here until the ones that are shown before them have come. */
#include "hbk_system.h"

#include <CoreFoundation/CoreFoundation.h>
#include <CoreMedia/CoreMedia.h>
#include <CoreVideo/CoreVideo.h>
#include <VideoToolbox/VideoToolbox.h>

#include <libavutil/imgutils.h>
#include <libavutil/mem.h>

/* shortcut: H.264 and HEVC allow a picture to be shown at most this many after it is decoded, and so many are held
   back whatever the video. Reading the stream's own figure out of its header would hold fewer: worth it if the memory
   or the time to the first picture ever is (17 pictures of 4K are some 200 MB). */
#define HBK_REORDER 16

typedef struct hbk_waiting {
    CVPixelBufferRef image;
    int64_t pts, duration;
} hbk_waiting;

struct hbk_system {
    CMVideoFormatDescriptionRef format;
    VTDecompressionSessionRef session;
    AVRational time_base;  /* of the packets and the pictures */
    hbk_waiting waiting[HBK_REORDER + 1];
    int count;
    int64_t next_time;     /* for a packet with no time stamp: after the one before it */
    int draining;
    enum AVColorSpace colorspace;
    enum AVColorRange range;
    enum AVColorPrimaries primaries;
    enum AVColorTransferCharacteristic transfer;
};

/* What the decoded picture of a packet is filed under. */
typedef struct hbk_decoding {
    hbk_system* system;
    int64_t pts, duration;
    OSStatus status;
} hbk_decoding;

int hbk_system_has(enum AVCodecID id)
{
    return id == AV_CODEC_ID_H264 || id == AV_CODEC_ID_HEVC;
}

/* Whether the container's header is of a profile that is shown: the same as on Windows (8 bit 4:2:0 H.264, HEVC Main and
   Main 10), so that a video plays on both or on neither. */
static int hbk_profile_supported(const AVCodecParameters* parameters)
{
    const uint8_t* header = parameters->extradata;

    if (header == NULL || parameters->extradata_size < 4 || header[0] != 1) {
        return 0; /* not avcC or hvcC */
    }
    if (parameters->codec_id == AV_CODEC_ID_H264) {
        return header[1] == 66 || header[1] == 77 || header[1] == 88 || header[1] == 100;
    }
    return parameters->extradata_size > 22 && (header[1] & 0x1f) >= 1 && (header[1] & 0x1f) <= 3;
}

static void hbk_decoded(void* context, void* source, OSStatus status, VTDecodeInfoFlags flags, CVImageBufferRef image,
                        CMTime time, CMTime duration)
{
    hbk_decoding* packet = source;
    hbk_system* s = packet->system;

    (void)context;
    (void)time;
    (void)duration;
    packet->status = status;
    if (status != noErr || image == NULL || (flags & kVTDecodeInfo_FrameDropped) != 0 || s->count > HBK_REORDER) {
        return;
    }
    s->waiting[s->count].image = CVPixelBufferRetain(image);
    s->waiting[s->count].pts = packet->pts;
    s->waiting[s->count].duration = packet->duration;
    s->count++;
}

static int hbk_start_format(hbk_system* s, const AVCodecParameters* parameters)
{
    const int h264 = parameters->codec_id == AV_CODEC_ID_H264;
    CFDataRef header = CFDataCreate(kCFAllocatorDefault, parameters->extradata, parameters->extradata_size);
    CFDictionaryRef atoms = NULL;
    CFDictionaryRef extensions = NULL;
    OSStatus status = -1;

    if (header != NULL) {
        const void* name = h264 ? CFSTR("avcC") : CFSTR("hvcC");
        const void* value = header;

        atoms = CFDictionaryCreate(kCFAllocatorDefault, &name, &value, 1, &kCFTypeDictionaryKeyCallBacks,
                                   &kCFTypeDictionaryValueCallBacks);
    }
    if (atoms != NULL) {
        const void* name = kCMFormatDescriptionExtension_SampleDescriptionExtensionAtoms;
        const void* value = atoms;

        extensions = CFDictionaryCreate(kCFAllocatorDefault, &name, &value, 1, &kCFTypeDictionaryKeyCallBacks,
                                        &kCFTypeDictionaryValueCallBacks);
    }
    if (extensions != NULL) {
        status = CMVideoFormatDescriptionCreate(kCFAllocatorDefault,
                                                h264 ? kCMVideoCodecType_H264 : kCMVideoCodecType_HEVC,
                                                parameters->width, parameters->height, extensions, &s->format);
    }
    if (extensions != NULL) {
        CFRelease(extensions);
    }
    if (atoms != NULL) {
        CFRelease(atoms);
    }
    if (header != NULL) {
        CFRelease(header);
    }
    return status == noErr ? 0 : AVERROR(ENOSYS);
}

static int hbk_start_session(hbk_system* s, const AVCodecParameters* parameters)
{
    /* hvcC says how many bits the samples have; of H.264 only 8 get this far. */
    const int ten_bit = parameters->codec_id == AV_CODEC_ID_HEVC && (parameters->extradata[17] & 0x07) != 0;
    const int full = parameters->color_range == AVCOL_RANGE_JPEG;
    const int32_t layout = ten_bit ? (full ? kCVPixelFormatType_420YpCbCr10BiPlanarFullRange
                                           : kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange)
                                   : (full ? kCVPixelFormatType_420YpCbCr8BiPlanarFullRange
                                           : kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange);
    const VTDecompressionOutputCallbackRecord callback = { hbk_decoded, NULL };
    CFNumberRef number = CFNumberCreate(kCFAllocatorDefault, kCFNumberSInt32Type, &layout);
    CFDictionaryRef wanted = NULL;
    OSStatus status = -1;

    if (number != NULL) {
        const void* name = kCVPixelBufferPixelFormatTypeKey;
        const void* value = number;

        wanted = CFDictionaryCreate(kCFAllocatorDefault, &name, &value, 1, &kCFTypeDictionaryKeyCallBacks,
                                    &kCFTypeDictionaryValueCallBacks);
    }
    if (wanted != NULL) {
        status = VTDecompressionSessionCreate(kCFAllocatorDefault, s->format, NULL, wanted, &callback, &s->session);
        CFRelease(wanted);
    }
    if (number != NULL) {
        CFRelease(number);
    }
    return status == noErr ? 0 : AVERROR(ENOSYS);
}

int hbk_system_hardware(const hbk_system* system)
{
    (void)system; /* VideoToolbox chooses for itself, and is not asked what it chose */
    return 0;
}

int hbk_system_open(const AVCodecParameters* parameters, AVRational time_base, int hardware, hbk_system** out)
{
    (void)hardware;
    hbk_system* s;
    int result;

    if (!hbk_system_has(parameters->codec_id) || !hbk_profile_supported(parameters)) {
        return AVERROR(ENOSYS);
    }
    s = av_mallocz(sizeof(*s));
    if (s == NULL) {
        return AVERROR(ENOMEM);
    }
    s->time_base = time_base;
    s->colorspace = parameters->color_space;
    s->range = parameters->color_range;
    s->primaries = parameters->color_primaries;
    s->transfer = parameters->color_trc;

    result = hbk_start_format(s, parameters);
    if (result >= 0) {
        result = hbk_start_session(s, parameters);
    }
    if (result < 0) {
        hbk_system_close(&s);
        return result;
    }
    *out = s;
    return 0;
}

int hbk_system_send(hbk_system* s, AVPacket* packet)
{
    hbk_decoding decoding = { s, 0, 0, noErr };
    CMBlockBufferRef data = NULL;
    CMSampleBufferRef sample = NULL;
    OSStatus status;
    size_t size;

    if (packet == NULL) {
        s->draining = 1;
        VTDecompressionSessionWaitForAsynchronousFrames(s->session);
        return 0;
    }
    decoding.pts = packet->pts != AV_NOPTS_VALUE ? packet->pts : s->next_time;
    decoding.duration = packet->duration;
    s->next_time = decoding.pts + (packet->duration > 0 ? packet->duration : 1);

    /* The block borrows the packet's bytes, which outlive the decoding: it is over when the call below returns. */
    size = (size_t)packet->size;
    status = CMBlockBufferCreateWithMemoryBlock(kCFAllocatorDefault, packet->data, size, kCFAllocatorNull, NULL, 0, size,
                                                0, &data);
    if (status == noErr) {
        status = CMSampleBufferCreateReady(kCFAllocatorDefault, data, s->format, 1, 0, NULL, 1, &size, &sample);
    }
    if (status == noErr) {
        status = VTDecompressionSessionDecodeFrame(s->session, sample, 0, &decoding, NULL);
        VTDecompressionSessionWaitForAsynchronousFrames(s->session);
    }
    if (sample != NULL) {
        CFRelease(sample);
    }
    if (data != NULL) {
        CFRelease(data);
    }
    return status == noErr && decoding.status == noErr ? 0 : AVERROR_INVALIDDATA;
}

/* What the container did not say about the colours, the decoder may have read in the stream. */
static enum AVColorSpace hbk_matrix(CVPixelBufferRef image)
{
    CFTypeRef matrix = CVBufferCopyAttachment(image, kCVImageBufferYCbCrMatrixKey, NULL);
    enum AVColorSpace result = AVCOL_SPC_UNSPECIFIED;

    if (matrix != NULL) {
        if (CFEqual(matrix, kCVImageBufferYCbCrMatrix_ITU_R_709_2)) {
            result = AVCOL_SPC_BT709;
        } else if (CFEqual(matrix, kCVImageBufferYCbCrMatrix_ITU_R_601_4)) {
            result = AVCOL_SPC_BT470BG;
        }
        CFRelease(matrix);
    }
    return result;
}

/* Copies a decoded picture into a frame of ordinary NV12 or P010. */
static int hbk_picture(const hbk_system* s, const hbk_waiting* waiting, AVFrame* frame)
{
    CVPixelBufferRef image = waiting->image;
    const OSType layout = CVPixelBufferGetPixelFormatType(image);
    const int ten_bit = layout == kCVPixelFormatType_420YpCbCr10BiPlanarFullRange ||
                        layout == kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange;
    const int bytes = ten_bit ? 2 : 1;
    int result;

    frame->format = ten_bit ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
    frame->width = (int)CVPixelBufferGetWidth(image);
    frame->height = (int)CVPixelBufferGetHeight(image);
    result = av_frame_get_buffer(frame, 0);
    if (result < 0) {
        return result;
    }
    if (CVPixelBufferLockBaseAddress(image, kCVPixelBufferLock_ReadOnly) != kCVReturnSuccess) {
        return AVERROR_EXTERNAL;
    }
    av_image_copy_plane(frame->data[0], frame->linesize[0], CVPixelBufferGetBaseAddressOfPlane(image, 0),
                        (int)CVPixelBufferGetBytesPerRowOfPlane(image, 0), frame->width * bytes, frame->height);
    av_image_copy_plane(frame->data[1], frame->linesize[1], CVPixelBufferGetBaseAddressOfPlane(image, 1),
                        (int)CVPixelBufferGetBytesPerRowOfPlane(image, 1), (frame->width + 1) / 2 * 2 * bytes,
                        (frame->height + 1) / 2);
    CVPixelBufferUnlockBaseAddress(image, kCVPixelBufferLock_ReadOnly);

    frame->time_base = s->time_base;
    frame->pts = frame->best_effort_timestamp = waiting->pts;
    frame->duration = waiting->duration;
    frame->colorspace = s->colorspace != AVCOL_SPC_UNSPECIFIED ? s->colorspace : hbk_matrix(image);
    frame->color_range = s->range;
    frame->color_primaries = s->primaries;
    frame->color_trc = s->transfer;
    return 0;
}

int hbk_system_receive(hbk_system* s, AVFrame* frame)
{
    int first = 0;
    int result;

    if (s->count == 0 || (s->count <= HBK_REORDER && !s->draining)) {
        return s->draining ? AVERROR_EOF : AVERROR(EAGAIN);
    }
    for (int i = 1; i < s->count; i++) {
        if (s->waiting[i].pts < s->waiting[first].pts) {
            first = i;
        }
    }
    av_frame_unref(frame);
    result = hbk_picture(s, &s->waiting[first], frame);
    CVPixelBufferRelease(s->waiting[first].image);
    s->waiting[first] = s->waiting[--s->count];
    return result;
}

void hbk_system_flush(hbk_system* s)
{
    VTDecompressionSessionWaitForAsynchronousFrames(s->session);
    while (s->count > 0) {
        CVPixelBufferRelease(s->waiting[--s->count].image);
    }
    s->next_time = 0;
    s->draining = 0;
}

void hbk_system_close(hbk_system** system)
{
    hbk_system* s;

    if (system == NULL || *system == NULL) {
        return;
    }
    s = *system;
    while (s->count > 0) {
        CVPixelBufferRelease(s->waiting[--s->count].image);
    }
    if (s->session != NULL) {
        VTDecompressionSessionInvalidate(s->session);
        CFRelease(s->session);
    }
    if (s->format != NULL) {
        CFRelease(s->format);
    }
    av_freep(system);
}
