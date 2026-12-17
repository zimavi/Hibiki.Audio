using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hibiki.Audio.Video.Interop;

/// <summary>The C interface of <c>hibiki_video</c> (Hibiki.Audio.Native/shim/hibiki_video.h), nothing more.</summary>
internal static unsafe partial class NativeMethods
{
    public const string Library = "hibiki_video";

    /// <summary>Must equal HBK_VD_ABI_VERSION in the header.</summary>
    public const int AbiVersion = 3;

    public const int CodecCapacity = 32;

    // HBK_VD_HARDWARE and HBK_VD_SYSTEM_CODECS
    public const int Hardware = 1;
    public const int SystemCodecs = 2;

    // The same FFmpeg error codes as the header documents; they are the same on every system supported.
    public const int NoSuchFile = -2;               // AVERROR(ENOENT)
    public const int NoVideo = -1381258232;         // HBK_VD_NO_VIDEO
    public const int Cancelled = -1414092869;       // AVERROR_EXIT
    public const int InvalidData = -1094995529;     // AVERROR_INVALIDDATA

    static NativeMethods() => NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, static (name, _, _) =>
    {
        var file = OperatingSystem.IsWindows() ? "hibiki_video.dll"
            : OperatingSystem.IsMacOS() ? "libhibiki_video.dylib"
            : "libhibiki_video.so";
        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeFolder, "native", file);
        return name == Library && File.Exists(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : 0;
    });

    /// <summary>The folder name used under <c>runtimes</c>, such as win-x64.</summary>
    public static string RuntimeFolder =>
        $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-"
        + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    [LibraryImport(Library, EntryPoint = "hbk_vd_abi_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetAbiVersion();

    [LibraryImport(Library, EntryPoint = "hbk_vd_error_string")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void GetErrorString(int result, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "hbk_vd_decoder_for", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int DecoderFor(string codec);

    [LibraryImport(Library, EntryPoint = "hbk_vd_open_file", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int OpenFile(string path, int maxWidth, int maxHeight, int flags, int* cancel, out DecoderHandle decoder);

    [LibraryImport(Library, EntryPoint = "hbk_vd_open_stream")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int OpenStream(NativeStream* stream, int maxWidth, int maxHeight, int flags, int* cancel, out DecoderHandle decoder);

    [LibraryImport(Library, EntryPoint = "hbk_vd_get_info")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void GetInfo(DecoderHandle decoder, out NativeInfo info);

    [LibraryImport(Library, EntryPoint = "hbk_vd_read")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Read(DecoderHandle decoder, byte* bgra, int stride, out long time, out long duration, out int got);

    [LibraryImport(Library, EntryPoint = "hbk_vd_seek")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Seek(DecoderHandle decoder, long time);

    [LibraryImport(Library, EntryPoint = "hbk_vd_close")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Close(nint decoder);

    public static string ErrorMessage(int result)
    {
        var buffer = stackalloc byte[128];
        GetErrorString(result, buffer, 128);
        return Marshal.PtrToStringUTF8((nint)buffer) is { Length: > 0 } text ? text : "unknown error";
    }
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
    public DecoderHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle()
    {
        NativeMethods.Close(handle);
        return true;
    }
}
