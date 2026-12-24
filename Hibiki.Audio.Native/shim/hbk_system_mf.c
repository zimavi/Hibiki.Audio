/* Windows: H.264 and HEVC through a Media Foundation decoder. H.264's is part of Windows (except the N editions without
   the Media Feature Pack); HEVC's is the "HEVC Video Extensions" from the Microsoft Store. mfplat.dll is loaded when
   first wanted, so that the library also loads where there is none. */
#define _WIN32_WINNT 0x0A00 /* CoIncrementMTAUsage */
#define COBJMACROS

#include "hbk_system.h"

#include <windows.h>
#include <combaseapi.h>
#include <d3d10.h> /* ID3D10Multithread */
#include <d3d11.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mftransform.h>

#include <libavcodec/bsf.h>
#include <libavutil/imgutils.h>
#include <libavutil/mathematics.h>
#include <libavutil/mem.h>

#include <string.h>

/* Media Foundation counts in 100 ns. */
#define HBK_MF_TIME ((AVRational){ 1, 10000000 })

#define HBK_MF_FUNCTIONS(X) \
    X(MFStartup)            \
    X(MFTEnumEx)            \
    X(MFCreateMediaType)    \
    X(MFCreateSample)       \
    X(MFCreateAlignedMemoryBuffer) \
    X(MFCreateDXGIDeviceManager)

#define HBK_DECLARE(name) static __typeof__(&name) p##name;
HBK_MF_FUNCTIONS(HBK_DECLARE)

static INIT_ONCE hbk_once = INIT_ONCE_STATIC_INIT;
static int hbk_ready;

struct hbk_system {
    IMFTransform* transform;
    AVBSFContext* filter;  /* from the container's framing of H.264 and HEVC to the start codes the decoder wants */
    IMFSample* output;     /* ours, when the decoder does not bring its own */
    IMFDXGIDeviceManager* manager; /* holds the graphics device the decoder is given, or NULL */
    int hardware;          /* a picture came out of it */
    AVRational time_base;  /* of the packets and the pictures */
    int ten_bit;
    int width, height;     /* of the picture shown */
    int left, top;         /* where it starts in the decoded one, which is larger (1080 lines come out as 1088) */
    int stride, lines;     /* bytes to a row of the decoded picture, and its rows */
    int draining;
    int unsupported;       /* the stream turned out to be of a kind the decoder must not be given */
    enum AVColorSpace colorspace;
    enum AVColorRange range;
    enum AVColorPrimaries primaries;
    enum AVColorTransferCharacteristic transfer;
};

static BOOL CALLBACK hbk_load(PINIT_ONCE once, PVOID parameter, PVOID* context)
{
    HMODULE library = LoadLibraryExW(L"mfplat.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    CO_MTA_USAGE_COOKIE cookie;
    int missing = 0;

    (void)once;
    (void)parameter;
    (void)context;
    if (library == NULL) {
        return TRUE;
    }
#define HBK_FIND(name) \
    p##name = (__typeof__(&name))(void*)GetProcAddress(library, #name); \
    missing |= p##name == NULL;
    HBK_MF_FUNCTIONS(HBK_FIND)
#undef HBK_FIND
    /* So that any thread can use COM from here on, whichever opens, reads or closes. Never given up, as the library is
       never unloaded. */
    hbk_ready = !missing && SUCCEEDED(CoIncrementMTAUsage(&cookie)) && SUCCEEDED(pMFStartup(MF_VERSION, MFSTARTUP_LITE));
    return TRUE;
}

static const GUID* hbk_subtype(enum AVCodecID id)
{
    InitOnceExecuteOnce(&hbk_once, hbk_load, NULL, NULL);
    if (!hbk_ready) {
        return NULL;
    }
    return id == AV_CODEC_ID_H264 ? &MFVideoFormat_H264 : id == AV_CODEC_ID_HEVC ? &MFVideoFormat_HEVC : NULL;
}

/* How many decoders the system has for the subtype; with transform, the first that starts. The hardware's own are the
   asynchronous kind, which are not asked for. */
static int hbk_find(const GUID* subtype, IMFTransform** transform)
{
    MFT_REGISTER_TYPE_INFO input = { MFMediaType_Video, *subtype };
    IMFActivate** found = NULL;
    UINT32 count = 0;

    if (FAILED(pMFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER, &input,
                          NULL, &found, &count))) {
        return 0;
    }
    for (UINT32 i = 0; i < count; i++) {
        if (transform != NULL && *transform == NULL &&
            FAILED(IMFActivate_ActivateObject(found[i], &IID_IMFTransform, (void**)transform))) {
            *transform = NULL;
        }
        IMFActivate_Release(found[i]);
    }
    CoTaskMemFree(found);
    return (int)count;
}

