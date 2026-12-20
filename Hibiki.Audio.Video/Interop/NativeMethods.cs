using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hibiki.Audio.Video.Interop;

/// <summary>The constants and structures of the C interface of <c>hibiki_video</c> (Hibiki.Audio.Native/shim/hibiki_video.h).</summary>
internal static class NativeMethods
{
    /// <summary>Must equal HBK_VD_ABI_VERSION in the header.</summary>
    public const int AbiVersion = 4;

    public const int CodecCapacity = 32;

    // HBK_VD_HARDWARE and HBK_VD_SYSTEM_CODECS
    public const int Hardware = 1;
    public const int SystemCodecs = 2;

    // The same FFmpeg error codes as the header documents; they are the same on every system supported.
    public const int NoSuchFile = -2;               // AVERROR(ENOENT)
    public const int NoVideo = -1381258232;         // HBK_VD_NO_VIDEO
    public const int NoDecoder = -1128613112;       // HBK_VD_NO_DECODER
    public const int Cancelled = -1414092869;       // AVERROR_EXIT
    public const int InvalidData = -1094995529;     // AVERROR_INVALIDDATA

    /// <summary>The folder name used under <c>runtimes</c>, such as win-x64.</summary>
    public static string RuntimeFolder =>
        $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-"
        + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    public static string ErrorMessage(int result) => VideoApi.Bundled.ErrorMessage(result);
}

/// <summary>
/// The entry points of one build of the wrapper: the one over Hibiki's own FFmpeg, or one over a user's, which is loaded
/// beside it. Same functions in each, so that is all that tells them apart.
/// </summary>
internal sealed unsafe class VideoApi
{
    private static readonly Lazy<VideoApi> Own = new(() => Load("hibiki_video"), LazyThreadSafetyMode.PublicationOnly);

    private readonly delegate* unmanaged[Cdecl]<byte*> _version;
    private readonly delegate* unmanaged[Cdecl]<int, byte*, int, void> _errorString;
    private readonly delegate* unmanaged[Cdecl]<byte*, int> _decoderFor;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, int*, nint*, int> _openFile;
    private readonly delegate* unmanaged[Cdecl]<NativeStream*, int, int, int, int*, nint*, int> _openStream;
    private readonly delegate* unmanaged[Cdecl]<nint, NativeInfo*, void> _getInfo;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int, long*, long*, int*, int> _read;
    private readonly delegate* unmanaged[Cdecl]<nint, long, int> _seek;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _close;

    private VideoApi(nint library, string name)
    {
        nint Export(string symbol) => NativeLibrary.GetExport(library, symbol);

        var abi = ((delegate* unmanaged[Cdecl]<int>)Export("hbk_vd_abi_version"))();
        if (abi != NativeMethods.AbiVersion)
            throw new VideoException(
                $"The native library {name} has interface version {abi}, but this build of Hibiki.Audio.Video needs {NativeMethods.AbiVersion}.");

        _version = (delegate* unmanaged[Cdecl]<byte*>)Export("hbk_vd_ffmpeg_version");
        _errorString = (delegate* unmanaged[Cdecl]<int, byte*, int, void>)Export("hbk_vd_error_string");
        _decoderFor = (delegate* unmanaged[Cdecl]<byte*, int>)Export("hbk_vd_decoder_for");
        _openFile = (delegate* unmanaged[Cdecl]<byte*, int, int, int, int*, nint*, int>)Export("hbk_vd_open_file");
        _openStream = (delegate* unmanaged[Cdecl]<NativeStream*, int, int, int, int*, nint*, int>)Export("hbk_vd_open_stream");
        _getInfo = (delegate* unmanaged[Cdecl]<nint, NativeInfo*, void>)Export("hbk_vd_get_info");
        _read = (delegate* unmanaged[Cdecl]<nint, byte*, int, long*, long*, int*, int>)Export("hbk_vd_read");
        _seek = (delegate* unmanaged[Cdecl]<nint, long, int>)Export("hbk_vd_seek");
        _close = (delegate* unmanaged[Cdecl]<nint, void>)Export("hbk_vd_close");
    }