int hbk_system_has(enum AVCodecID id)
{
    const GUID* subtype = hbk_subtype(id);
    return subtype != NULL && hbk_find(subtype, NULL) > 0;
}

/* What the container did not say about the colours, the decoder may have read in the stream. */
static void hbk_colours(hbk_system* s, IMFMediaType* type)
{
    UINT32 value;

    if (s->colorspace == AVCOL_SPC_UNSPECIFIED && SUCCEEDED(IMFMediaType_GetUINT32(type, &MF_MT_YUV_MATRIX, &value))) {
        s->colorspace = value == MFVideoTransferMatrix_BT709   ? AVCOL_SPC_BT709
                        : value == MFVideoTransferMatrix_BT601 ? AVCOL_SPC_BT470BG
                                                               : AVCOL_SPC_UNSPECIFIED;
    }
    if (s->range == AVCOL_RANGE_UNSPECIFIED &&
        SUCCEEDED(IMFMediaType_GetUINT32(type, &MF_MT_VIDEO_NOMINAL_RANGE, &value))) {
        s->range = value == MFNominalRange_0_255 ? AVCOL_RANGE_JPEG : AVCOL_RANGE_MPEG;
    }
}

/* Gives the decoder a Direct3D 11 device to decode with. Without one, or with a decoder that takes none, it stays on the
   processor. A negative error leaves the decoder unfit for use. */
static int hbk_give_device(hbk_system* s)
{
    HMODULE library = LoadLibraryExW(L"d3d11.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32); /* never unloaded */
    PFN_D3D11_CREATE_DEVICE create =
        library != NULL ? (PFN_D3D11_CREATE_DEVICE)(void*)GetProcAddress(library, "D3D11CreateDevice") : NULL;
    IMFAttributes* attributes = NULL;
    IMFDXGIDeviceManager* manager = NULL;
    ID3D11Device* device = NULL;
    ID3D10Multithread* threads = NULL;
    UINT32 aware = 0;
    UINT token = 0;
    int result = 0;

    if (SUCCEEDED(IMFTransform_GetAttributes(s->transform, &attributes))) {
        IMFAttributes_GetUINT32(attributes, &MF_SA_D3D11_AWARE, &aware);
        IMFAttributes_Release(attributes);
    }
    if (!aware || create == NULL ||
        FAILED(create(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, D3D11_CREATE_DEVICE_VIDEO_SUPPORT, NULL, 0,
                      D3D11_SDK_VERSION, &device, NULL, NULL))) {
        return 0;
    }
    /* The decoder uses the device from threads of its own. */
    if (SUCCEEDED(ID3D11Device_QueryInterface(device, &IID_ID3D10Multithread, (void**)&threads))) {
        ID3D10Multithread_SetMultithreadProtected(threads, TRUE);
        ID3D10Multithread_Release(threads);
        if (SUCCEEDED(pMFCreateDXGIDeviceManager(&token, &manager)) &&
            SUCCEEDED(IMFDXGIDeviceManager_ResetDevice(manager, (IUnknown*)device, token))) {
            if (SUCCEEDED(IMFTransform_ProcessMessage(s->transform, MFT_MESSAGE_SET_D3D_MANAGER, (ULONG_PTR)manager))) {
                s->manager = manager;
                manager = NULL;
            } else {
                result = AVERROR(ENOSYS);
            }
        }
        if (manager != NULL) {
            IMFDXGIDeviceManager_Release(manager);
        }
    }
    ID3D11Device_Release(device); /* the manager keeps it */
    return result;
}

/* The rows of the texture a picture of the graphics card is in, or 0 for a picture in ordinary memory. */
static int hbk_texture_lines(IMFMediaBuffer* buffer)
{
    IMFDXGIBuffer* surface = NULL;
    ID3D11Texture2D* texture = NULL;
    D3D11_TEXTURE2D_DESC description;
    int lines = 0;

    if (FAILED(IMFMediaBuffer_QueryInterface(buffer, &IID_IMFDXGIBuffer, (void**)&surface))) {
        return 0;
    }
    if (SUCCEEDED(IMFDXGIBuffer_GetResource(surface, &IID_ID3D11Texture2D, (void**)&texture))) {
        ID3D11Texture2D_GetDesc(texture, &description);
        lines = (int)description.Height;
        ID3D11Texture2D_Release(texture);
    }
    IMFDXGIBuffer_Release(surface);
    return lines;
}

/* Takes the decoder's first offer of 8 or 10 bit 4:2:0 and notes how its pictures are laid out. */
static int hbk_output(hbk_system* s)
{
    IMFMediaType* type = NULL;
    MFT_OUTPUT_STREAM_INFO stream;
    MFVideoArea area;
    UINT64 size = 0;
    UINT32 stride = 0;
    GUID subtype;

    for (DWORD i = 0;; i++) {
        if (FAILED(IMFTransform_GetOutputAvailableType(s->transform, 0, i, &type))) {
            return AVERROR(ENOSYS); /* no layout that is known here */
        }
        if (SUCCEEDED(IMFMediaType_GetGUID(type, &MF_MT_SUBTYPE, &subtype)) &&
            (IsEqualGUID(&subtype, &MFVideoFormat_NV12) || IsEqualGUID(&subtype, &MFVideoFormat_P010)) &&
            SUCCEEDED(IMFTransform_SetOutputType(s->transform, 0, type, 0))) {
            break;
        }
        IMFMediaType_Release(type);
    }

    s->ten_bit = IsEqualGUID(&subtype, &MFVideoFormat_P010);
    IMFMediaType_GetUINT64(type, &MF_MT_FRAME_SIZE, &size);
    s->width = (int)(size >> 32);
    s->height = (int)(size & 0xffffffff);
    s->lines = s->height;
    s->stride = SUCCEEDED(IMFMediaType_GetUINT32(type, &MF_MT_DEFAULT_STRIDE, &stride)) && (int32_t)stride > 0
                    ? (int)stride
                    : s->width * (s->ten_bit ? 2 : 1);
    s->left = s->top = 0;
    if (SUCCEEDED(IMFMediaType_GetBlob(type, &MF_MT_MINIMUM_DISPLAY_APERTURE, (UINT8*)&area, sizeof area, NULL)) &&
        area.Area.cx > 0 && area.Area.cy > 0 && area.OffsetX.value >= 0 && area.OffsetY.value >= 0 &&
        area.OffsetX.value + area.Area.cx <= s->width && area.OffsetY.value + area.Area.cy <= s->height) {
        s->left = area.OffsetX.value & ~1; /* the colour is shared by two pixels each way */
        s->top = area.OffsetY.value & ~1;
        s->width = area.Area.cx;
        s->height = area.Area.cy;
    }
    hbk_colours(s, type);
    IMFMediaType_Release(type);

    if (s->output != NULL) {
        IMFSample_Release(s->output);
        s->output = NULL;
    }
    if (s->width <= 0 || s->height <= 0 || FAILED(IMFTransform_GetOutputStreamInfo(s->transform, 0, &stream))) {
        return AVERROR_EXTERNAL;
    }
    if ((stream.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) == 0) {
        IMFMediaBuffer* buffer = NULL;

        if (FAILED(pMFCreateSample(&s->output)) ||
            FAILED(pMFCreateAlignedMemoryBuffer(stream.cbSize, stream.cbAlignment > 0 ? stream.cbAlignment - 1 : 0,
                                                &buffer))) {
            return AVERROR(ENOMEM);
        }
        IMFSample_AddBuffer(s->output, buffer);
        IMFMediaBuffer_Release(buffer);
    }
    return 0;
}

/* Whether every sequence header in these bytes, start codes and all, is of a profile the decoder does: 8 bit 4:2:0 for
   H.264 (Baseline, Main, Extended, High), Main and Main 10 for HEVC. This is not only politeness: given 10 bit or 4:4:4
   H.264, Windows's decoder takes a few packets and then never returns, and nothing can interrupt it. */
static int hbk_profile_supported(enum AVCodecID id, const uint8_t* data, int size)
{
    for (int i = 0; i + 3 < size; i++) {
        const uint8_t* unit = data + i + 3;
        const int left = size - i - 3;

        if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) {
            continue;
        }
        if (id == AV_CODEC_ID_H264 && (unit[0] & 0x1f) == 7) { /* profile_idc follows the unit's one header byte */
            if (left < 2 || (unit[1] != 66 && unit[1] != 77 && unit[1] != 88 && unit[1] != 100)) {
                return 0;
            }
        } else if (id == AV_CODEC_ID_HEVC && ((unit[0] >> 1) & 0x3f) == 33) { /* two header bytes, one of ids, the profile */
            if (left < 4 || (unit[3] & 0x1f) < 1 || (unit[3] & 0x1f) > 3) {
                return 0;
            }
        }
    }
    return 1;
}