    /// <summary>The wrapper over Hibiki's own FFmpeg.</summary>
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    public static VideoApi Bundled => Own.Value;

    /// <summary>Loads a wrapper from runtimes/&lt;rid&gt;/native next to the application, or wherever the system finds it.</summary>
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    public static VideoApi Load(string name)
    {
        var file = OperatingSystem.IsWindows() ? $"{name}.dll"
            : OperatingSystem.IsMacOS() ? $"lib{name}.dylib"
            : $"lib{name}.so";
        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", NativeMethods.RuntimeFolder, "native", file);
        try
        {
            var library = File.Exists(path) && NativeLibrary.TryLoad(path, out var handle)
                ? handle
                : NativeLibrary.Load(file, typeof(VideoApi).Assembly, null);
            return new VideoApi(library, name);
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new VideoException(
                $"The native library {name} could not be loaded. It belongs in runtimes/{NativeMethods.RuntimeFolder}/native next to the application, with the FFmpeg libraries; scripts/build-ffmpeg-video.sh builds them.",
                exception);
        }
    }

    public string Version => Marshal.PtrToStringUTF8((nint)_version()) ?? "";

    public string ErrorMessage(int result)
    {
        var buffer = stackalloc byte[128];
        _errorString(result, buffer, 128);
        return Marshal.PtrToStringUTF8((nint)buffer) is { Length: > 0 } text ? text : "unknown error";
    }

    public int DecoderFor(string codec)
    {
        fixed (byte* name = Utf8(codec))
            return _decoderFor(name);
    }

    public int OpenFile(string path, int maxWidth, int maxHeight, int flags, int* cancel, out DecoderHandle decoder)
    {
        nint opened = 0;
        int result;
        fixed (byte* name = Utf8(path))
            result = _openFile(name, maxWidth, maxHeight, flags, cancel, &opened);

        decoder = new DecoderHandle(this, opened);
        return result;
    }

    public int OpenStream(NativeStream* stream, int maxWidth, int maxHeight, int flags, int* cancel, out DecoderHandle decoder)
    {
        nint opened = 0;
        var result = _openStream(stream, maxWidth, maxHeight, flags, cancel, &opened);
        decoder = new DecoderHandle(this, opened);
        return result;
    }

    // Callers never use a handle they have disposed: a decoder joins its thread first.
    public NativeInfo GetInfo(DecoderHandle decoder)
    {
        NativeInfo info;
        _getInfo(decoder.DangerousGetHandle(), &info);
        return info;
    }

    public int Read(DecoderHandle decoder, byte* bgra, int stride, out long time, out long duration, out int got)
    {
        long at, length;
        int any;
        var result = _read(decoder.DangerousGetHandle(), bgra, stride, &at, &length, &any);
        (time, duration, got) = (at, length, any);
        return result;
    }

    public int Seek(DecoderHandle decoder, long time) => _seek(decoder.DangerousGetHandle(), time);

    public void Close(nint decoder) => _close(decoder);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + '\0');
}

/// <summary>hbk_vd_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeInfo
{
    public fixed byte Codec[NativeMethods.CodecCapacity];
    public int Width;
    public int Height;
    public int SourceWidth;
    public int SourceHeight;
    public int PixelAspectNum;
    public int PixelAspectDen;
    public int FrameRateNum;
    public int FrameRateDen;
    public int CanSeek;
    public long BitRate;
    public long Duration;
    public int Hardware;
}

/// <summary>hbk_vd_stream</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeStream
{
    public nint Opaque;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, int> Read;
    public delegate* unmanaged[Cdecl]<nint, long, int> Seek;
    public long Length;
}

internal sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public DecoderHandle(VideoApi api, nint opened)
        : base(ownsHandle: true)
    {
        Api = api;
        SetHandle(opened);
    }

    /// <summary>The wrapper that opened it, which alone may be given it.</summary>
    public VideoApi Api { get; }

    protected override bool ReleaseHandle()
    {
        Api.Close(handle);
        return true;
    }
}