static int hbk_start_filter(hbk_system* s, const AVCodecParameters* parameters)
{
    const AVBitStreamFilter* filter = av_bsf_get_by_name(
        parameters->codec_id == AV_CODEC_ID_H264 ? "h264_mp4toannexb" : "hevc_mp4toannexb");
    int result;

    if (filter == NULL) {
        return AVERROR_BSF_NOT_FOUND;
    }
    result = av_bsf_alloc(filter, &s->filter);
    if (result < 0) {
        return result;
    }
    result = avcodec_parameters_copy(s->filter->par_in, parameters);
    if (result < 0) {
        return result;
    }
    s->filter->time_base_in = s->time_base;
    result = av_bsf_init(s->filter);
    if (result < 0) {
        return result;
    }
    /* The filter gives the container's headers with start codes. */
    return hbk_profile_supported(parameters->codec_id, s->filter->par_out->extradata, s->filter->par_out->extradata_size)
               ? 0
               : AVERROR(ENOSYS);
}

static int hbk_start_transform(hbk_system* s, const AVCodecParameters* parameters, const GUID* subtype, int hardware)
{
    IMFMediaType* type = NULL;
    HRESULT hr;

    hbk_find(subtype, &s->transform);
    if (s->transform == NULL) {
        return AVERROR_DECODER_NOT_FOUND;
    }
    /* Before the types, which the decoder checks against the device. */
    if (hardware && hbk_give_device(s) < 0) {
        return AVERROR(ENOSYS);
    }
    if (FAILED(pMFCreateMediaType(&type))) {
        return AVERROR(ENOMEM);
    }
    IMFMediaType_SetGUID(type, &MF_MT_MAJOR_TYPE, &MFMediaType_Video);
    IMFMediaType_SetGUID(type, &MF_MT_SUBTYPE, subtype);
    IMFMediaType_SetUINT64(type, &MF_MT_FRAME_SIZE,
                           ((UINT64)(UINT32)parameters->width << 32) | (UINT32)parameters->height);
    hr = IMFTransform_SetInputType(s->transform, 0, type, 0);
    IMFMediaType_Release(type);
    if (FAILED(hr)) {
        return AVERROR(ENOSYS); /* a profile or size the decoder does not do */
    }
    return hbk_output(s);
}

int hbk_system_hardware(const hbk_system* s)
{
    return s->hardware;
}

int hbk_system_open(const AVCodecParameters* parameters, AVRational time_base, int hardware, hbk_system** out)
{
    const GUID* subtype = hbk_subtype(parameters->codec_id);
    hbk_system* s;
    int result;

    if (subtype == NULL) {
        return AVERROR_DECODER_NOT_FOUND;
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

    result = hbk_start_filter(s, parameters);
    if (result >= 0) {
        result = hbk_start_transform(s, parameters, subtype, hardware);
    }
    if (result < 0) {
        hbk_system_close(&s);
        return result;
    }
    IMFTransform_ProcessMessage(s->transform, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    IMFTransform_ProcessMessage(s->transform, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    *out = s;
    return 0;
}

static int hbk_input(hbk_system* s, const AVPacket* packet)
{
    IMFSample* sample = NULL;
    IMFMediaBuffer* buffer = NULL;
    BYTE* data = NULL;
    int result = AVERROR_EXTERNAL;

    if (FAILED(pMFCreateSample(&sample)) || FAILED(pMFCreateAlignedMemoryBuffer((DWORD)packet->size, 0, &buffer)) ||
        FAILED(IMFMediaBuffer_Lock(buffer, &data, NULL, NULL))) {
        result = AVERROR(ENOMEM);
    } else {
        memcpy(data, packet->data, (size_t)packet->size);
        IMFMediaBuffer_Unlock(buffer);
        IMFMediaBuffer_SetCurrentLength(buffer, (DWORD)packet->size);
        IMFSample_AddBuffer(sample, buffer);
        if (packet->pts != AV_NOPTS_VALUE) {
            IMFSample_SetSampleTime(sample, av_rescale_q(packet->pts, s->time_base, HBK_MF_TIME));
        }
        if (packet->duration > 0) {
            IMFSample_SetSampleDuration(sample, av_rescale_q(packet->duration, s->time_base, HBK_MF_TIME));
        }
        if (SUCCEEDED(IMFTransform_ProcessInput(s->transform, 0, sample, 0))) {
            result = 0;
        } else {
            result = AVERROR_INVALIDDATA;
        }
    }
    if (buffer != NULL) {
        IMFMediaBuffer_Release(buffer);
    }
    if (sample != NULL) {
        IMFSample_Release(sample);
    }
    return result;
}

/* No more input: the pictures the decoder still holds come out, as many as there are. */
static void hbk_drain(hbk_system* s)
{
    if (!s->draining) {
        s->draining = 1;
        IMFTransform_ProcessMessage(s->transform, MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        IMFTransform_ProcessMessage(s->transform, MFT_MESSAGE_COMMAND_DRAIN, 0);
    }
}

int hbk_system_send(hbk_system* s, AVPacket* packet)
{
    int result;

    if (packet == NULL) {
        hbk_drain(s);
        return 0;
    }
    if (s->unsupported) {
        return AVERROR(ENOSYS);
    }
    result = av_bsf_send_packet(s->filter, packet);
    if (result >= 0) {
        result = av_bsf_receive_packet(s->filter, packet); /* one out for each one in */
    }
    if (result < 0) {
        return result;
    }
    /* A sequence header in the stream itself may say otherwise than the container did. */
    if (!hbk_profile_supported(s->filter->par_in->codec_id, packet->data, packet->size)) {
        s->unsupported = 1;
        hbk_drain(s); /* what came before is still to be shown */
        return AVERROR(ENOSYS);
    }
    return hbk_input(s, packet);
}

/* Copies the picture in the sample into a frame of ordinary NV12 or P010. */
static int hbk_picture(hbk_system* s, IMFSample* sample, AVFrame* frame)
{
    IMFMediaBuffer* buffer = NULL;
    IMF2DBuffer* flat = NULL;
    BYTE* data = NULL;
    LONG pitch = s->stride;
    DWORD length = 0;
    LONGLONG time = 0;
    const int bytes = s->ten_bit ? 2 : 1;
    int texture_lines;
    int lines;
    int result;

    if (FAILED(IMFSample_ConvertToContiguousBuffer(sample, &buffer))) {
        return AVERROR(ENOMEM);
    }
    /* The colour plane follows all the rows of the brightness one, which a texture may pad further than the type says. */
    texture_lines = s->manager != NULL ? hbk_texture_lines(buffer) : 0;
    lines = texture_lines > 0 ? texture_lines : s->lines;
    /* A buffer of a picture's own shape knows the length of its rows; a plain one has the media type's. */
    if (SUCCEEDED(IMFMediaBuffer_QueryInterface(buffer, &IID_IMF2DBuffer, (void**)&flat)) &&
        FAILED(IMF2DBuffer_Lock2D(flat, &data, &pitch))) {
        IMF2DBuffer_Release(flat);
        flat = NULL;
    }
    if (flat == NULL) {
        if (texture_lines > 0) {
            IMFMediaBuffer_Release(buffer);
            return AVERROR_EXTERNAL; /* its rows are of no known length */
        }
        pitch = s->stride;
        if (FAILED(IMFMediaBuffer_Lock(buffer, &data, NULL, &length)) ||
            (int64_t)length < (int64_t)s->stride * s->lines * 3 / 2) {
            IMFMediaBuffer_Release(buffer);
            return AVERROR_EXTERNAL;
        }
    }

    frame->format = s->ten_bit ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
    frame->width = s->width;
    frame->height = s->height;
    result = pitch > 0 ? av_frame_get_buffer(frame, 0) : AVERROR_EXTERNAL;
    if (result >= 0) {
        av_image_copy_plane(frame->data[0], frame->linesize[0], data + (ptrdiff_t)s->top * pitch + s->left * bytes,
                            pitch, s->width * bytes, s->height);
        av_image_copy_plane(frame->data[1], frame->linesize[1],
                            data + (ptrdiff_t)(lines + s->top / 2) * pitch + s->left * bytes, pitch,
                            (s->width + 1) / 2 * 2 * bytes, (s->height + 1) / 2);
    }

    if (flat != NULL) {
        IMF2DBuffer_Unlock2D(flat);
        IMF2DBuffer_Release(flat);
    } else {
        IMFMediaBuffer_Unlock(buffer);
    }
    IMFMediaBuffer_Release(buffer);
    if (result < 0) {
        return result;
    }
    s->hardware |= texture_lines > 0;

    frame->time_base = s->time_base;
    frame->best_effort_timestamp = SUCCEEDED(IMFSample_GetSampleTime(sample, &time))
                                       ? av_rescale_q(time, HBK_MF_TIME, s->time_base)
                                       : AV_NOPTS_VALUE;
    frame->pts = frame->best_effort_timestamp;
    frame->duration = SUCCEEDED(IMFSample_GetSampleDuration(sample, &time))
                          ? av_rescale_q(time, HBK_MF_TIME, s->time_base)
                          : 0;
    frame->colorspace = s->colorspace;
    frame->color_range = s->range;
    frame->color_primaries = s->primaries;
    frame->color_trc = s->transfer;
    return 0;
}

int hbk_system_receive(hbk_system* s, AVFrame* frame)
{
    /* Twice over is a change of the picture's layout, then a picture; more would be a decoder that only changes. */
    for (int attempt = 0; attempt < 4; attempt++) {
        MFT_OUTPUT_DATA_BUFFER out = { 0 };
        DWORD status = 0;
        HRESULT hr;
        int result;

        if (s->output != NULL) {
            IMFMediaBuffer* buffer = NULL;
            if (SUCCEEDED(IMFSample_GetBufferByIndex(s->output, 0, &buffer))) {
                IMFMediaBuffer_SetCurrentLength(buffer, 0);
                IMFMediaBuffer_Release(buffer);
            }
            out.pSample = s->output;
        }
        av_frame_unref(frame);
        hr = IMFTransform_ProcessOutput(s->transform, 0, 1, &out, &status);
        if (out.pEvents != NULL) {
            IMFCollection_Release(out.pEvents);
        }

        if (SUCCEEDED(hr) && out.pSample != NULL) {
            result = hbk_picture(s, out.pSample, frame);
        } else if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
            result = s->unsupported ? AVERROR(ENOSYS) : s->draining ? AVERROR_EOF : AVERROR(EAGAIN);
        } else if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
            result = hbk_output(s);
        } else {
            result = AVERROR_EXTERNAL;
        }
        if (s->output == NULL && out.pSample != NULL) {
            IMFSample_Release(out.pSample); /* the decoder's own */
        }
        if (hr != MF_E_TRANSFORM_STREAM_CHANGE || result < 0) {
            return result;
        }
    }
    return AVERROR_EXTERNAL;
}

void hbk_system_flush(hbk_system* s)
{
    IMFTransform_ProcessMessage(s->transform, MFT_MESSAGE_COMMAND_FLUSH, 0);
    IMFTransform_ProcessMessage(s->transform, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    av_bsf_flush(s->filter);
    s->draining = 0;
    s->unsupported = 0; /* a seek may have gone back to before it */
}

void hbk_system_close(hbk_system** system)
{
    hbk_system* s;

    if (system == NULL || *system == NULL) {
        return;
    }
    s = *system;
    if (s->output != NULL) {
        IMFSample_Release(s->output);
    }
    if (s->transform != NULL) {
        IMFTransform_Release(s->transform);
    }
    if (s->manager != NULL) {
        IMFDXGIDeviceManager_Release(s->manager);
    }
    av_bsf_free(&s->filter);
    av_freep(system);
}
